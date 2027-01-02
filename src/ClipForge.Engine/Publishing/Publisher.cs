using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Publishing;

/// <summary>
/// docs/PUBLISH_SPEC.md: sends the queue to TikTok through Zernio and finds out what became of it. The only code that calls
/// <see cref="IRecipient.SendAsync"/>. Not a step of the queue of recordings: it waits for the network and the clock, not for the card.
/// </summary>
public sealed class Publisher : IDisposable
{
    private static readonly TimeSpan Look = TimeSpan.FromMinutes(1),
        Patience = TimeSpan.FromHours(1); // as long as the address is waited for

    internal static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(15);

    /// <summary>How the reason of a stop begins when the service gave it, and not the file.</summary>
    internal const string Refused = "Zernio не даёт отправить клип";

    private readonly DataFolder folder;
    private readonly Surroundings around;
    private readonly TechLog log;
    private readonly Func<bool> isPaused;
    private readonly string? secrets;
    private readonly HttpClient http;
    private readonly ReleaseFile file;
    private readonly SemaphoreSlim one = new(1); // guards the file and the sending, but not the upload
    private readonly ConcurrentDictionary<string, (DateTimeOffset From, string Why)> held = []; // rule 3, by account: after a failure
    private readonly ConcurrentDictionary<string, string> problems = []; // by account
    private readonly ConcurrentDictionary<string, bool> refused = []; // SEND-2, the accounts whose last clip the service did not take
    private readonly Dictionary<string, Task> sending = []; // by account; only the loop touches it
    private volatile string? problem;

    internal Publisher(DataFolder folder, Surroundings around, TechLog log, Func<bool> isPaused)
    {
        (this.folder, this.around, this.log, this.isPaused) = (folder, around, log, isPaused);
        secrets = Path.IsPathFullyQualified(around.Secrets ?? "") ? around.Secrets : null;
        http = new(around.Network()) { Timeout = Timeout.InfiniteTimeSpan }; // every call has its own
        file = new(folder);
    }

    /// <summary>The tests break the work there.</summary>
    internal Action<string> OnPoint { get; init; } = _ => { };

    /// <summary>What stands in the way of every account now, for the user; null: nothing.</summary>
    public string? Problem => problem;

    /// <summary>What stands in the way of this account only.</summary>
    public string? ProblemOf(string account) => problems.GetValueOrDefault(account);

    public bool HasKey => Key is not null;

    /// <summary>False: the variable of Windows is not seen or leads nowhere, so nobody knows whether there is a key.</summary>
    public bool HasKeyFolder => Directory.Exists(secrets);

    private string? Key => secrets is null ? null : ZernioKey.Read(secrets);

    /// <summary>KEY-1: saved only when the service takes it.</summary>
    /// <exception cref="RefusedException">With the words for the user; the former key is still there.</exception>
    public async Task SaveKeyAsync(string typed, CancellationToken cancel = default)
    {
        if (secrets is null || !Directory.Exists(secrets))
            throw new RefusedException("Папки для ключей нет: задайте переменную Windows CLIPFORGE_SECRETS");
        var key = typed.Trim();
        if (key.Length == 0 || key.Any(c => c is <= ' ' or > '~'))
            throw new RefusedException("Это не похоже на ключ Zernio");
        await AskAsync(z => z.ProfileAsync(cancel), key);
        await AloneAsync(_ =>
        {
            cancel.ThrowIfCancellationRequested(); // the key was deleted while this one waited for its turn
            ZernioKey.Save(secrets, key);
            // What the service asked to wait for is in the base and stays (rule 3).
            problem = null;
            held.Clear();
            problems.Clear();
            return Task.CompletedTask;
        });
    }

    /// <summary>KEY-1: nothing more is sent.</summary>
    public void DeleteKey()
    {
        if (secrets is not null)
            ZernioKey.Delete(secrets);
    }

    /// <summary>KEY-2: the page to open in the browser.</summary>
    public Task<Uri> ConnectAsync(CancellationToken cancel = default) =>
        AskAsync(async z => await z.LinkAsync(await z.ProfileAsync(cancel) ?? await z.NewProfileAsync(cancel), cancel));

    /// <summary>KEY-2: to choose from; for a channel — <see cref="PublishSettings.Choose"/>. Only of a profile that keeps nothing.</summary>
    public Task<List<TikTokAccount>> AccountsAsync(CancellationToken cancel = default) =>
        AskAsync(async z => await z.ProfileAsync(cancel) is { } profile ? await z.AccountsAsync(profile, cancel) : []);

