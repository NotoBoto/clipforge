using System.Security.Cryptography;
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
    private static readonly TimeSpan Look = TimeSpan.FromMinutes(1), AfterFailure = TimeSpan.FromMinutes(15),
        Patience = TimeSpan.FromHours(1); // as long as the address is waited for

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
    private DateTimeOffset sendsFrom, looksFrom; // rule 3: after a failure
    private string? whyNotSent;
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

    /// <summary>What stands in the way now, for the user; null: nothing.</summary>
    public string? Problem => problem;

    public bool HasKey => Key is not null;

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
            ZernioKey.Save(secrets, key);
            (problem, sendsFrom, looksFrom) = (null, default, default);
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

    /// <summary>KEY-2: to choose from; the chosen one is <see cref="PublishSettings.Account"/>. Only of a profile that keeps nothing.</summary>
    public Task<List<TikTokAccount>> AccountsAsync(CancellationToken cancel = default) =>
        AskAsync(async z => await z.ProfileAsync(cancel) is { } profile ? await z.AccountsAsync(profile, cancel) : []);

    /// <summary>ONCE-6: the user has seen the account, the limits and the hours, and lets the sending go on.</summary>
    public Task AllowAsync() => AloneAsync(database =>
    {
        file.Renew(database);
        database.Write(transaction =>
        {
            database.Connection.Execute("UPDATE settings SET publish_stopped = NULL");
            Journal.Write(transaction, around.Clock, new JournalEntry(Actor.User, JournalEvent.PublishingAllowed, "отправка в TikTok снова разрешена пользователем"));
        });
        problem = null;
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
                    await StepAsync(stop);
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    log.Write("the publishing", e);
                }

                await around.Wait(Look, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>Looks at what was sent, then sends at most one clip. Called by one loop only.</summary>
    internal async Task StepAsync(CancellationToken stop)
    {
        TimeZoneInfo.ClearCachedData(); // rule 7: the zone of Windows as it is now, not as it was at the start
        string? said = null;
        (Release Row, string Key)? next = null;
        await AloneAsync(async database =>
        {
            try
            {
                said = file.Agree(database); // while publishing is off too: the user may accept the same moment meanwhile
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Nothing is sent without the file, but what was sent is looked at (TIME-4).
                log.Write("releases.jsonl", e);
                said = Words(new(null, FileFailed));
            }

            // Nothing is being sent now: a former run was cut off in the middle.
            foreach (var row in Releases.Read(database.Connection, "state = 'Sending'"))
                Save(database, row with { State = ReleaseState.Unknown, ChangedAt = around.Clock.GetUtcNow(), Reason = "Программа закрылась во время отправки, неясно, вышел ли клип" });
            database.Write(t => Releases.Weed(t, around.Clock));

            var asked = Releases.Read(database.Connection, "state = 'Sent' OR state = 'Out' AND url IS NULL AND post_id IS NOT NULL AND changed_at > $since",
                ("$since", Database.Stamp(around.Clock.GetUtcNow() - Patience)));
            var mayGo = said is null && !isPaused() && Releases.NextAt(database) <= around.Clock.GetUtcNow();
            if (asked.Count == 0 && !mayGo)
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
                    if (around.Clock.GetUtcNow() >= looksFrom)
                        await LookAsync(database, zernio, row, stop);
                }
                catch (ZernioException e)
                {
                    var words = Words(e);
                    if (problem != words) // not every minute
                        log.Write(e.Message); // only the status and the code
                    said ??= words;
                    if (e.Status == 429)
                        (looksFrom, sendsFrom, whyNotSent) = (around.Clock.GetUtcNow() + (e.Wait ?? Look), around.Clock.GetUtcNow() + (e.Wait ?? Look), words);
                }

            if (!mayGo || around.Clock.GetUtcNow() < sendsFrom)
                return;
            var first = Releases.Queue(database.Connection)[0];
            if (IsStillGood(database.Connection, first))
                next = (first, key);
            else
                database.Write(t => Releases.Drop(t, around.Clock, first.Clip, "клип изменился или удалён", Actor.Program));
        });

        try
        {
            if (next is ({ } row, { } key))
                said = await SendAsync(row, key, stop) ?? said;
        }
        catch (ZernioException e)
        {
            log.Write(e.Message);
            sendsFrom = around.Clock.GetUtcNow() + (e.Status == 429 ? e.Wait ?? Look : AfterFailure);
            whyNotSent = Words(e);
        }

        problem = said ?? (around.Clock.GetUtcNow() < sendsFrom ? whyNotSent : null);
    }

    public void Dispose() => http.Dispose();

    /// <returns>Why publishing is stopped now; null: it is not.</returns>
    private async Task<string?> SendAsync(Release row, string key, CancellationToken stop)
    {
        IRecipient to = new Zernio(http, around.Zernio, key);
        Prepared prepared;
        // The very bytes that were compared are sent, whatever happens to the name meanwhile.
        using (var video = Open(row.Clip))
        {
            if (video is null || Convert.ToHexString(await SHA256.HashDataAsync(video, stop)) != row.Sha256)
            {
                // CLIP-3: another file is checked and accepted anew, and leaves the queue
                await AloneAsync(database => Task.FromResult(ClipStates.CompareFile(database, row.Clip)));
                return null;
            }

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
        string? stopped = null;
        await AloneAsync(async database =>
        {
            var now = around.Clock.GetUtcNow();
            if (prepared.Refusal is { } refusal)
            {
                database.Write(t =>
                {
                    if (Releases.Of(database.Connection, row.Clip)?.Id == row.Id) // not taken back meanwhile
                        Releases.Save(t, around.Clock, row with { State = ReleaseState.NotOut, ChangedAt = now, Reason = refusal });
                });
                return;
            }

            // ONCE-3: the base, the file, and only then the call.
            file.Agree(database);
            var sending = row with { State = ReleaseState.Sending, Step = 1, SentAt = now, ChangedAt = now };
            if (isPaused() || Key != key || !database.Write(t =>
            {
                Releases.Weed(t, around.Clock);
                if (Releases.Queue(database.Connection).FirstOrDefault()?.Id != row.Id || !IsStillGood(database.Connection, row) || !(Releases.NextAt(database, now) <= now))
                    return false;
                if (prepared.Warning is { } warning)
                {
                    Releases.Stop(database.Connection, stopped = $"{Refused}: проверка предупредила ({warning}). Клип не отправлен и стоит в очереди");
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
            if (!outcome.Stops)
                return;
            // Rule 3, ONCE-5: the next clip would be refused too, so the queue waits for the user.
            database.Write(_ => Releases.Stop(database.Connection, stopped = $"{Refused}. {outcome.Reason}"));
            if (outcome.Wait is { } wait)
                (sendsFrom, whyNotSent) = (now + wait, "Zernio просит подождать");
        });
        return stopped;
    }

    private async Task LookAsync(Database database, IRecipient at, Release row, CancellationToken stop)
    {
        var isLate = row.State == ReleaseState.Sent
            && Schedule.IsLate(PublishSettings.Read(database.Connection), row.SentAt ?? row.ChangedAt, around.Clock.GetUtcNow(), around.Clock.LocalTimeZone);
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

    /// <summary>Rule 5: the user has accepted this very clip and this very file, and nothing has changed since.</summary>
    private static bool IsStillGood(SqliteConnection connection, Release row) =>
        connection.Scalar<long>("SELECT count(*) FROM clips WHERE id = $id AND state = 'Accepted' AND sha256 = $sha AND edit IS NULL AND file_deleted_at IS NULL",
            ("$id", row.Clip.ToString()), ("$sha", row.Sha256)) == 1;

    private FileStream? Open(Guid clip)
    {
        try
        {
            return new(folder.Clip(clip), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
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

    private const string FileFailed = "file";

    private static string Words(ZernioException e) => e switch
    {
        { Code: FileFailed } => "Файл отправок releases.jsonl занят или не записывается",
        { Code: Zernio.MorePages } => "В Zernio профилей или аккаунтов больше, чем программа умеет показать. Уберите лишние",
        { Code: "cannot_publish_now" } => "TikTok сейчас не принимает клипы",
        { Status: null } => "Нет связи с Zernio",
        { Status: 401 } => "Zernio не принял ключ. Вставьте новый ключ в настройках",
        { Status: 429 } => "Zernio просит подождать",
        _ => $"Zernio ответил ошибкой ({e.Short})",
    };
}
