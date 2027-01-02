using ClipForge.Engine.Channels;
using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline;

/// <summary>A row of the table of steps. Clip is null for a step of the whole recording.</summary>
/// <param name="ClipDeleted">DEL-5: the user deleted the clip, its cancelled steps say nothing about the recording.</param>
public sealed record StepRow(long Id, string Recording, Guid? Clip, StepName Name, StepState State, long Attempts, long SpaceStops,
    long Round, string? Reason, bool Begun, DateTimeOffset? FinishedAt, bool ClipDeleted)
{
    /// <summary>FILE-4: a file under the ready name is this step's own; otherwise the base does not know it.</summary>
    public bool OwnsFiles => Begun || State == StepState.Done;

    /// <summary>CLIP-2: the user declined the clip, and no edit of it waits; or it is a step of the check, and no clip is in Checking.</summary>
    public bool Idle { get; init; }

    /// <summary>STEP-11: it says something about the recording. An undone idle step stays as it is, but never begins.</summary>
    public bool Counts => !ClipDeleted && (State == StepState.Done || !Idle);
}

/// <summary>STEP-11: what the user is told about a recording; the first that fits.</summary>
public enum RecordingState { NoClips, Failed, Unavailable, WaitsForUser, InQueue, Cancelled, Finished }

/// <param name="Steps">In the order of STEP-1, then clip by clip.</param>
/// <param name="Chat">yes, empty, none; null — not decided yet.</param>
public sealed record RecordingRow(string Id, string? NoClipsReason, string? Chat, bool VideoDeleted, IReadOnlyList<StepRow> Steps)
{
    /// <summary>No step begins. WATCH-2: its stream goes on or its recording is not ready; DEL-6: files of its former life are still to be deleted.</summary>
    public bool Held { get; init; }

    /// <summary>CHK-6: what has failed with a clip, each as a failed step of this clip.</summary>
    public IReadOnlyList<StepRow> CheckErrors { get; init; } = [];

    /// <summary>CMD-6, KEEP-7: the checks go on without the video and after a cancel, so they are nothing to cancel.</summary>
    public bool CanCancel => NoClipsReason is null && Steps.Any(s => s.Counts && !s.Name.IsCheck() && s.State is not (StepState.Done or StepState.Cancelled));

    public RecordingState State => NoClipsReason is not null ? RecordingState.NoClips
        : Has(StepState.Failed) || CheckErrors.Count > 0 ? RecordingState.Failed
        : Has(StepState.Unavailable) ? RecordingState.Unavailable
        : Steps.Any(s => s.Counts && s.State.WaitsForUser()) ? RecordingState.WaitsForUser
        : Steps.Any(s => s.Counts && s.State is not (StepState.Done or StepState.Cancelled)) ? RecordingState.InQueue
        : Has(StepState.Cancelled) ? RecordingState.Cancelled
        : RecordingState.Finished;

    /// <summary>
    /// The steps which are next: one of the recording or, after the selection, one of every clip (STEP-4), then one of the check. Whether it may
    /// start now is up to its state.
    /// </summary>
    public IEnumerable<StepRow> Next()
    {
        if (NoClipsReason is not null)
            return [];
        var making = Making().ToList();
        // CHK-1: after all clips are made. One that failed, was cancelled or waits for room is not in the way (STEP-4, CHK-4, KEEP-7).
        return making.Exists(s => s.State is StepState.Queued or StepState.Running or StepState.WaitsAfterRestore) ? making
            : making.Concat(Steps.Where(s => s.Name.IsCheck() && s.State != StepState.Done && s.Counts).Take(1));
    }

    private IEnumerable<StepRow> Making()
    {
        var chat = Steps.Single(s => s.Name == StepName.Chat);
        // SRC-6: after two failures the recording goes on, and the third attempt is made right before the selection. While the second one
        // is going it is already counted.
        var next = Steps.FirstOrDefault(s => s.Clip is null && !s.Name.IsCheck() && s.State != StepState.Done && (s != chat || s.Attempts != 2 || s.State == StepState.Running));
        if (next is null)
            return Steps.Where(s => s.Clip is not null && s.State != StepState.Done && s.Counts).DistinctBy(s => s.Clip);
        return [next.Name == StepName.Selection && chat.State != StepState.Done ? chat : next];
    }

    internal bool Has(StepState state) => Steps.Any(s => s.State == state && s.Counts);
}

/// <summary>The queue of recordings: reading it and the commands of the user about it.</summary>
public static class Queue
{
    /// <summary>Whose files a step reads.</summary>
    private static readonly Dictionary<StepName, StepName[]> Reads = new()
    {
        [StepName.Speech] = [StepName.Video],
        [StepName.AlertWindows] = [StepName.Video],
        [StepName.AlertTexts] = [StepName.AlertWindows],
        [StepName.Selection] = [StepName.Chat, StepName.Speech, StepName.AlertWindows, StepName.AlertTexts],
        [StepName.Layout] = [StepName.Video, StepName.Speech],
        [StepName.Render] = [StepName.Video, StepName.Speech, StepName.Layout],
    };

