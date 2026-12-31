using System.Text.Json;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Twitch;

/// <summary>
/// SET-6: which key the program works with, and the requests with it. Nothing about the key is in the base: after a restart
/// the open file is the accepted one if it holds the same key as the copy, and a copy is made only of an accepted key.
/// </summary>
public sealed class TwitchLink : IDisposable
{
    private static readonly TimeSpan Look = TimeSpan.FromMinutes(1),
        BeforeRepeat = TimeSpan.FromSeconds(50); // less than a look, so that every look after a failure asks

    private readonly string? path;
    private readonly Surroundings around;
    private readonly TechLog log;
    private readonly CancellationToken stop;
    private readonly TwitchApi api;
    private readonly KeyFiles? files;
    private readonly SemaphoreSlim one = new(1); // guards everything below; also one request at a time
    private readonly HashSet<TwitchKey> rejected = []; // not asked again before a restart, a new file or the button

    private byte[]? open; // the file as it was seen last
    private TwitchKey? inFile, copy;
    private TwitchKey? fresh; // from the file, Twitch has not answered about it yet
    private TwitchKey? unsaved; // from the file, accepted, but there is no copy of it
    private TwitchKey? working; // the one the token was given for
    private string token = "";
    private CheckResult check;
    private long? failedAt; // a request for a token had no answer, and there was none after it; not by the clock of the PC
    private volatile KeyState? state;

    internal TwitchLink(Surroundings around, TechLog log, CancellationToken stop, Func<byte[], byte[]>? protect = null)
    {
        path = Path.IsPathFullyQualified(around.Secrets ?? "") ? around.Secrets : null;
        (this.around, this.log, this.stop) = (around, log, stop);
        api = new TwitchApi(around.Network(), around.Clock);
        if (path is not null)
            files = protect is null ? new(path) : new(path) { Protect = protect };
    }

    /// <summary>Null: the first check has not ended yet.</summary>
    public KeyState? State => state;

    /// <summary>Called when Twitch has accepted a key outside of a request of <see cref="GetAsync"/>.</summary>
    internal Action OnAccepted { get; set; } = () => { };

