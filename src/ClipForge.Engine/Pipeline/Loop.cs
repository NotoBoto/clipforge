using System.Globalization;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Processes;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline;

/// <summary>How far the step with this number is (RUN-4); only for the screens, it is not in the base.</summary>
public sealed record GoingStep(long Id, StepProgress Progress);

/// <summary>`run`: one step at a time, while anything can go on without the user (STEP-1…STEP-11); in the window — until the exit (WIN-1).</summary>
public sealed class Loop(Database database, Surroundings around, TechLog log, Action<string> say)
{
    private const long GiB = 1L << 30;
    private const long Reserve = 5 * GiB, Least = 2 * GiB;
    private const int Attempts = 3, Stops = 3;

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1), AfterSpaceStop = TimeSpan.FromMinutes(10), CardCheck = TimeSpan.FromSeconds(15);

    private readonly CardGuard guard = new(around.Card);

    // Only for this start of `run`: when a waiting step is looked at again, and how much room it asked for.
    private readonly Dictionary<(string, long), DateTimeOffset> looks = []; // by the recording too: after a deletion (DEL-6) the base gives a number of a step again
    private readonly Dictionary<(string, long), long> needs = [];

    private readonly SemaphoreSlim wake = new(0);

    // DB-7, LOG-1: the last day when it was done, and when it failed after that.
    private DateOnly? tidied;
    private DateTimeOffset? failedToTidy;
    private CancellationToken exit;

    /// <summary>WIN-1: nothing to do is not the end, the loop waits.</summary>
    public bool StaysOpen { get; init; }

    public Helpers Helpers { get; } = new(around.CloseLimit);

    private volatile bool paused;

    /// <summary>WIN-2: no step begins. For the window only: `run` is asked for by hand and works.</summary>
    public bool Paused { get => paused; set => paused = value; }

    /// <summary>The last progress a step reported; read from another thread. The step may have ended since.</summary>
    public GoingStep? Going => going;

    private volatile GoingStep? going;

    private DataFolder Folder => database.Folder;
    private DateTimeOffset Now => around.Clock.GetUtcNow();

    public async Task RunAsync(CancellationToken cancel)
    {
        (tidied, failedToTidy, exit) = (null, null, cancel);
        TidyDaily();
        Recover();
        var isAsked = false;
        TechLog? said = log; // once for a start: it is tried every minute
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            TidyDaily();
            ChannelDeletion.Finish(database, around.OnDelete, said);
            said = null;
            RequeueMissing();
            RestartPauses();
            if (Paused)
            {
                await around.WaitAsync(Minute, wake, cancel);
                continue;
            }

            if (!isAsked) // not during the pause: nothing would look at the answer, and the screen would no longer say what is missing
                AskAgain();
            isAsked = true;
            var now = Now; // one for all: between two looks at the clock a pause may end
            var waiting = Queue.Read(database).Where(r => !r.Held).SelectMany(r => r.Next())
                .Where(s => s.State is StepState.Queued or StepState.WaitsForGpu or StepState.WaitsForSpace or StepState.WaitsForLimit && !Helpers.IsHeld(s.Recording))
                .Select(s => (Step: s, At: NotBefore(s, now))).ToList();
            if (waiting.Count == 0 && !StaysOpen)
                return;
            if (waiting.FirstOrDefault(s => s.At <= now).Step is { } step)
                await TakeAsync(step);
            else // in short pieces: the PC may sleep, the clock may be moved
                await around.WaitAsync(waiting.Select(s => s.At - now).Append(Minute).Min(), wake, cancel);
        }
    }

    /// <summary>The queue was changed from another thread: look at it now.</summary>
    public void Wake() => wake.Release();

    /// <summary>
    /// The copy of the base (DB-7) and the old logs (LOG-1): at the start and once a day, for the window works for weeks. A failure
    /// at the start stops the loop, as ever; later it is only written down and repeated in an hour.
    /// </summary>
    private void TidyDaily()
    {
        var today = DateOnly.FromDateTime(around.Clock.GetLocalNow().DateTime);
        if (tidied == today || (failedToTidy is { } at && (Now - at).Duration() < TimeSpan.FromHours(1)))
            return;
        try
        {
            TechLog.DeleteOld(Folder.Logs, around.Clock);
            Backup.MakeDaily(database);
            (tidied, failedToTidy) = (today, null);
        }
        catch (Exception e) when (tidied is not null)
        {
            failedToTidy = Now;
            log.Write("the daily copy", e);
        }
    }

    /// <summary>What the former start left (STEP-5, STEP-10).</summary>
    private void Recover()
    {
        CleanTemp();
        foreach (var step in Queue.Read(database).SelectMany(r => r.Steps).Where(s => s.State != StepState.Done))
        {
            CleanParts(step);
            if (step.State == StepState.Running)
            {
                var last = step.Attempts >= Attempts;
                if (last && !MayBeReady(step))
                    GiveUp(step, "прерван, попытки кончились", step.Attempts);
                else
                    Set(step, StepState.Queued, last ? "прерван, попытки кончились" : "прерван, начнётся заново", step.Attempts, ended: true);
            }
        }
    }

    /// <summary>What the user could have answered since the former start (STEP-11).</summary>
    private void AskAgain()
    {
        foreach (var step in Queue.Read(database).SelectMany(r => r.Steps).Where(s => s.State.WaitsForUser() && s.State != StepState.WaitsAfterRestore))
            Set(step, StepState.Queued, null, step.Attempts);
    }

    /// <summary>FILE-2: a video or a chat has its ready name, maybe only the mark is missing. Worth one more look after the last attempt.</summary>
    private bool MayBeReady(StepRow row) =>
        around.Steps.Single(s => s.Name == row.Name).TakesWholeFiles && Queue.Files(database, around.Steps, row).All(File.Exists);

    /// <summary>A lost file is made again (docs/ARCHITECTURE.md, section 6). The attempts stay counted, or this could go on for ever.</summary>
    private void RequeueMissing()
    {
        // Again and again: a step that is back in the queue may itself need a file that is lost.
        while (Queue.Read(database).Where(r => r.Steps.All(s => s.State != StepState.WaitsAfterRestore))
            .SelectMany(r => Queue.Missing(database, around.Steps, r)).ToList() is { Count: > 0 } lost)
            foreach (var (step, _) in lost)
                if (step.Attempts >= Attempts)
                    GiveUp(step, "готовый файл пропал, попытки кончились", step.Attempts);
                else
                    Set(step, StepState.Queued, "готовый файл пропал", step.Attempts);
    }

    /// <summary>An end in the future: the clock was moved back, nothing says how much of the pause is over, so it begins anew.</summary>
    private void RestartPauses() => database.Write(_ =>
    {
        database.Connection.Execute("UPDATE steps SET finished_at = $now WHERE finished_at > $now AND state IN ('Queued', 'WaitsForSpace', 'WaitsForGpu')",
            ("$now", database.Now()));
    });

    /// <summary>SRC-5; a step without the network has nothing to wait for.</summary>
    internal static TimeSpan Pause(StepRow step) => step switch
    {
        { State: StepState.Queued, Name: StepName.Video or StepName.Chat, Attempts: 1 } => Minute,
        { State: StepState.Queued, Name: StepName.Video or StepName.Chat, Attempts: 2 } => TimeSpan.FromMinutes(10),
        _ => TimeSpan.Zero,
    };

    private DateTimeOffset NotBefore(StepRow step, DateTimeOffset now)
    {
        var at = step.FinishedAt is { } end ? end + (step.State == StepState.WaitsForSpace ? AfterSpaceStop : Pause(step)) : DateTimeOffset.MinValue;
        return looks.TryGetValue(Key(step), out var look) && look > at && look <= now + Minute ? look : at;
    }

    /// <summary>
    /// WIN-2…WIN-4: until the turn is given back, a pause, a cancel and a deletion of this recording wait for this step to close. What they
    /// or a repeat did after the row was read is seen here, and so is a stream that is live again (WATCH-2).
    /// </summary>
    private async Task TakeAsync(StepRow row)
    {
        around.OnTake();
        using var turn = Helpers.Begin(row.Recording, exit, isStep: true);
        if (turn is null || Paused || !IsAsRead(row) || Queue.Find(database, row.Recording).Held)
            return;
        try
        {
            await TryAsync(row, turn.Stop);
        }
        catch (OperationCanceledException) when (!exit.IsCancellationRequested)
        {
            log.Write($"{Words.Of(row)}: stopped by a button");
        }
    }

    /// <summary>Checks that the step may start and starts it.</summary>
    private async Task TryAsync(StepRow row, CancellationToken cancel)
    {
        var step = around.Steps.Single(s => s.Name == row.Name);
        var needed = needs.GetValueOrDefault(Key(row), row.Name == StepName.Video ? StepJob.DownloadReserve : ReserveOf(row));
        // DISK-1. A size that is not known yet counts as nothing; a file that may be there already is looked at by the step first (FILE-2).
        if (row.Name == StepName.Video && (needs.ContainsKey(Key(row)) || !File.Exists(Folder.Video(row.Recording)))
            && RecordingsLimit.Reached(database, (needed - StepJob.DownloadReserve) / 2) is { } full)
        {
            Wait(row, StepState.WaitsForLimit, full, Minute);
            return;
        }

        if (around.FreeBytes(Folder.Root) < needed)
            CleanUp(row); // what another program held after the last attempt
        if (around.FreeBytes(Folder.Root) is var free && free < needed)
        {
            Wait(row, StepState.WaitsForSpace, NoSpace(free, needed), Minute);
            return;
        }

        if (row.Name == StepName.Selection && database.Write(_ => // together, or a camera saved in between would leave it waiting (WIN-6)
        {
            if (Channel.Current(database, row.Recording).Camera is not null)
                return false;
            database.Connection.Execute($"UPDATE steps SET state = 'WaitsForCamera', reason = NULL, finished_at = NULL WHERE {AsRead}", Read(row));
            return true;
        }))
        {
            Say(row, Words.Of(StepState.WaitsForCamera));
            return;
        }

        CardReading? card = null;
        if (step.CardStartMiB is { } limit)
        {
            (var may, card, _) = await guard.CheckStartAsync(limit, cancel);
            if (!may)
            {
                Wait(row, StepState.WaitsForGpu, card is null ? "видеокарта не отвечает"
                    : $"занято {card.UsedMiB} МиБ, нужно не больше {limit}; {card.TemperatureC} °C, нужно не больше {CardGuard.StartC}", CardCheck);
                return;
            }
        }

        looks.Remove(Key(row));
        needs.Remove(Key(row));
        going = null;
        using var stepLog = TechLog.ForStep(Folder.Logs, row.Name.ToString(), around.Clock);
        stepLog.Write($"recording {row.Recording}, clip {row.Clip}, attempt {row.Attempts + 1}" + (card is null ? "" : $", video card: {card}"));
        await StartAsync(step, row, new StepJob(database, row, stepLog, step.CardStartMiB is null ? null : guard)
        {
            FreeBytes = () => around.FreeBytes(Folder.Root),
            OnProgress = progress => going = new(row.Id, progress),
        }, cancel);
    }

    /// <summary>CHK-4: the check makes almost nothing, and only checked clips can be decided about to free the disk.</summary>
    private static long ReserveOf(StepRow row) => row.Name.IsCheck() ? Least : Reserve;

    private async Task StartAsync(IStep step, StepRow row, StepJob job, CancellationToken cancel)
    {
        StepResult result;
        try
        {
            // CH-5: from here on the recording keeps this part of the profile.
            if (row.Name == StepName.Speech)
                Channel.FixForSpeech(database, row.Recording);
            if (row.Name == StepName.Selection)
                Channel.FixForSelection(database, row.Recording);
            CleanTemp();
            var files = step.Files(job);
            var wrongs = new Dictionary<string, string?>();
            if (step.TakesWholeFiles)
                foreach (var file in files.Where(f => File.Exists(f.Path)))
                    wrongs[file.Path] = await CheckAsync(row, file, file.Path, cancel);
            if (row.Attempts >= Attempts && files.FirstOrDefault(f => wrongs.GetValueOrDefault(f.Path, "") is not null) is { } bad) // it was only a look (MayBeReady)
            {
                GiveUp(row, $"{Path.GetFileName(bad.Path)}: {wrongs.GetValueOrDefault(bad.Path, "файла нет")}; попытки кончились", row.Attempts);
                return;
            }

            if (!Steps.Begin(database, row.Id, [.. files.Select(f => f.Path)], step.TakesWholeFiles ? path => wrongs[path] : null))
            {
                Complete(row, transaction => step.SaveTaken(transaction, job));
                return;
            }

            // CHK-5: a clip may have come back after the row was read, and then these are new attempts.
            if (row.Name.IsCheck())
                row = row with { Attempts = database.Connection.Scalar<long>("SELECT attempts FROM steps WHERE id = $id", ("$id", row.Id)) - 1 };
            Say(row, "начат");
            (result, var full) = await WatchAsync(step, job, cancel);
            if (result is StepResult.Done done)
            {
                if (row.Name == StepName.Selection && !IsDone(row))
                    result = new StepResult.Error("отбор закончился, но ничего не сохранил"); // not "0 clips" (SEL-14)
                else if (await CommitAsync(row, files, cancel) is { } wrong)
                    result = new StepResult.Failed(wrong);
                else
                {
                    Complete(row, done.Save);
                    return;
                }
            }
            else if (full)
                result = new StepResult.DiskFull();
        }
        catch (NoSpaceException e)
        {
            needs[Key(row)] = e.Needed;
            looks[Key(row)] = Now + Minute;
            var left = NoSpace(around.FreeBytes(Folder.Root), e.Needed);
            CleanUp(row);
            Set(row, e.Limit is null ? StepState.WaitsForSpace : StepState.WaitsForLimit, e.Limit ?? left, row.Attempts);
            return;
        }
        catch (RecordingGoneException e)
        {
            result = e.NotReady && row.Name == StepName.Video ? new StepResult.NotReady(e.Message) : new StepResult.Unavailable(e.Message);
        }
        catch (SettingsException e)
        {
            job.Log?.Write("the step", e);
            result = new StepResult.Error(e.Message);
        }
        catch (Exception e)
        {
            job.Log?.Write("the step", e);
            result = IsDiskFull(e) ? new StepResult.DiskFull()
                : new StepResult.Failed(e is RefusedException ? e.Message : $"ошибка программы: {e.GetType().Name}");
        }

        // Before anything is written: the leftovers may be all that fills the disk.
        var free = around.FreeBytes(Folder.Root);
        CleanUp(row);

        // CHK-5: a clip that came back meanwhile has given the step new attempts.
        if (row.Name.IsCheck() && database.Connection.Scalar<long>("SELECT attempts FROM steps WHERE id = $id", ("$id", row.Id)) == 0)
            row = row with { Attempts = 0 };

        // The selection has already saved its clips and then was stopped or failed: a repeat would make them again (DB-4).
        if (IsDone(row))
        {
            Say(row, "сделан");
            return;
        }

        if (cancel.IsCancellationRequested)
        {
            // CMD-5, WIN-2: not an attempt; after a button it goes on without the pause between attempts.
            Set(row, StepState.Queued, "остановлен, начнётся заново", row.Attempts, ended: exit.IsCancellationRequested);
            cancel.ThrowIfCancellationRequested();
        }

        if (result is StepResult.Failed && free < Least)
            result = new StepResult.DiskFull();
        Settle(row, result, free);
    }

    /// <summary>The step with an eye on the disk. The flag: it was closed because the room was ending.</summary>
    private async Task<(StepResult Result, bool Full)> WatchAsync(IStep step, StepJob job, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var full = false;
        var work = Task.Run(() => step.RunAsync(job, stop.Token), CancellationToken.None);
        try
        {
            while (await Task.WhenAny(work, Task.Delay(around.SpaceCheck, stop.Token)) != work && !stop.IsCancellationRequested)
            {
                full = around.FreeBytes(Folder.Root) < Least;
                if (full)
                    await stop.CancelAsync();
            }

            return (await work, full);
        }
        catch (Exception) when (full)
        {
            return (new StepResult.DiskFull(), full);
        }
        finally
        {
            await stop.CancelAsync();
            await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>FILE-2: check, flush, rename. Null or what is wrong.</summary>
    private async Task<string?> CommitAsync(StepRow row, IReadOnlyList<StepFile> files, CancellationToken cancel)
    {
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.Path);
            var made = file.Check is null ? file.Path : ReadyFile.Part(file.Path);
            if (!Path.Exists(made))
                return $"{name}: файла нет";
            if (file.Check is null)
                continue;
            if (await CheckAsync(row, file, made, cancel) is { } wrong)
                return $"{name}: {wrong}";
            ReadyFile.Commit(file.Path, _ => null);
        }

        return null;
    }

    /// <summary>A chat that is in order itself and cannot be got again is better taken than lost; a video is never taken without comparing (FILE-3).</summary>
    private async Task<string?> CheckAsync(StepRow row, StepFile file, string path, CancellationToken cancel)
    {
        try
        {
            return await file.Check!(path, cancel);
        }
        catch (RecordingGoneException e) when (row.Name == StepName.Chat)
        {
            log.Write($"{Path.GetFileName(path)}: taken without comparing: {e.Message}");
            return null;
        }
    }

    private bool IsDone(StepRow row) =>
        database.Connection.Scalar<string>("SELECT state FROM steps WHERE id = $id", ("$id", row.Id)) == nameof(StepState.Done);

    private void Complete(StepRow row, Action<SqliteTransaction>? save)
    {
        database.Write(transaction =>
        {
            save?.Invoke(transaction);
            if (!IsDone(row)) // the selection marks itself
                Steps.Complete(transaction, around.Clock, row.Id);
            if (row.Name.IsCheck())
                ClipStates.ConcludeAll(transaction, around.Clock, row.Recording, CheckStep.Versions(around.Steps, Folder));
            if (row.Name == StepName.Speech && new FileInfo(Folder.Transcript(row.Recording)) is { Exists: true }
                && File.ReadLines(Folder.Transcript(row.Recording)).All(string.IsNullOrWhiteSpace))
                SelectionResult.FinishWithoutClips(transaction, around.Clock, row.Recording, "в записи нет речи"); // ASR-4
        });
        Say(row, "сделан");
    }

    /// <param name="free">The room as the step left it, before the cleaning.</param>
    private void Settle(StepRow row, StepResult result, long free)
    {
        switch (result)
        {
            case StepResult.Failed failed:
                if (row.Attempts + 1 > Attempts || (row.Attempts + 1 == Attempts && !MayBeReady(row)))
                    GiveUp(row, failed.Reason, row.Attempts + 1, failed.NewRound);
                else
                    Set(row, StepState.Queued, failed.Reason, row.Attempts + 1, ended: true, failed.NewRound);
                break;
            case StepResult.Error error:
                Set(row, StepState.Failed, error.Reason, row.Attempts + 1, ended: true); // the chat too: `retry` brings it back
                break;
            case StepResult.NotReady no when GoBack(no.Downloaded):
                Say(row, no.Reason);
                break;
            case StepResult.NotReady no:
                Settle(row, new StepResult.Unavailable(no.Reason), free);
                break;
            case StepResult.Unavailable { Reason: var reason }:
                if (row.Name == StepName.Chat)
                    GiveUp(row, reason, row.Attempts);
                else
                    Set(row, StepState.Unavailable, reason, row.Attempts, ended: true);
                break;
            case StepResult.NoSwearWords no:
                // CH-5: the selection has not begun, so what is changed in the profile during the wait still counts. After it the profile stays.
                if (row.Name == StepName.Selection)
                    database.Write(_ => { database.Connection.Execute("UPDATE recordings SET profile_selection = NULL WHERE id = $id", ("$id", row.Recording)); });
                Set(row, StepState.WaitsForSwearWords, no.Reason, row.Attempts);
                break;
            case StepResult.CardStopped { Reason: var reason }:
                Stopped("gpu_stops", StepState.WaitsForGpu, $"остановлен: {reason}");
                break;
            case StepResult.DiskFull:
                Stopped("space_stops", StepState.WaitsForSpace, $"место кончилось посреди шага: {NoSpace(free, ReserveOf(row))}");
                break;
        }

        // WATCH-2: together with the row of the stream, or after a crash the count of the attempts or of the files would be wrong.
        bool GoBack(bool downloaded) => database.Write(transaction =>
        {
            if (!IsAsRead(row))
                return true; // cancelled meanwhile: it stays so
            if (!WatchedStream.Return(transaction, around.Clock, row.Recording, downloaded))
                return false;
            database.Connection.Execute("UPDATE steps SET state = 'Queued', reason = NULL, attempts = $attempts, finished_at = NULL WHERE id = $id",
                ("$attempts", row.Attempts), ("$id", row.Id));
            return true;
        });

        // GPU-4, STEP-8: not an attempt, but not for ever either; the count is in the base.
        void Stopped(string count, StepState wait, string reason)
        {
            var stops = database.Write(_ => database.Connection.Scalar<long>(
                $"UPDATE steps SET {count} = {count} + 1 WHERE {AsRead} RETURNING {count}", Read(row)));
            Set(row, stops >= Stops ? StepState.Failed : wait, stops >= Stops ? $"{reason}; {Stops} раза подряд" : reason, row.Attempts, ended: true);
        }
    }

    /// <summary>No more attempts: an error, but a recording goes on without its chat (SRC-6).</summary>
    private void GiveUp(StepRow row, string reason, long attempts, bool newRound = false)
    {
        if (row.Name != StepName.Chat)
        {
            Set(row, StepState.Failed, reason, attempts, ended: true, newRound);
            return;
        }

        if (database.Write(transaction =>
        {
            if (!IsAsRead(row))
                return false;
            database.Connection.Execute("UPDATE recordings SET chat = 'none' WHERE id = $id", ("$id", row.Recording));
            Steps.Complete(transaction, around.Clock, row.Id);
            return true;
        }))
            Say(row, $"БЕЗ ЧАТА, чат не получен: {reason}");
    }

    /// <summary>The numbers in the base are always the last ones, for `status`; said once for every wait and start of `run`.</summary>
    private void Wait(StepRow row, StepState state, string reason, TimeSpan next)
    {
        var isNew = row.State != state || !looks.ContainsKey(Key(row));
        looks[Key(row)] = Now + next;
        if (isNew || row.Reason != reason)
            Set(row, state, reason, row.Attempts, silent: !isNew);
    }

    // The buttons write from another thread: a step they changed after the row was read is left as they made it. Only the loop writes
    // 'Running', so that one is its own. A deleted video is not downloaded again (DEL-4), and a lost file of a recording is not made
    // again once it was cancelled and nothing reads it.
    // KEEP-7: the check does not read the video.
    private const string AsRead = $"""
        id = $id AND recording_id = $of AND (state = 'Running' OR attempts = $was_attempts AND iif(state = 'WaitsForClipLook', 'Queued', state) = $was)
        AND ({Steps.AreChecks}
            OR NOT EXISTS (SELECT 1 FROM recordings WHERE id = recording_id AND video_deleted_at IS NOT NULL))
        AND (state <> 'Done' OR EXISTS (SELECT 1 FROM steps other WHERE other.recording_id = steps.recording_id
            AND other.state NOT IN ('Done', 'Failed', 'Unavailable', 'Cancelled')))
        """;

    private bool IsAsRead(StepRow row) => database.Connection.Scalar<long>($"SELECT count(*) FROM steps WHERE {AsRead}", Read(row)) > 0;

    private static (string, long) Key(StepRow row) => (row.Recording, row.Id);

    private static (string, object?)[] Read(StepRow row) => [("$id", row.Id), ("$of", row.Recording), ("$was", row.State.ToString()), ("$was_attempts", row.Attempts)];

    /// <param name="ended">The step was going: pauses are counted from this moment.</param>
    private void Set(StepRow row, StepState state, string? reason, long attempts, bool ended = false, bool newRound = false,
        bool silent = false)
    {
        if (state == StepState.Failed && row.Name.IsCheck())
        {
            FailCheck(row, reason!, attempts);
            return;
        }

        var changed = database.Write(_ => database.Connection.Execute(
            $"""
            UPDATE steps SET state = $state, reason = $reason, attempts = $attempts, finished_at = $at, round = iif($new, 0, round)
            WHERE {AsRead}
            """,
            [("$state", state.ToString()), ("$reason", reason), ("$attempts", attempts), ("$at", ended ? database.Now() : null),
                ("$new", newRound), .. Read(row)]));
        if (changed > 0 && !silent)
            Say(row, reason is null ? Words.Of(state) : $"{Words.Of(state)}: {reason}");
    }

    /// <summary>CHK-6: no more attempts, but it is the clips that have the error, so those with all their answers and the other parts go on.</summary>
    private void FailCheck(StepRow row, string reason, long attempts)
    {
        if (database.Write(transaction =>
        {
            if (!IsAsRead(row))
                return false;
            ((CheckStep)around.Steps.Single(s => s.Name == row.Name)).Fail(transaction, Folder, row.Recording, reason);
            database.Connection.Execute("UPDATE steps SET attempts = $attempts WHERE id = $id", ("$attempts", attempts), ("$id", row.Id)); // the screens say how many
            Steps.Complete(transaction, around.Clock, row.Id);
            ClipStates.ConcludeAll(transaction, around.Clock, row.Recording, CheckStep.Versions(around.Steps, Folder));
            return true;
        }))
            Say(row, $"{Words.Of(StepState.Failed)}: {reason}");
    }

    private void Say(StepRow row, string what)
    {
        say($"{Words.Of(row)}: {what}");
        log.Write($"{Words.Of(row)}: {what}");
    }

    /// <summary>Only unfinished files: one step works at a time, so everything in tmp\ is its own too.</summary>
    private void CleanUp(StepRow row)
    {
        CleanParts(row);
        CleanTemp();
    }

    private void CleanTemp()
    {
        if (!Directory.Exists(Folder.Temp))
            return;
        foreach (var path in Directory.EnumerateFileSystemEntries(Folder.Temp))
            Clean(path);
    }

    private void CleanParts(StepRow row)
    {
        foreach (var file in Queue.Files(database, around.Steps, row))
            Clean(ReadyFile.Part(file));
    }

    /// <summary>Unfinished files that another program holds are left for the next time.</summary>
    private void Clean(string path)
    {
        try
        {
            if (Path.Exists(path))
                ReadyFile.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write("cleaning", e);
        }
    }

    private static string NoSpace(long free, long needed) =>
        string.Create(CultureInfo.InvariantCulture, $"свободно {(double)free / GiB:0.#} ГиБ, нужно {(double)needed / GiB:0.#} ГиБ");

    // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL, SQLITE_FULL
    internal static bool IsDiskFull(Exception e) => e is IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) }
        or SqliteException { SqliteErrorCode: 13 };
}