    private const string OfDeletedClip = "EXISTS (SELECT 1 FROM clips WHERE clips.id = steps.clip_id AND file_deleted_at IS NOT NULL)";
    private const string IsIdle = $"""
        (EXISTS (SELECT 1 FROM clips WHERE clips.id = steps.clip_id AND clips.state = 'Declined' AND edit IS NULL)
            OR {Steps.AreChecks} AND NOT EXISTS (SELECT 1 FROM clips WHERE clips.recording_id = steps.recording_id AND {ClipChecks.AreInChecking}))
        """;

    public static bool WaitsForUser(this StepState state) => state is StepState.WaitsForCamera or StepState.WaitsForSwearWords
        or StepState.WaitsAfterRestore;

    /// <summary>In the order they were added.</summary>
    public static List<RecordingRow> Read(Database database, string? recording = null)
    {
        // LAY-7: 'WaitsForClipLook' of an older program waited for the code that is here now.
        var steps = database.Connection.Query(
            $"""
            SELECT id, recording_id, clip_id, name, iif(state = 'WaitsForClipLook', 'Queued', state), attempts, space_stops, round, reason, begun, finished_at, {OfDeletedClip}, {IsIdle} FROM steps
            WHERE $recording IS NULL OR recording_id = $recording ORDER BY id
            """,
            r => new StepRow(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetGuid(2), Enum.Parse<StepName>(r.GetString(3)),
                Enum.Parse<StepState>(r.GetString(4)), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8),
                r.GetInt64(9) != 0, r.IsDBNull(10) ? null : r.GetDateTimeOffset(10), r.GetInt64(11) != 0)
            { Idle = r.GetBoolean(12) },
            ("$recording", recording)).ToLookup(s => s.Recording);
        var errors = database.Connection.Query(
            $"""
            SELECT recording_id, clip_id, part, error FROM checks JOIN clips ON clips.id = clip_id
            WHERE error <> '' AND {ClipChecks.AreInChecking} AND ($recording IS NULL OR recording_id = $recording) ORDER BY clips.rowid, checks.rowid
            """,
            r => (Recording: r.GetString(0), Clip: r.GetGuid(1), Name: Enum.Parse<CheckPart>(r.GetString(2)).Step(), Error: r.GetString(3)), ("$recording", recording))
            .Select(e => new StepRow(0, e.Recording, e.Clip, e.Name, StepState.Failed, steps[e.Recording].FirstOrDefault(s => s.Name == e.Name)?.Attempts ?? 0, 0, 0, e.Error, true, null, false))
            .ToLookup(e => e.Recording);
        return database.Connection.Query(
            """
            SELECT id, no_clips_reason, chat, video_deleted_at, EXISTS (SELECT 1 FROM streams
                WHERE streams.recording_id = recordings.id AND state IN ('Live', 'WaitsForRecording', 'NotReady'))
                OR EXISTS (SELECT 1 FROM deletions WHERE deletions.recording_id = recordings.id) FROM recordings
            WHERE $recording IS NULL OR id = $recording ORDER BY added_at, rowid
            """,
            r => new RecordingRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                !r.IsDBNull(3), [.. steps[r.GetString(0)]])
            { Held = r.GetBoolean(4), CheckErrors = [.. errors[r.GetString(0)]] },
            ("$recording", recording));
    }

    /// <summary>Steps marked as done whose files are gone although a step not yet done reads them.</summary>
    internal static List<(StepRow Step, IReadOnlyList<string> Files)> Missing(Database database, IReadOnlyList<IStep> steps, RecordingRow recording)
    {
        if (recording.NoClipsReason is not null || recording.VideoDeleted)
            return [];
        var read = recording.Steps.Where(s => s.Counts && s.State is not (StepState.Done or StepState.Failed or StepState.Unavailable or StepState.Cancelled))
            .SelectMany(s => Reads.GetValueOrDefault(s.Name, []).Select(name => (name, Clip: name == StepName.Layout ? s.Clip : null))).ToHashSet();
        return [.. recording.Steps
            .Where(s => s.State == StepState.Done && read.Contains((s.Name, s.Clip)) && !(s.Name == StepName.Chat && recording.Chat == "none"))
            .Select(s => (s, Files: (IReadOnlyList<string>)[.. Files(database, steps, s).Where(f => !Path.Exists(f))]))
            .Where(s => s.Files.Count > 0)];
    }

    internal static IEnumerable<string> Files(Database database, IReadOnlyList<IStep> steps, StepRow row) =>
        steps.Single(s => s.Name == row.Name).Files(new StepJob(database, row)).Select(f => f.Path);

    /// <summary>CMD-6.</summary>
    public static void Cancel(Database database, string recording) => database.Write(transaction => Cancel(transaction, database, recording));

    internal static void Cancel(SqliteTransaction transaction, Database database, string recording)
    {
        if (!Find(database, recording).CanCancel)
            throw new RefusedException("запись уже закончена или отменена");
        database.Connection.Execute(
            $"""
            UPDATE steps SET state = 'Cancelled', reason = 'отменён пользователем'
            WHERE recording_id = $id AND state <> 'Done' AND NOT {Steps.AreChecks} AND NOT {OfDeletedClip} AND NOT {IsIdle}
            """, ("$id", recording));
        database.Connection.Execute("UPDATE streams SET state = 'Queued' WHERE recording_id = $id", ("$id", recording)); // WATCH-2: not asked about any more
        Log(transaction, database, JournalEvent.RecordingCancelled, "отменена пользователем", recording);
    }

    /// <summary>`retry`: what is done stays done, but for the texts of donations before the selection; the rest begins with new attempts and a new round of questions (STEP-7).</summary>
    /// <param name="onlyStopped">WIN-5: for the window, where the loop is at work: a step that goes or just waits is left alone.</param>
    public static void Retry(Database database, IReadOnlyList<IStep> steps, string recording, bool onlyStopped = false) => database.Write(transaction =>
    {
        var found = Find(database, recording);
        var checks = found.CheckErrors.Count > 0; // KEEP-7: these are repeated without the video too
        if (found.VideoDeleted && !checks)
            throw new RefusedException(Channel.VideoDeleted);
        if (found.NoClipsReason is not null || !(checks || found.Has(StepState.Failed) || found.Has(StepState.Unavailable)
                || found.Has(StepState.Cancelled) || found.Has(StepState.WaitsAfterRestore)))
            throw new RefusedException("повторять нечего: ошибки нет, и запись не ждёт повтора");
        const string again = """
            UPDATE steps SET state = 'Queued', attempts = 0, gpu_stops = 0, space_stops = 0, round = 0, reason = NULL, finished_at = NULL
            """;
        var which = onlyStopped ? "state IN ('Failed', 'Unavailable', 'Cancelled', 'WaitsAfterRestore')" : "state <> 'Done'";
        database.Connection.Execute($"{again} WHERE recording_id = $id AND {which} AND ($video OR {Steps.AreChecks}) AND NOT ($checks AND state = 'Cancelled') AND NOT {OfDeletedClip} AND NOT {IsIdle}",
            ("$id", recording), ("$video", !found.VideoDeleted), ("$checks", checks)); // CHK-6: what the user has cancelled is not brought back by a failed check
        if (checks) // CHK-6: only what has failed, with a new round of questions
        {
            database.Connection.Execute("DELETE FROM checks WHERE error IS NOT NULL AND clip_id IN (SELECT id FROM clips WHERE recording_id = $id)", ("$id", recording));
            ClipStates.ConcludeAll(transaction, database.Clock, recording, CheckStep.Versions(steps, database.Folder));
            database.Connection.Execute($"UPDATE steps SET round = 0 WHERE recording_id = $id AND {Steps.AreChecks} AND state = 'Queued'", ("$id", recording));
        }

        // STEP-6: the texts of donations have no file of their own to miss. Those in answers.jsonl are not asked again.
        database.Connection.Execute($"""
            {again} WHERE recording_id = $id AND name = 'AlertTexts' AND state = 'Done'
            AND EXISTS (SELECT 1 FROM steps s WHERE s.recording_id = $id AND s.name = 'Selection' AND s.state <> 'Done')
            """, ("$id", recording));
        // Again and again: a step that is back in the queue may itself need a file that is lost.
        while (Missing(database, steps, Find(database, recording)) is { Count: > 0 } lost)
            foreach (var (step, _) in lost)
                database.Connection.Execute($"{again} WHERE id = $id", ("$id", step.Id));
        if (found.Has(StepState.Cancelled)) // WATCH-2: the day and the count anew
            database.Connection.Execute("UPDATE streams SET wait_since = $now, rejected = 0 WHERE recording_id = $id", ("$now", database.Now()), ("$id", recording));
        Log(transaction, database, JournalEvent.RecordingRequeued, "повтор по команде пользователя", recording);
    });

    /// <summary>CH-4: the camera of this channel is answered, in the same transaction; what waited for it goes on.</summary>
    internal static void CameraMarked(SqliteTransaction transaction, string channel) => transaction.Connection!.Execute(
        "UPDATE steps SET state = 'Queued', reason = NULL WHERE state = 'WaitsForCamera' AND recording_id IN (SELECT id FROM recordings WHERE channel_id = $id)", ("$id", channel));

    internal static RecordingRow Find(Database database, string recording) =>
        Read(database, recording).SingleOrDefault() ?? throw new RefusedException("такой записи нет");

    private static void Log(SqliteTransaction transaction, Database database, JournalEvent what, string reason, string recording) =>
        Journal.Write(transaction, database.Clock, new JournalEntry(Actor.User, what, reason) { RecordingId = recording });
}
