using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>STEP-1. The names are stored in the base: a used one is never renamed.</summary>
public enum StepName { Video, Chat, Speech, AlertWindows, AlertTexts, Selection, Layout, Render }

/// <summary>STEP-2. The names are stored in the base: a used one is never renamed. WaitsForClipLook is taken too: older bases have it (LAY-7).</summary>
public enum StepState
{
    Queued,
    Running,
    WaitsForGpu,
    WaitsForSpace,
    WaitsForLimit,
    WaitsForCamera,
    WaitsForSwearWords,
    WaitsAfterRestore,
    Done,
    Failed,
    Unavailable,
    Cancelled,
}

public static class Steps
{
    /// <summary>
    /// Records that the step begins (an attempt is counted before the launch), after everything a stranger left under
    /// its ready names is put aside: later it could not be told from the step's own (FILE-2).
    /// </summary>
    /// <param name="files">The ready files and folders of the step, without answers.jsonl: that one is only appended.</param>
    /// <param name="takeIfWhole">For the video and the chat: the check a file under the ready name, a stranger's or the step's own, must pass to be used as it is.</param>
    /// <returns>False: every file is already here and whole; nothing began, only <see cref="Complete"/> is left.</returns>
    public static bool Begin(Database database, long step, IReadOnlyList<string> files, Func<string, string?>? takeIfWhole = null)
    {
        if (takeIfWhole is not null && files.All(f => File.Exists(f) && takeIfWhole(f) is null))
            return false;
        if (database.Connection.Scalar<long>("SELECT begun FROM steps WHERE id = $id", ("$id", step)) == 0)
            foreach (var file in files)
                ReadyFile.PutAside(file, database.Clock);

        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            ReadyFile.Delete(ReadyFile.Part(file)); // unfinished, not a recording or a clip of rule 11
        }

        database.Write(_ =>
        {
            Update(database.Connection, step,
                "state = $state, attempts = attempts + 1, begun = 1, started_at = $at, finished_at = NULL, reason = NULL",
                ("$state", nameof(StepState.Running)), ("$at", database.Now()));
        });
        return true;
    }

    /// <summary>The mark "done"; what the step gave is written in the same transaction.</summary>
    public static void Complete(SqliteTransaction transaction, TimeProvider clock, long step) =>
        Update(transaction.Connection!, step,
            "state = $state, gpu_stops = 0, space_stops = 0, finished_at = $at, reason = NULL",
            ("$state", nameof(StepState.Done)), ("$at", Database.Stamp(clock)));

    internal static void Add(SqliteTransaction transaction, string recording, string? clip, params StepName[] names)
    {
        foreach (var name in names)
            transaction.Connection!.Execute(
                "INSERT INTO steps (recording_id, clip_id, name, state) VALUES ($recording, $clip, $name, $state)",
                ("$recording", recording), ("$clip", clip), ("$name", name.ToString()), ("$state", nameof(StepState.Queued)));
    }

    private static void Update(SqliteConnection connection, long step, string set, params (string, object?)[] values)
    {
        if (connection.Execute($"UPDATE steps SET {set} WHERE id = $id", [.. values, ("$id", step)]) != 1)
            throw new InvalidOperationException($"there is no step {step}");
    }
}
