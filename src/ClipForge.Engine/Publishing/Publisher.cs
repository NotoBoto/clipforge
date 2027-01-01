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
    private static readonly TimeSpan Look = TimeSpan.FromSeconds(20), AfterFailure = TimeSpan.FromMinutes(15),
        Patience = TimeSpan.FromHours(1); // as long as the service may be "still going" and as long as the address is waited for

    private readonly DataFolder folder;
    private readonly Surroundings around;
    private readonly TechLog log;
    private readonly Func<bool> isPaused;
    private readonly string? secrets;
    private readonly HttpClient http;
    private readonly ReleaseFile file;
    private readonly SemaphoreSlim one = new(1); // guards the file, the sending and the time below
    private DateTimeOffset notBefore; // rule 3: after a failure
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
            (problem, notBefore) = (null, default);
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

    /// <summary>ONCE-6: the user has seen the settings and lets the sending go on.</summary>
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

    /// <summary>Looks at what was sent, then sends at most one clip.</summary>
    internal Task StepAsync(CancellationToken stop) => AloneAsync(async database =>
    {
        if (around.Clock.GetUtcNow() < notBefore)
            return;
        try
        {
            var isOn = PublishSettings.Read(database.Connection).On;
            string? stopped = null;
            if (isOn || Releases.Read(database.Connection, "state = 'Sending'").Count > 0)
            {
                stopped = file.Agree(database);
                // Nothing is being sent now: a former run was cut off in the middle.
                foreach (var row in Releases.Read(database.Connection, "state = 'Sending'"))
                    Save(database, row with { State = ReleaseState.Unknown, ChangedAt = around.Clock.GetUtcNow(), Reason = "Программа закрылась во время отправки, неясно, вышел ли клип" });
            }

            var asked = Releases.Read(database.Connection, "state = 'Sent' OR state = 'Out' AND url IS NULL AND post_id IS NOT NULL AND changed_at > $since",
                ("$since", Database.Stamp(around.Clock.GetUtcNow() - Patience)));
            var mayGo = !isPaused() && Releases.NextAt(database) <= around.Clock.GetUtcNow();
            if (asked.Count > 0 || mayGo)
            {
                if (Key is not { } key)
                {
                    problem = "Нет ключа Zernio";
                    return;
                }

                var zernio = new Zernio(http, around.Zernio, key);
                foreach (var row in asked)
                    await LookAsync(database, zernio, row, stop);
                if (mayGo)
                    await SendAsync(database, zernio, stop);
            }

            problem = stopped;
        }
        catch (ZernioException e)
        {
            log.Write(e.Message); // only the status and the code
            notBefore = around.Clock.GetUtcNow() + (e.Status == 429 ? e.Wait ?? TimeSpan.FromMinutes(1) : AfterFailure);
            problem = Words(e);
        }
    });

    public void Dispose() => http.Dispose();

    private async Task SendAsync(Database database, IRecipient to, CancellationToken stop)
    {
        var row = Releases.Queue(database.Connection)[0];
        if (!IsStillGood(database.Connection, row))
        {
            database.Write(t => Releases.Drop(t, around.Clock, row.Clip, "клип изменился или удалён", Actor.Program));
            return;
        }

        Prepared prepared;
        // The very bytes that were compared are sent, whatever happens to the name meanwhile.
        using (var video = Open(row.Clip))
        {
            if (video is null || Convert.ToHexString(await SHA256.HashDataAsync(video, stop)) != row.Sha256)
            {
                ClipStates.CompareFile(database, row.Clip); // CLIP-3: another file is checked and accepted anew, and leaves the queue
                return;
            }

            video.Position = 0;
            prepared = await to.PrepareAsync(video, row.Account, row.Text!, stop);
        }

        OnPoint("prepared");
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

        // ONCE-3: the base, the file, and only then the call. The upload was long: everything is looked at again.
        var sending = row with { State = ReleaseState.Sending, Step = 1, SentAt = now, ChangedAt = now };
        if (isPaused() || !database.Write(t =>
        {
            if (Releases.Queue(database.Connection).FirstOrDefault()?.Id != row.Id || !IsStillGood(database.Connection, row) || !(Releases.NextAt(database, now) <= now))
                return false;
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
    }

    private async Task LookAsync(Database database, IRecipient at, Release row, CancellationToken stop)
    {
        var outcome = await at.LookAsync(row.PostId!, stop);
        if (row.State == ReleaseState.Out)
        {
            if (outcome.Url is not null)
                database.Write(t => Releases.Put(t, row with { Url = outcome.Url }));
            return;
        }

        // TIME-4: a service that waits would publish at a time nobody allowed.
        if (outcome.Progress == Progress.Postponed || (outcome.Progress == Progress.Going && around.Clock.GetUtcNow() - row.SentAt > Patience))
        {
            await at.CancelAsync(row.PostId!, stop);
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
        { Code: FileFailed } => "Файл отправок releases.jsonl не записывается",
        { Code: "cannot_publish_now" } => "TikTok сейчас не принимает клипы",
        { Status: null } => "Нет связи с Zernio",
        { Status: 401 } => "Zernio не принял ключ. Вставьте новый ключ в настройках",
        { Status: 429 } => "Zernio просит подождать",
        _ => $"Zernio ответил ошибкой ({e.Status} {e.Code})",
    };
}
