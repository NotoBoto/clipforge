using System.Text.Json;
using System.Text.RegularExpressions;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline;

/// <summary>
/// DEL-6: a channel goes with its recordings, clips and files. One transaction takes it out of the base and leaves the numbers of its
/// recordings and clips in the table deletions; <see cref="Finish"/> deletes their files, now or after any break.
/// </summary>
internal static partial class ChannelDeletion
{
    internal const string Changed = "Канал не удалён: пока вопрос был открыт, записей или клипов стало другое число. Посмотрите на вопрос ещё раз.";

    internal const string Unclear = "Неясно, вышел ли его клип в TikTok. Откройте «Клипы», найдите его среди принятых, посмотрите в TikTok и нажмите «Вышел» или «Не вышел».";

    private const string Sending = "Его клип сейчас отправляется в TikTok. Подождите, пока он выйдет, и попробуйте ещё раз.",
        BehindLink = "В папке данных на пути к его файлам стоит ссылка на другое место, а через ссылки программа не удаляет. Уберите её и попробуйте ещё раз.";

    /// <param name="channel">Our id.</param>
    /// <returns>Null: there is no such channel.</returns>
    public static ChannelDeletionQuestion? Ask(Database database, string channel)
    {
        using var snapshot = database.Connection.BeginTransaction(deferred: true); // one moment of the base
        if (database.Connection.Scalar<string>("SELECT name FROM channels WHERE id = $id", ("$id", channel)) is not { } name)
            return null;
        var (recordings, clips, accepted) = Of(database.Connection, channel);
        // The folders first: one that is a link may be broken, and then it cannot be listed.
        var behindLink = recordings.SelectMany(r => Homes(database.Folder, r)).Any(IsBehindLink);
        var files = behindLink ? [] : recordings.Select(r => (Recording: r, Clip: (Guid?)null)).Concat(clips.Select(c => (c.Recording, Clip: (Guid?)c.Clip)))
            .SelectMany(o => Files(database.Folder, o.Recording, o.Clip)).Where(Path.Exists).ToList();
        behindLink |= files.Exists(IsBehindLink);
        var unknown = behindLink ? default : Unknown(database, channel);
        return new(channel, name, recordings.Count, clips.Count(c => !c.Deleted), accepted, behindLink ? 0 : files.Sum(Size),
            Queue.Read(database).Exists(r => recordings.Contains(r.Id) && (r.CanCancel || r.State == RecordingState.InQueue)),
            RefusalOf(database.Connection, channel) ?? (behindLink ? BehindLink : null))
        {
            Unknown = unknown.Files,
            UnknownClips = unknown.Forgotten,
        };

        bool IsBehindLink(string path) => Deletion.LinkTo(database.Folder, path) is not null;
    }

