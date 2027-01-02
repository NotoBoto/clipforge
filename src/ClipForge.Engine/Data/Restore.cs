using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>DB-8: the way back to a copy. The caller holds the lock of the data folder and has no connection open.</summary>
public static class Restore
{
    // This order matters: a base renamed away without its -wal would silently lose the last changes,
    // and a -journal left behind would be played into the restored one. All of them move only if they are there.
    private static readonly string[] Suffixes = ["", "-journal", "-wal", "-shm"];

    public static void Run(DataFolder folder, string copy, TimeProvider? clock = null) =>
        Run(folder, copy, clock ?? TimeProvider.System, _ => { });

    /// <param name="point">Called before and after every rename; tests break the work there.</param>
    internal static void Run(DataFolder folder, string copy, TimeProvider clock, Action<string> point)
    {
        if (!File.Exists(copy))
            throw new RefusedException($"такой копии нет; нужен путь к файлу из {folder.Backups}");
        if (Read(() => Database.Mark(copy)) != Database.CopyMark)
            throw new RefusedException("это не копия базы ClipForge");
        var ready = folder.Database + ".restore";
        // Prepare clears these places first, and the copy itself is never changed.
        if (Suffixes.Any(s => Path.GetFullPath(copy).Equals(ready + s, StringComparison.OrdinalIgnoreCase)))
            throw new RefusedException("это место занимает сам restore; переименуйте файл копии и повторите restore");
        RefuseIfBusy(folder);

        try
        {
            Prepare(folder, copy, ready, clock);
        }
        catch (Exception e) when (e is RefusedException or SqliteException)
        {
            Backup.Clean(ready);
            throw e as RefusedException ?? new RefusedException("копия повреждена, или на диске нет места", e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RefusedException($"не записать {Path.GetFileName(ready)}: файл занят другой программой, или на диске нет места; "
                + "исправьте и повторите restore", e);
        }

        string? target = null;
        foreach (var suffix in Suffixes)
        {
            var file = folder.Database + suffix;
            if (!File.Exists(file))
                continue;
            target ??= ReplacedFolder(folder, suffix, clock);
            Rename(file, Path.Combine(target, Path.GetFileName(file)), point);
        }

        Rename(ready, folder.Database, point);
    }

    /// <summary>There is no base, but traces of one: an empty base in its place would hide the loss.</summary>
    internal static bool IsUnfinished(DataFolder folder) =>
        File.Exists(folder.Database + ".restore") || File.Exists(folder.Database + "-wal") || File.Exists(folder.Database + "-journal")
        || Backup.Copies(folder).Count > 0 || Replaced(folder).Count > 0;

    /// <summary>The copy itself is only read: everything is done to the new file.</summary>
    private static void Prepare(DataFolder folder, string copy, string ready, TimeProvider clock)
    {
        Backup.Clean(ready);
        Read(() =>
        {
            File.Copy(copy, ready);
            File.SetAttributes(ready, FileAttributes.Normal);
            return true;
        });
        using (var connection = Database.Connect(ready))
        {
            if (connection.Scalar<string>("PRAGMA integrity_check") != "ok")
                throw new RefusedException("копия повреждена");
            if (Database.Version(connection) > Database.Migrations.Count)
                throw new RefusedException("копия новее программы; обновите программу");
            connection.Execute("PRAGMA journal_mode=DELETE");
            Database.Migrate(connection, clock, Database.Migrations);

            using var transaction = connection.BeginTransaction();
            connection.Execute($"PRAGMA application_id={Database.BaseMark}");
            // The copy does not know what was done after it: files under the ready names are strangers now (FILE-2).
            connection.Execute("UPDATE steps SET begun = 0");
            // EDT-6: a pending edit is cancelled first, or it would make a finished recording wait.
            connection.Execute("UPDATE steps SET state = 'Done' WHERE name IN ('Layout', 'Render') AND clip_id IN (SELECT id FROM clips WHERE edit IS NOT NULL)");
            connection.Execute("UPDATE clips SET edit = NULL");
            // CLIP-2: steps of a declined clip stay as they are, or its failure would be lost.
            connection.Execute(
                """
                UPDATE steps SET state = $state, reason = 'возврат к копии базы'
                WHERE state NOT IN ('Done', 'Cancelled') AND recording_id IN (SELECT id FROM unfinished_recordings)
                    AND NOT EXISTS (SELECT 1 FROM clips WHERE clips.id = steps.clip_id AND clips.state = 'Declined')
                """, ("$state", nameof(StepState.WaitsAfterRestore)));
            // DEL-6: what lies under these numbers may have been made after the copy.
            connection.Execute("DELETE FROM deletions");
            Publishing.Releases.Restored(transaction, clock);
            ClipStates.Restored(transaction, clock, folder);
            // WIN-8: nor what was deleted or cancelled after it, so a recording found from the former bound must not download itself.
            connection.Execute("UPDATE channels SET after_restore = 1");
            connection.Execute("UPDATE streams SET after_restore = 1 WHERE state IN ('Live', 'WaitsForRecording', 'NoRecording', 'Skipped')");
            Journal.Write(transaction, clock, new JournalEntry(Actor.User, JournalEvent.Restored, "возврат к копии базы")
            {
                Details = JsonSerializer.Serialize(new { copy = Path.GetFileName(copy) }, Journal.Json),
            });
            transaction.Commit();
        }

        ReadyFile.Flush(ready);
    }

    /// <summary>Where the replaced files go. Leftovers of a broken attempt join their base in the last folder.</summary>
    private static string ReplacedFolder(DataFolder folder, string first, TimeProvider clock)
    {
        if (Replaced(folder).LastOrDefault() is { } last
            && (Directory.GetFileSystemEntries(last).Length == 0
                || (first != "" && Suffixes.All(s => !File.Exists(folder.Database + s)
                    || !File.Exists(Path.Combine(last, Path.GetFileName(folder.Database) + s))))))
            return last;
        var path = DataFolder.Free(Path.Combine(folder.Backups, $"replaced-{Database.FileStamp(clock)}"));
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RefusedException($"для прежней базы не создать папку {path}; исправьте и повторите restore", e);
        }

        return path;
    }

    private static List<string> Replaced(DataFolder folder) => !Directory.Exists(folder.Backups)
        ? []
        : [.. Directory.EnumerateDirectories(folder.Backups, "replaced-*").Order(StringComparer.OrdinalIgnoreCase)];

    private static void RefuseIfBusy(DataFolder folder)
    {
        foreach (var file in Suffixes.Select(s => folder.Database + s).Where(File.Exists))
            try
            {
                using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Busy(e);
            }
    }

    private static RefusedException Busy(Exception e) => new("база занята другой программой; закройте её и повторите restore", e);

    private static void Rename(string from, string to, Action<string> point)
    {
        point($"before {Path.GetFileName(from)}");
        try
        {
            File.Move(from, to);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) // taken after RefuseIfBusy, by `status` too
        {
            throw Busy(e);
        }

        point($"after {Path.GetFileName(from)}");
    }

    private static T Read<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RefusedException("копию не прочитать или рядом с базой нет места", e);
        }
    }
}
