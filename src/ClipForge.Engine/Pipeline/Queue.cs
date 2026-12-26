using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline;

/// <summary>A row of the table of steps. Clip is null for a step of the whole recording.</summary>
public sealed record StepRow(long Id, string Recording, Guid? Clip, StepName Name, StepState State, long Attempts, long SpaceStops,
    long Round, string? Reason, bool Begun, DateTimeOffset? FinishedAt);

/// <summary>STEP-11: what the user is told about a recording; the first that fits.</summary>
public enum RecordingState { NoClips, Failed, Unavailable, WaitsForUser, InQueue, Cancelled, Finished }

/// <param name="Steps">In the order of STEP-1, then clip by clip.</param>
/// <param name="Chat">yes, empty, none; null — not decided yet.</param>
public sealed record RecordingRow(string Id, string? NoClipsReason, string? Chat, bool VideoDeleted, IReadOnlyList<StepRow> Steps)
{
    public RecordingState State => NoClipsReason is not null ? RecordingState.NoClips
        : Has(StepState.Failed) ? RecordingState.Failed
        : Has(StepState.Unavailable) ? RecordingState.Unavailable
        : Steps.Any(s => s.State.WaitsForUser()) ? RecordingState.WaitsForUser
        : Steps.Any(s => s.State is not (StepState.Done or StepState.Cancelled)) ? RecordingState.InQueue
        : Has(StepState.Cancelled) ? RecordingState.Cancelled
        : RecordingState.Finished;

    /// <summary>
    /// The steps which are next: one of the recording or, after the selection, one of every clip (STEP-4). Whether it may
    /// start now is up to its state.
    /// </summary>
    public IEnumerable<StepRow> Next()
    {
        if (NoClipsReason is not null)
            return [];
        var chat = Steps.Single(s => s.Name == StepName.Chat);
        // SRC-6: after two failures the recording goes on, and the third attempt is made right before the selection.
        var next = Steps.FirstOrDefault(s => s.Clip is null && s.State != StepState.Done && (s != chat || s.Attempts != 2));
        if (next is null)
            return Steps.Where(s => s.Clip is not null && s.State != StepState.Done).DistinctBy(s => s.Clip);
        return [next.Name == StepName.Selection && chat.State != StepState.Done ? chat : next];
    }

    private bool Has(StepState state) => Steps.Any(s => s.State == state);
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

    public static bool WaitsForUser(this StepState state) => state is StepState.WaitsForCamera or StepState.WaitsForClipLook
        or StepState.WaitsForSwearWords or StepState.WaitsAfterRestore;

    /// <summary>In the order they were added.</summary>
    public static List<RecordingRow> Read(Database database, string? recording = null)
    {
        var steps = database.Connection.Query(
            """
            SELECT id, recording_id, clip_id, name, state, attempts, space_stops, round, reason, begun, finished_at FROM steps
            WHERE $recording IS NULL OR recording_id = $recording ORDER BY id
            """,
            r => new StepRow(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetGuid(2), Enum.Parse<StepName>(r.GetString(3)),
                Enum.Parse<StepState>(r.GetString(4)), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8),
                r.GetInt64(9) != 0, r.IsDBNull(10) ? null : r.GetDateTimeOffset(10)),
            ("$recording", recording)).ToLookup(s => s.Recording);
        return database.Connection.Query(
            """
            SELECT id, no_clips_reason, chat, video_deleted_at FROM recordings
            WHERE $recording IS NULL OR id = $recording ORDER BY added_at, rowid
            """,
            r => new RecordingRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                !r.IsDBNull(3), [.. steps[r.GetString(0)]]),
            ("$recording", recording));
    }

    /// <summary>Steps marked as done whose files are gone although a step not yet done reads them.</summary>
    internal static List<(StepRow Step, IReadOnlyList<string> Files)> Missing(Database database, IReadOnlyList<IStep> steps, RecordingRow recording)
    {
        if (recording.NoClipsReason is not null || recording.VideoDeleted)
            return [];
        var read = recording.Steps.Where(s => s.State is not (StepState.Done or StepState.Failed or StepState.Unavailable or StepState.Cancelled))
            .SelectMany(s => Reads.GetValueOrDefault(s.Name, []).Select(name => (name, Clip: name == StepName.Layout ? s.Clip : null))).ToHashSet();
        return [.. recording.Steps
            .Where(s => s.State == StepState.Done && read.Contains((s.Name, s.Clip)) && !(s.Name == StepName.Chat && recording.Chat == "none"))
            .Select(s => (s, Files: (IReadOnlyList<string>)[.. Files(database, steps, s).Where(f => !Path.Exists(f))]))
            .Where(s => s.Files.Count > 0)];
    }

    internal static IEnumerable<string> Files(Database database, IReadOnlyList<IStep> steps, StepRow row) =>
        steps.Single(s => s.Name == row.Name).Files(new StepJob(database, row)).Select(f => f.Path);

    /// <summary>CMD-6.</summary>
    public static void Cancel(Database database, string recording) => database.Write(transaction =>
    {
        if (Find(database, recording).State is RecordingState.NoClips or RecordingState.Cancelled or RecordingState.Finished)
            throw new RefusedException("запись уже закончена или отменена");
        database.Connection.Execute(
            "UPDATE steps SET state = 'Cancelled', reason = 'отменён пользователем' WHERE recording_id = $id AND state <> 'Done'", ("$id", recording));
        Log(transaction, database, JournalEvent.RecordingCancelled, "отменена пользователем", recording);
    });

    /// <summary>`retry`: what is done stays done, the rest begins with new attempts and a new round of questions (STEP-7).</summary>
    public static void Retry(Database database, IReadOnlyList<IStep> steps, string recording) => database.Write(transaction =>
    {
        if (!Find(database, recording).Steps.Any(s => s.State is StepState.Failed or StepState.Unavailable or StepState.Cancelled
                or StepState.WaitsAfterRestore) || Find(database, recording).NoClipsReason is not null)
            throw new RefusedException("повторять нечего: ошибки нет, и запись не ждёт повтора");
        const string again = """
            UPDATE steps SET state = 'Queued', attempts = 0, gpu_stops = 0, space_stops = 0, round = 0, reason = NULL, finished_at = NULL
            """;
        database.Connection.Execute($"{again} WHERE recording_id = $id AND state <> 'Done'", ("$id", recording));
        // Again and again: a step that is back in the queue may itself need a file that is lost.
        while (Missing(database, steps, Find(database, recording)) is { Count: > 0 } lost)
            foreach (var (step, _) in lost)
                database.Connection.Execute($"{again} WHERE id = $id", ("$id", step.Id));
        Log(transaction, database, JournalEvent.RecordingRequeued, "повтор по команде пользователя", recording);
    });

    private static RecordingRow Find(Database database, string recording) =>
        Read(database, recording).SingleOrDefault() ?? throw new RefusedException("такой записи нет");

    private static void Log(SqliteTransaction transaction, Database database, JournalEvent what, string reason, string recording) =>
        Journal.Write(transaction, database.Clock, new JournalEntry(Actor.User, what, reason) { RecordingId = recording });
}