    /// <summary>At the start and once a minute, until the exit.</summary>
    internal async Task RunAsync()
    {
        try
        {
            await LookAsync(again: false);
            while (files is not null) // not set: the variable is read only at a start
            {
                await around.Wait(Look, stop);
                await LookAsync(again: false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>Looks at the files and asks Twitch if there is something to ask. Never fails: the result is <see cref="State"/>.</summary>
    /// <param name="again">The button "Проверить ещё раз": the rejected is asked once more, and the copy is tried once more.</param>
    public async Task LookAsync(bool again)
    {
        try
        {
            await one.WaitAsync(stop);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            var before = token;
            await CheckAsync(again, evenSoon: again, stop);
            if (token != before)
                OnAccepted();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            log.Write("Twitch", e);
        }
        finally
        {
            one.Release();
        }
    }

    /// <summary>A request of the API with the key that works; an expired token is replaced by itself.</summary>
    /// <exception cref="TwitchException">No key or no answer: "we do not know", try later.</exception>
    public async Task<JsonElement> GetAsync(string path, CancellationToken cancel)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancel, stop);
        await one.WaitAsync(both.Token);
        try
        {
            if (working is null)
                await CheckAsync(again: false, evenSoon: false, both.Token);
            for (var second = false; ; second = true)
            {
                try
                {
                    var answer = await api.GetAsync(working ?? throw new TwitchException(null) { Check = check == CheckResult.NoConnection ? check : CheckResult.Failed }, token, path, both.Token);
                    check = CheckResult.Good;
                    Renew();
                    return answer;
                }
                catch (TwitchException e) when (e.Status == 401 && !second)
                {
                    working = null; // the token has expired or was revoked
                    await CheckAsync(again: false, evenSoon: true, both.Token);
                }
                catch (TwitchException e) when (working is not null)
                {
                    check = e.Check;
                    Renew();
                    throw;
                }
            }
        }
        finally
        {
            one.Release();
        }
    }

    public void Dispose() => api.Dispose();

    private async Task CheckAsync(bool again, bool evenSoon, CancellationToken cancel)
    {
        if (files is not null && Directory.Exists(path))
        {
            var isNew = ReadFiles(again);
            if (fresh is not null)
                Renew(); // the request to delete the file goes away before the answer
            var isTime = failedAt is not { } at || around.Clock.GetElapsedTime(at) >= BeforeRepeat;
            if ((again || fresh is not null || working is null || failedAt is not null) && (isNew || evenSoon || isTime))
                await AskAsync(again, cancel);
        }
        else
        {
            (open, inFile, copy, fresh, unsaved, working, check) = (null, null, null, null, null, null, CheckResult.Good);
        }

        Renew();
    }

    /// <returns>The open file has appeared, changed or gone.</returns>
    private bool ReadFiles(bool again)
    {
        var now = files!.ReadOpen();
        var isNew = (now is null) != (open is null) || now is not null && !now.AsSpan().SequenceEqual(open);
        open = now;
        copy = files.ReadCopy(last: copy);
        if (isNew || again)
        {
            inFile = now is null ? null : TwitchKey.Parse(now);
            fresh = unsaved = null;
        }

        var known = inFile is null || inFile == copy || inFile == unsaved;
        if (isNew || again ? !known || rejected.Contains(inFile!) : !known && !rejected.Contains(inFile!))
            fresh = inFile;
        if (again)
            rejected.Clear();
        if (working != copy && working != unsaved && working != fresh)
            working = null;
        return isNew;
    }

    /// <summary>The token in hand stays until there is a new one or a refusal.</summary>
    private async Task AskAsync(bool again, CancellationToken cancel)
    {
        (check, failedAt) = (CheckResult.Good, null);
        var renew = again || fresh is null;
        if (fresh is { } key && await IsAcceptedAsync(key, cancel))
        {
            rejected.Remove(key);
            try
            {
                files!.Save(key);
                copy = key;
            }
            catch (Exception e)
            {
                log.Write("the copy of the key", e);
                unsaved = key;
            }

            return;
        }

        foreach (var other in new[] { unsaved, copy })
            if ((renew || working is null) && other is not null && !rejected.Contains(other) && await IsAcceptedAsync(other, cancel))
                return;
    }

    private async Task<bool> IsAcceptedAsync(TwitchKey key, CancellationToken cancel)
    {
        try
        {
            token = await api.TokenAsync(key, cancel);
            working = key;
        }
        catch (TwitchException e)
        {
            log.Write($"no token. {e.Message}"); // only the status
            if (!e.Refused)
            {
                (check, failedAt) = (e.Check, around.Clock.GetTimestamp());
                return false;
            }

            rejected.Add(key);
            if (working == key)
                working = null;
        }

        if (fresh == key)
            fresh = null;
        return working == key;
    }

    private void Renew()
    {
        var file = open is null ? KeyFile.None
            : inFile is null ? KeyFile.Unreadable
            : fresh is not null ? KeyFile.NotChecked
            : rejected.Contains(inFile) ? KeyFile.Rejected
            : KeyFile.Accepted;
        var ofCopy = file == KeyFile.Accepted && inFile == unsaved ? KeyCopy.NotSaved
            : copy is null ? KeyCopy.None
            : rejected.Contains(copy) ? KeyCopy.Rejected
            : KeyCopy.Works;
        var folder = path is null ? SecretsFolder.NotSet : Directory.Exists(path) ? SecretsFolder.There : SecretsFolder.Missing;
        var now = new KeyState(file, ofCopy, folder, path, check);
        if (now != state) // only names of states: nothing of the key, no path
            log.Write($"Twitch: file {file}, copy {ofCopy}, folder {folder}{(check == CheckResult.Good ? "" : $", {check}")}");
        state = now;
    }
}
