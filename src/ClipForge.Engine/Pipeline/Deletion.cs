using System.Globalization;
using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline;

/// <summary>
/// `delete video`, `delete clip` (DEL-2…DEL-5). The only code that deletes a ready video or clip: one named file, by the user's
/// command, past the recycle bin. Its path is made from the number, never taken from the base or from the command.
/// </summary>
internal static class Deletion
{
    /// <param name="point">Called before the mark, between the mark and the file, and after the file; tests break the work there.</param>
    /// <returns>True: the file is gone. False: the user has only been shown what would be deleted.</returns>
    public static bool DeleteVideo(Database database, string id, bool confirmed, Action<string> point, TextWriter output)
    {
        var recording = Queue.Find(database, id);
        var file = database.Folder.Video(id);
        var step = recording.Steps.Single(s => s.Name == StepName.Video);
        if (!recording.VideoDeleted && !File.Exists(file) && step.State != StepState.Done)
            throw new RefusedException($"видео этой записи не скачано, удалять нечего; снять запись с очереди — cancel {id}");
        return Delete(database, new Target($"видео записи {id}", $"delete video {id}", file, step.OwnsFiles, recording.VideoDeleted, Unfinished(recording),
            "видео удалено", "клипы этой записи нельзя будет перемонтировать, видео заново не скачивается; готовые клипы, чат, расшифровка и ответы модели остаются",
            "UPDATE recordings SET video_deleted_at = $at WHERE id = $id", ("$id", id),
            new JournalEntry(Actor.User, JournalEvent.VideoDeleted, "видео удалено по команде пользователя") { RecordingId = id }),
            confirmed, point, output);
    }

    /// <inheritdoc cref="DeleteVideo"/>
    public static bool DeleteClip(Database database, string text, bool confirmed, Action<string> point, TextWriter output)
    {
        if (!Guid.TryParseExact(text, "D", out var clip))
            throw new RefusedException("нужен номер клипа целиком, как его показывает status");
        var id = clip.ToString();
        var (recording, deleted) = database.Connection.Query("SELECT recording_id, file_deleted_at IS NOT NULL FROM clips WHERE id = $id",
            r => (r.GetString(0), r.GetInt64(1) != 0), ("$id", id)).SingleOrDefault();
        if (recording is null)
            throw new RefusedException("такого клипа нет");
        var row = Queue.Find(database, recording);
        var file = database.Folder.Clip(clip);
        var video = !row.VideoDeleted && File.Exists(database.Folder.Video(recording)) ? "видео записи, "
            : "видео записи уже удалено или пропало" + (File.Exists(file) ? ", этот MP4 — последняя копия клипа; " : "; ");
        return Delete(database, new Target($"клип {id} записи {recording}", $"delete clip {id}", file,
            row.Steps.Single(s => s.Name == StepName.Render && s.Clip == clip).OwnsFiles, deleted, Unfinished(row).Where(s => s.Clip == clip),
            "клип удалён", $"клип заново не монтируется; {video}остальные клипы и лист монтажа остаются",
            "UPDATE clips SET file_deleted_at = $at WHERE id = $id", ("$id", id),
            new JournalEntry(Actor.User, JournalEvent.ClipDeleted, "клип удалён по команде пользователя") { RecordingId = recording, ClipId = id }),
            confirmed, point, output);
    }

    private sealed record Target(string Name, string Command, string File, bool Known, bool Marked, IEnumerable<StepRow> Unfinished,
        string CancelReason, string Consequence, string Mark, (string, object?) Id, JournalEntry Entry);

    private static bool Delete(Database database, Target target, bool confirmed, Action<string> point, TextWriter output)
    {
        RefuseLinks(database.Folder, target.File);
        var file = new FileInfo(target.File);
        var exists = file.Exists;
        if (target.Marked && !exists)
        {
            output.WriteLine($"{target.Name}: уже удалено, файла нет");
            return true;
        }

        // DEL-3, FILE-4: also for a marked clip. A leftover (DEL-4) is known, until `restore` makes the base forget it.
        if (exists && !target.Known)
            throw new RefusedException($"{target.File}: база не знает этого файла, а такие программа не удаляет; ничего не изменилось; "
                + "если файл не нужен, удалите его сами и повторите команду");

        var unfinished = target.Unfinished.ToList();
        output.WriteLine($"{target.Name}: {(exists ? $"{database.Folder.Relative(target.File)}, {Size(file.Length)}" : "файла уже нет, останется отметка «удалено»")}");
        output.WriteLine($"  {target.Consequence}");
        if (!target.Marked)
            foreach (var steps in unfinished.GroupBy(s => s.State == StepState.Cancelled).OrderBy(g => g.Key))
                output.WriteLine((steps.Key ? "  отменено раньше, вернуть через retry будет нельзя: " : "  не будет доделано: ")
                    + string.Join(", ", steps.Select(s => Words.Of(s.Name) + (s.Clip is { } clip ? $" клипа {clip}" : ""))));
        if (exists)
            output.WriteLine("  файл удаляется мимо корзины, вернуть его нельзя");
        if (!confirmed)
        {
            output.WriteLine($"ничего не удалено; чтобы удалить: {target.Command} --yes");
            return false;
        }

        // DEL-4: the mark first. Broken off after it, the file is a leftover: `status` shows it, the same command deletes it.
        point("before mark");
        if (!target.Marked)
            database.Write(transaction => Mark(transaction, database, target, unfinished));
        point("before file");
        try
        {
            file.Delete();
        }
        catch (DirectoryNotFoundException)
        {
            // No clip has ever been ready: there is not even a folder.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RefusedException("отмечено удалённым, но файл остался на диске: он занят другой программой или закрыт для удаления; "
                + $"исправьте и повторите {target.Command} --yes", e);
        }

        point("after file");
        output.WriteLine(exists ? "удалено" : "отмечено удалённым");
        return true;
    }

    private static void Mark(SqliteTransaction transaction, Database database, Target target, List<StepRow> unfinished)
    {
        database.Connection.Execute(target.Mark, ("$at", database.Now()), target.Id);
        foreach (var step in unfinished)
            database.Connection.Execute("UPDATE steps SET state = 'Cancelled', reason = $reason WHERE id = $id",
                ("$reason", target.CancelReason), ("$id", step.Id));
        Journal.Write(transaction, database.Clock, target.Entry);
    }

    /// <summary>DEL-5, but for the checks: they do not need the video (KEEP-7). What the user cancelled before is here too: `retry` will not bring it back any more.</summary>
    private static IEnumerable<StepRow> Unfinished(RecordingRow recording) => recording.NoClipsReason is not null ? []
        : recording.Steps.Where(s => s.State != StepState.Done && !s.ClipDeleted && !s.Name.IsCheck());

    /// <summary>A link or a junction below the data folder may lead anywhere, so nothing is deleted through it.</summary>
    private static void RefuseLinks(DataFolder folder, string file)
    {
        if (Directory.Exists(file))
            throw new RefusedException($"на месте файла {folder.Relative(file)} папка; ничего не удалено");
        if (LinkTo(folder, file) is { } link)
            throw new RefusedException($"{folder.Relative(link)} — ссылка, она может вести за пределы папки данных; ничего не удалено");
    }

    /// <summary>The link on the way to the file, or null.</summary>
    internal static string? LinkTo(DataFolder folder, string file)
    {
        for (var path = file; path.Length > folder.Root.Length; path = Path.GetDirectoryName(path)!)
            if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return path;
        return null;
    }

    private static string Size(long bytes) => bytes >= 1L << 30
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.0} ГиБ")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.0} МиБ");
}