    /// <summary>
    /// What stays on the disk: in the folders of the recordings every file but the program's own; in clips\ the clips of these recordings that
    /// the base has forgotten after a return to a copy, known by the names of their sheets and subtitles.
    /// </summary>
    internal static (int Files, int Forgotten) Unknown(Database database, string channel)
    {
        var folder = database.Folder;
        var (recordings, clips, _) = Of(database.Connection, channel);
        var known = recordings.SelectMany(r => Files(folder, r, null)).Concat(clips.SelectMany(c => Files(folder, c.Recording, c.Clip))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inside = recordings.Select(folder.Recording).Where(Directory.Exists)
            .SelectMany(home => Directory.EnumerateFiles(home, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            .Where(f => !known.Contains(f)).ToList();
        var forgotten = inside.Where(f => Path.GetFileName(Path.GetDirectoryName(f)) is "sheets" or "second" or "subs")
            .Select(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f), "D", out var clip) ? folder.Clip(clip) : "").Distinct()
            .Count(f => File.Exists(f) && !known.Contains(f));
        return (inside.Count + forgotten, forgotten);
    }

    internal static List<string> Recordings(SqliteConnection connection, string channel) =>
        connection.Query("SELECT id FROM recordings WHERE channel_id = $id ORDER BY rowid", r => r.GetString(0), ("$id", channel));

    /// <summary>The channel is gone when this returns null, its files may not be.</summary>
    /// <param name="stopped">The recordings nothing works for now: another one could have got here meanwhile.</param>
    /// <returns>Why nothing has changed, in words.</returns>
    public static string? Delete(Database database, ChannelDeletionQuestion confirmed, IReadOnlyCollection<string> stopped) => database.Write(transaction =>
    {
        var (connection, id) = (database.Connection, confirmed.Channel);
        var (recordings, clips, accepted) = Of(connection, id);
        if (!recordings.ToHashSet().SetEquals(stopped) || (recordings.Count, clips.Count(c => !c.Deleted), accepted) != (confirmed.Recordings, confirmed.Clips, confirmed.Accepted))
            return Changed;
        // Here and not only before: a sending is written to the base before its call (ONCE-3), so none can begin in between.
        if (RefusalOf(connection, id) is { } refusal)
            return $"Канал не удалён. {refusal}";

        foreach (var (_, clip, _) in clips)
            Releases.Drop(transaction, database.Clock, clip, "канал удалён пользователем", Actor.User);
        var seenChat = Notices.SeenChat(connection);
        connection.Execute(
            """
            INSERT OR IGNORE INTO deletions (recording_id, clip_id) SELECT recording_id, id FROM clips WHERE recording_id IN (SELECT id FROM recordings WHERE channel_id = $id);
            INSERT OR IGNORE INTO deletions (recording_id) SELECT id FROM recordings WHERE channel_id = $id;
            DELETE FROM checks WHERE clip_id IN (SELECT c.id FROM clips c JOIN recordings r ON r.id = c.recording_id WHERE r.channel_id = $id);
            DELETE FROM steps WHERE recording_id IN (SELECT id FROM recordings WHERE channel_id = $id);
            DELETE FROM transcripts WHERE recording_id IN (SELECT id FROM recordings WHERE channel_id = $id);
            DELETE FROM clips WHERE recording_id IN (SELECT id FROM recordings WHERE channel_id = $id);
            DELETE FROM candidates WHERE recording_id IN (SELECT id FROM recordings WHERE channel_id = $id);
            DELETE FROM recordings WHERE channel_id = $id;
            DELETE FROM streams WHERE channel_id = $id;
            DELETE FROM channels WHERE id = $id;
            """, ("$id", id));
        if (seenChat is not null && recordings.Contains(seenChat))
            Notices.SeeChat(transaction); // NOTE-9: the same series without these recordings is not told about again
        foreach (var recording in recordings)
            Write(JournalEvent.RecordingDeleted, "запись удалена вместе с каналом", recording, new { clips = clips.Where(c => c.Recording == recording).Select(c => c.Clip) });
        Write(JournalEvent.ChannelDeleted, "канал удалён пользователем", null, new { recordings = recordings.Count, clips = clips.Count });
        return null;

        void Write(JournalEvent what, string reason, string? recording, object details) =>
            Journal.Write(transaction, database.Clock, new JournalEntry(Actor.User, what, reason)
            {
                ChannelId = id,
                RecordingId = recording,
                Details = JsonSerializer.Serialize(details, Journal.Json),
            });
    });

    /// <summary>Deletes the files of the recordings that are gone. What is held by another program or lies behind a link waits for the next time.</summary>
    /// <param name="point">Called before the first file of a recording or a clip and after the last one; the tests break the work there.</param>
    /// <param name="log">Null: what is in the way has been said already.</param>
    /// <returns>How many recordings and clips still have files.</returns>
    public static int Finish(Database database, Action<string> point, TechLog? log) => database.Connection
        .Query("SELECT recording_id, clip_id FROM deletions ORDER BY clip_id IS NULL, rowid", r => (Recording: r.GetString(0), Clip: r.IsDBNull(1) ? null : (Guid?)r.GetGuid(1)))
        .Count(row => !database.Write(_ => // in one transaction: while the row is there, nothing new is made under this number (Queue.Read)
        {
            const string it = "FROM deletions WHERE recording_id = $recording AND clip_id IS $clip";
            (string, object?)[] key = [("$recording", row.Recording), ("$clip", row.Clip?.ToString())];
            if (database.Connection.Scalar<long>($"SELECT count(*) {it}", key) == 0)
                return true; // a button and the loop may both be here
            point("before file");
            try
            {
                DeleteFiles(database.Folder, row.Recording, row.Clip);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RefusedException)
            {
                log?.Write($"the files of the deleted recording {row.Recording}", e);
                return false;
            }

            point("after file");
            database.Connection.Execute($"DELETE {it}", key);
            return true;
        }));

    /// <summary>For `status`: the files are not strangers.</summary>
    internal static List<(string Recording, IEnumerable<string> Files)> Left(Database database) => database.Connection.Query(
        "SELECT recording_id, clip_id FROM deletions", r => (r.GetString(0), Files(database.Folder, r.GetString(0), r.IsDBNull(1) ? null : r.GetGuid(1))));

    /// <param name="clips">Deleted: its file is, by the user.</param>
    private static (List<string> Recordings, List<(string Recording, Guid Clip, bool Deleted)> Clips, int Accepted) Of(SqliteConnection connection, string channel) =>
        (Recordings(connection, channel),
            connection.Query("SELECT recording_id, c.id, file_deleted_at IS NOT NULL FROM clips c JOIN recordings r ON r.id = recording_id WHERE channel_id = $id ORDER BY c.rowid",
                r => (r.GetString(0), r.GetGuid(1), r.GetBoolean(2)), ("$id", channel)),
            (int)connection.Scalar<long>(
                """
                SELECT count(*) FROM clips c JOIN recordings r ON r.id = recording_id WHERE channel_id = $id AND c.state = 'Accepted' AND file_deleted_at IS NULL
                    AND NOT EXISTS (SELECT 1 FROM releases WHERE clip_id = c.id AND releases.state = 'Out')
                """, ("$id", channel)));

    /// <summary>ONCE-8: about a clip the base does not know there is nothing to decide on any screen, so it does not hold the channel.</summary>
    private static string? RefusalOf(SqliteConnection connection, string channel)
    {
        var states = connection.Query(
            """
            SELECT DISTINCT releases.state FROM releases JOIN clips c ON c.id = clip_id JOIN recordings r ON r.id = c.recording_id
            WHERE r.channel_id = $id AND releases.state IN ('Sending', 'Sent', 'Unknown')
            """, r => Enum.Parse<ReleaseState>(r.GetString(0)), ("$id", channel));
        return states.Count == 0 ? null : states.Contains(ReleaseState.Unknown) ? Unclear : Sending;
    }

    /// <summary>DON-2: as worker/clipforge_worker/alerts.py names a picture, by the second. Any other file there is not the program's (FILE-4).</summary>
    [GeneratedRegex(@"^[0-9]{6}\.jpg\z")]
    internal static partial Regex Frame();

    /// <summary>The folders of a recording, the inner ones first.</summary>
    private static string[] Homes(DataFolder folder, string recording) => [folder.AlertFrames(recording), ReadyFile.Part(folder.AlertFrames(recording)),
        .. new[] { folder.Sheet(recording, default), folder.SecondTranscript(recording, default), folder.Subtitles(recording, default), folder.Video(recording) }.Select(f => Path.GetDirectoryName(f)!)];

    /// <summary>The ready names and their .part, and the frames of the donations that are there.</summary>
    private static IEnumerable<string> Files(DataFolder folder, string recording, Guid? clip)
    {
        string[] ready = clip is { } id ? [folder.Clip(id), folder.Sheet(recording, id), folder.SecondTranscript(recording, id), folder.Subtitles(recording, id)]
            : [folder.Video(recording), folder.Chat(recording), folder.Transcript(recording), folder.Alerts(recording), folder.Answers(recording)];
        return ready.SelectMany(f => new[] { f, ReadyFile.Part(f) }).Concat(clip is null
            ? Homes(folder, recording)[..2].Where(Directory.Exists).SelectMany(Directory.EnumerateFiles).Where(f => Frame().IsMatch(Path.GetFileName(f))) : []);
    }

    private static void DeleteFiles(DataFolder folder, string recording, Guid? clip)
    {
        foreach (var home in Homes(folder, recording)) // before they are listed
            RefuseLink(home);
        foreach (var file in Files(folder, recording, clip).Where(Path.Exists))
        {
            RefuseLink(file);
            if (!Directory.Exists(file)) // FILE-4: a folder in the place of a file is somebody else's
                File.Delete(file);
        }

        foreach (var home in Homes(folder, recording).Where(Directory.Exists))
        {
            RefuseLink(home);
            if (!Directory.EnumerateFileSystemEntries(home).Any())
                Directory.Delete(home); // only an empty one
        }

        void RefuseLink(string path)
        {
            if (Deletion.LinkTo(folder, path) is { } link)
                throw new RefusedException($"{folder.Relative(link)} — ссылка, через неё не удаляется ничего");
        }
    }

    private static long Size(string path)
    {
        try
        {
            return Directory.Exists(path) ? 0 : new FileInfo(path).Length;
        }
        catch (IOException) // renamed or cleaned by the step that goes
        {
            return 0;
        }
    }
}