    /// <summary>ONCE-6: the user has seen the account, the limits and the hours, and lets the sending go on.</summary>
    /// <param name="account">Null: what stops all of them (<see cref="PublishCommon.Stopped"/>); an account stopped by itself stays so.</param>
    public Task AllowAsync(string? account = null) => AloneAsync(database =>
    {
        if (account is null)
            file.Renew(database);
        database.Write(transaction =>
        {
            PublishSettings.Stop(database.Connection, account, null);
            Journal.Write(transaction, around.Clock, new JournalEntry(Actor.User, JournalEvent.PublishingAllowed, "отправка в TikTok снова разрешена пользователем")
            {
                Details = JsonSerializer.Serialize(new { account }, Journal.Json),
            });
        });
        if (account is null)
        {
            problem = null;
            refused.Clear();
        }
        else
        {
            problems.TryRemove(account, out _);
            refused.TryRemove(account, out _);
        }

        return Task.CompletedTask;
    });

    /// <summary>ONCE-5: the user has looked at TikTok. Only after "it did not go" the clip can be asked for again.</summary>
    public Task ResolveAsync(Guid release, bool isOut) => AloneAsync(database =>
    {
        var row = Releases.Read(database.Connection, "id = $id AND state = 'Unknown'", ("$id", release.ToString())).SingleOrDefault()
            ?? throw new RefusedException("исход этого клипа уже известен");
        // ChangedAt stays: the day it may have been seen on is not the day of the answer.
        Save(database, row with { State = isOut ? ReleaseState.Out : ReleaseState.NotOut, Reason = isOut ? "вышел, по словам пользователя" : "не вышел, по словам пользователя" }, Actor.User);
        return Task.CompletedTask;
    });

    /// <summary>Until the exit.</summary>
    internal async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                try
                {
                    await BeginAsync(stop);
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    log.Write("the publishing", e);
                }

                foreach (var (account, work) in sending.Where(s => s.Value.IsCompleted).ToList())
                {
                    sending.Remove(account);
                    if (work.Exception is { } e && !stop.IsCancellationRequested)
                        log.Write("the sending", e.InnerException!);
                }

                await around.Wait(Look, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(sending.Values).ContinueWith(_ => { }, TaskScheduler.Default); // SEND-4: a call that has begun is waited for
        }
    }

    /// <summary>The tests: one look and the sendings it has begun.</summary>
    internal async Task StepAsync(CancellationToken stop)
    {
        await BeginAsync(stop);
        await Task.WhenAll(sending.Values);
    }

    /// <summary>Looks at what was sent, then begins to send at most one clip to every account: they wait neither for each other nor for the looks. Called by one loop only.</summary>
    private async Task BeginAsync(CancellationToken stop)
    {
        TimeZoneInfo.ClearCachedData(); // rule 7: the zone of Windows as it is now, not as it was at the start
        string? said = null;
        Dictionary<string, string> met = []; // by account
        List<(Release Row, string Key)> next = [];
        await AloneAsync(async database =>
        {
            try
            {
                said = file.Agree(database); // while publishing is off too: the user may accept the same moment meanwhile
                // Nothing is being sent now: a former run was cut off in the middle. Only after the file is read: it may know the outcome.
                foreach (var row in Releases.Read(database.Connection, "state = 'Sending'"))
                    Save(database, row with { State = ReleaseState.Unknown, ChangedAt = around.Clock.GetUtcNow(), Reason = "Программа закрылась во время отправки, неясно, вышел ли клип" });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Nothing is sent without the file, but what was sent is looked at (TIME-4).
                log.Write("releases.jsonl", e);
                said = Words(new(null, FileFailed));
            }

            database.Write(t => Releases.Weed(t, around.Clock));
            var now = around.Clock.GetUtcNow();
            var accounts = PublishSettings.All(database.Connection);
            foreach (var account in accounts)
                if (account.Stopped is { } why)
                    met[account.Account] = why;
            var asked = Releases.Read(database.Connection, "state = 'Sent' OR state = 'Out' AND url IS NULL AND post_id IS NOT NULL AND changed_at > $since",
                ("$since", Database.Stamp(now - Patience)));
            var ready = said is null && !isPaused() ? accounts.Select(a => a.Account).Where(a => Releases.NextAt(database, a, now) <= now).ToList() : [];
            if (asked.Count == 0 && ready.Count == 0)
                return;
            if (Key is not { } key)
            {
                said ??= "Нет ключа Zernio";
                return;
            }

            // TIME-4: neither a failure of a sending nor that of another clip may hold a look back.
            var zernio = new Zernio(http, around.Zernio, key);
            foreach (var row in asked)
                try
                {
                    if (!(PublishSettings.WaitOf(database.Connection, row.Account, isLook: true) > around.Clock.GetUtcNow()))
                        await LookAsync(database, zernio, row, stop);
                }
                catch (ZernioException e)
                {
                    var words = Words(e);
                    if (ProblemOf(row.Account) != words) // not every minute
                        log.Write(e.Message); // only the status and the code
                    met.TryAdd(row.Account, words);
                    if (e.Status == 429)
                        KeepWait(database, e.IsOfAccount ? row.Account : null, e.Wait ?? Zernio.WaitUnsaid, isLook: true);
                }

            foreach (var account in ready)
            {
                now = around.Clock.GetUtcNow();
                if (sending.TryGetValue(account, out var work) && !work.IsCompleted)
                    continue;
                if (PublishSettings.WaitOf(database.Connection, account) > now)
                    met.TryAdd(account, AskedToWait);
                else if (held.TryGetValue(account, out var hold) && hold.From > now)
                    met.TryAdd(account, hold.Why);
                else if (Releases.Queue(database.Connection, account).FirstOrDefault() is not { } first)
                    continue;
                else if (IsStillGood(database.Connection, first))
                    next.Add((first, key));
                else
                    database.Write(t => Releases.Drop(t, around.Clock, first.Clip, "клип изменился или удалён", Actor.Program));
            }
        });

        problem = said;
        foreach (var account in problems.Keys.Except(met.Keys))
            problems.TryRemove(account, out _);
        foreach (var (account, words) in met)
            problems[account] = words;
        foreach (var (row, key) in next)
            sending[row.Account] = SendOneAsync(row, key, stop);
    }

    public void Dispose() => http.Dispose();

    private async Task SendOneAsync(Release row, string key, CancellationToken stop)
    {
        try
        {
            await SendAsync(row, key, stop);
        }
        catch (ZernioException e)
        {
            log.Write(e.Message);
            if (e.Code == FileFailed)
                problem = Words(e);
            else
                problems[row.Account] = Words(e);
            if (e.Status == 429)
                await AloneAsync(database =>
                {
                    KeepWait(database, e.IsOfAccount ? row.Account : null, e.Wait ?? Zernio.WaitUnsaid);
                    return Task.CompletedTask;
                });
            else
                held[row.Account] = (around.Clock.GetUtcNow() + AfterFailure, Words(e));
        }
    }

    private async Task SendAsync(Release row, string key, CancellationToken stop)
    {
        var to = new Zernio(http, around.Zernio, key);
        Prepared prepared;
        // The very bytes that were compared are sent, whatever happens to the name meanwhile.
        using (var video = Open(row.Clip))
        {
            if (video is null || Convert.ToHexString(await SHA256.HashDataAsync(video, stop)) != row.Sha256)
            {
                // CLIP-3: another file is checked and accepted anew, and leaves the queue
                await AloneAsync(database => Task.FromResult(Releases.Of(database.Connection, row.Clip)?.Id == row.Id && ClipStates.CompareFile(database, row.Clip))); // otherwise it was taken back or deleted meanwhile
                return;
            }

            if (!await RecogniseAsync(to, row, stop))
                return;
            video.Position = 0;
            try
            {
                // Long, so the buttons of the user do not wait for it: everything is looked at again below.
                prepared = await to.PrepareAsync(video, row.Account, row.Text!, stop);
            }
            catch (ZernioException e) when (e.Status is 400 or 413 or 422) // about this clip: it would only hold the others
            {
                prepared = new([], $"Сервис не принял клип ({e.Short})");
            }
        }

        OnPoint("prepared");
        if (prepared.Refusal is null && !await RecogniseAsync(to, row, stop))
            return;
        OnPoint("recognised");
        await AloneAsync(async database =>
        {
            var now = around.Clock.GetUtcNow();
            if (prepared.Refusal is { } refusal)
            {
                if (database.Write(t =>
                {
                    if (Releases.Of(database.Connection, row.Clip)?.Id != row.Id) // taken back meanwhile
                        return false;
                    if (!refused.ContainsKey(row.Account))
                        Releases.Save(t, around.Clock, row with { State = ReleaseState.NotOut, ChangedAt = now, Reason = refusal });
                    return true;
                }) && !refused.TryAdd(row.Account, true))
                    database.Write(_ => Stop(database, row.Account, $"{Refused} второй раз подряд. {refusal}"));
                return;
            }

            // ONCE-3: the base, the file, and only then the call.
            file.Agree(database);
            var sending = row with { State = ReleaseState.Sending, Step = 1, SentAt = now, ChangedAt = now };
            if (stop.IsCancellationRequested || isPaused() || Key != key || PublishSettings.WaitOf(database.Connection, row.Account) > now || !database.Write(t =>
            {
                Releases.Weed(t, around.Clock);
                if (Releases.Queue(database.Connection, row.Account).FirstOrDefault()?.Id != row.Id || !IsStillGood(database.Connection, row) || !(Releases.NextAt(database, row.Account, now) <= now))
                    return false;
                if (prepared.Warning is { } warning)
                {
                    Stop(database, row.Account, $"{Refused}: проверка предупредила ({warning}). Клип не отправлен и стоит в очереди");
                    return false;
                }

                Releases.Save(t, around.Clock, sending);
                return true;
            }))
                return;
            OnPoint("in the base");
            try
            {
                file.Append(sending);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Write("releases.jsonl", e);
                database.Write(t => Releases.Save(t, around.Clock, row with { Reason = "не отправлен: releases.jsonl не записывается" }));
                throw new ZernioException(null, FileFailed);
            }

            OnPoint("in the file");
            var outcome = await to.SendAsync(row.Id, prepared);
            OnPoint("sent");
            Apply(database, sending, outcome);
            if (outcome.Wait is { } wait)
                KeepWait(database, outcome.IsWaitOfAccount ? row.Account : null, wait);
            // Rule 3, ONCE-5: the next clip would be refused too, so the queue waits for the user.
            if (outcome.Stops)
                database.Write(_ => Stop(database, outcome.StopsAll ? null : row.Account, $"{Refused}. {outcome.Reason}"));
            else if (outcome.Progress is Progress.NotOut && !refused.TryAdd(row.Account, true))
                database.Write(t =>
                {
                    Stop(database, row.Account, $"{Refused} второй раз подряд. {outcome.Reason}");
                    if (Releases.Of(database.Connection, row.Clip)?.Id == row.Id && IsStillGood(database.Connection, row)) // it is known not to have gone
                        Releases.Ask(t, around.Clock, row with { Id = Guid.NewGuid() }, "снова в очереди: причина не в этом клипе", Actor.Program);
                });
            else if (outcome.Progress is not (Progress.NotOut or Progress.Unknown))
                refused.TryRemove(row.Account, out _);
        });
    }

    /// <summary>ACC-7: before the upload, which is in vain for an account that is not connected, and after it, for it takes long.</summary>
    /// <returns>False: nothing goes there now.</returns>
    private async Task<bool> RecogniseAsync(Zernio zernio, Release row, CancellationToken stop)
    {
        var connected = await zernio.ProfileAsync(stop) is { } profile ? await zernio.AccountsAsync(profile, stop) : [];
        if (connected.FirstOrDefault(a => a.Id == row.Account) is not { } there)
            throw new ZernioException(200, NotConnected);
        if (there.NeedsLogin)
            throw new ZernioException(200, NoAccess);
        var mayGo = false;
        await AloneAsync(database =>
        {
            var now = around.Clock.GetUtcNow();
            database.Write(_ =>
            {
                foreach (var (account, why) in PublishSettings.Recognise(database.Connection, connected, now - TimeSpan.FromDays(2))) // a day by the calendar, a gap of a day
                    Stop(database, account, why);
            });
            mayGo = Releases.NextAt(database, row.Account, now) <= now;
            return Task.CompletedTask;
        });
        return mayGo;
    }

    /// <param name="account">Null: all of them.</param>
    private void Stop(Database database, string? account, string reason)
    {
        PublishSettings.Stop(database.Connection, account, reason);
        if (account is null)
            problem = reason;
        else
            problems[account] = reason;
    }

    private void KeepWait(Database database, string? account, TimeSpan wait, bool isLook = false) =>
        database.Write(_ => PublishSettings.KeepWait(database.Connection, account, around.Clock.GetUtcNow() + wait, isLook));

    private async Task LookAsync(Database database, IRecipient at, Release row, CancellationToken stop)
    {
        var isLate = row.State == ReleaseState.Sent
            && Schedule.IsLate(PublishSettings.Read(database.Connection, row.Account), row.SentAt ?? row.ChangedAt, around.Clock.GetUtcNow(), around.Clock.LocalTimeZone);
        Outcome outcome;
        ZernioException? silence = null;
        try
        {
            outcome = await at.LookAsync(row.PostId!, stop);
        }
        catch (ZernioException e) when (isLate && e.Status != 429)
        {
            (outcome, silence) = (new(Progress.Going), e);
        }

        if (row.State == ReleaseState.Out)
        {
            if (outcome.Url is not null)
                database.Write(t => Releases.Put(t, row with { Url = outcome.Url }));
            return;
        }

        // TIME-4: a service that waits would publish at a time nobody allowed.
        if (outcome.Progress == Progress.Postponed || (outcome.Progress == Progress.Going && isLate))
        {
            if (!await at.CancelAsync(row.PostId!, stop) && silence is not null)
                throw silence; // it may be out already: the next look will tell
            outcome = new(Progress.Unknown, Reason: "TikTok отложил клип, программа попросила его не публиковать, но он мог выйти");
        }

        Apply(database, row, outcome);
    }

    private void Apply(Database database, Release row, Outcome outcome)
    {
        var state = outcome.Progress switch
        {
            Progress.Out => ReleaseState.Out,
            Progress.NotOut => ReleaseState.NotOut,
            Progress.Unknown => ReleaseState.Unknown,
            _ => ReleaseState.Sent, // a postponed one is cancelled at the next look, by its number
        };
        if (state != row.State)
            Save(database, row with { State = state, PostId = outcome.Post ?? row.PostId, Url = outcome.Url, Reason = outcome.Reason, ChangedAt = around.Clock.GetUtcNow() });
    }

    /// <summary>ONCE-3: what became of it — the file first. One that does not open must not lose the outcome: the base gives it back at the next look.</summary>
    private void Save(Database database, Release row, Actor actor = Actor.Program)
    {
        row = row with { Step = row.Step + 1 };
        try
        {
            file.Append(row);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write("releases.jsonl", e);
        }

        OnPoint("outcome in the file");
        database.Write(t => Releases.Save(t, around.Clock, row, actor));
    }

    /// <summary>Rule 5, ACC-2: the user has accepted this very clip and this very file, its channel still has this account, and nothing has changed since.</summary>
    private static bool IsStillGood(SqliteConnection connection, Release row) =>
        connection.Scalar<long>(
            """
            SELECT count(*) FROM clips c JOIN recordings r ON r.id = c.recording_id JOIN channels h ON h.id = r.channel_id
            WHERE c.id = $id AND c.state = 'Accepted' AND c.sha256 = $sha AND c.edit IS NULL AND c.file_deleted_at IS NULL AND h.account = $account
            """, ("$id", row.Clip.ToString()), ("$sha", row.Sha256), ("$account", row.Account)) == 1;

    private FileStream? Open(Guid clip)
    {
        try
        {
            return new ClipFile(folder.Clip(clip), log);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Held(log, e);
        }
    }

    private static ZernioException Held(TechLog log, Exception e)
    {
        log.Write("the file of a clip", e);
        return new(null, ClipHeld);
    }

    /// <summary>SEND-2: bytes that cannot be read are a failure of the file, not of the network that was to carry them. It is closed before the request to publish.</summary>
    private sealed class ClipFile(string path, TechLog log) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await base.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Held(log, e);
            }
        }
    }

    private async Task AloneAsync(Func<Database, Task> work)
    {
        await one.WaitAsync();
        try
        {
            using var database = Database.Open(folder, around.Clock);
            await work(database);
        }
        finally
        {
            one.Release();
        }
    }

    private async Task<T> AskAsync<T>(Func<Zernio, Task<T>> ask, string? key = null)
    {
        try
        {
            return await ask(new Zernio(http, around.Zernio, key ?? Key ?? throw new RefusedException("Нет ключа Zernio")));
        }
        catch (ZernioException e)
        {
            log.Write(e.Message);
            throw new RefusedException(Words(e), e);
        }
    }

    private const string FileFailed = "file", ClipHeld = "clip", NotConnected = "not_connected", NoAccess = "no_access", AskedToWait = "Zernio просит подождать";

    private static string Words(ZernioException e) => e switch
    {
        { Code: FileFailed } => "Файл отправок releases.jsonl занят или не записывается",
        { Code: ClipHeld } => "Файл клипа занят другой программой или не читается",
        { Code: NotConnected } => "Zernio не показывает этот аккаунт TikTok: он отключён или подключён в другом профиле Zernio. Проверьте в кабинете Zernio",
        { Code: NoAccess } => "Доступ Zernio к этому аккаунту TikTok истёк. Подключите его снова",
        { Code: Zernio.MorePages } => "В Zernio профилей или аккаунтов больше, чем программа умеет показать. Уберите лишние",
        { Code: "cannot_publish_now" } => "TikTok сейчас не принимает клипы",
        { Status: null } => "Нет связи с Zernio",
        { Status: 401 } => "Zernio не принял ключ. Вставьте новый ключ в настройках",
        { IsAboutThePlan: true } => $"{Zernio.Plan} ({e.Short})",
        { Status: 429 } => AskedToWait,
        _ => $"Zernio ответил ошибкой ({e.Short})",
    };
}
