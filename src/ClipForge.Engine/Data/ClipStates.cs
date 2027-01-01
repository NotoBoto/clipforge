using System.Security.Cryptography;
using System.Text.Json;
using ClipForge.Engine.Publishing;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>CLIP-1. The names here and below are stored in the base: a used one is never renamed.</summary>
public enum ClipState { Making, Checking, Waiting, Doubt, Refused, Accepted, Declined, Unchecked }

/// <summary>INB-6: «Неинтересно», «Начало», «Конец обрезан», «Непонятно», «Кадр», «Субтитры», «Опасное», «Музыка».</summary>
public enum ClipMark { Boring, Start, End, Unclear, Framing, Subtitles, Dangerous, Music }

/// <param name="Sha256">Of the MP4; null: not counted yet, or there is no file.</param>
/// <param name="Verdict">Null: the check has no result.</param>
/// <param name="DecidedFrom">The state the user decided in; null: no decision.</param>
/// <param name="HasEdit">CLIP-1: an edit waits to be rebuilt, so the clip is undecided whatever its state is.</param>
/// <param name="HasRendered">There was an MP4.</param>
/// <param name="HasFailed">It could not be laid out or rendered.</param>
/// <param name="Scores">JSON, for the journal.</param>
public sealed record StoredClip(Guid Id, string Recording, ClipState State, string? Sha256, Verdict? Verdict, ClipState? DecidedFrom,
    IReadOnlyList<ClipMark> Marks, bool HasEdit, bool FileDeleted, bool HasRendered, bool HasFailed, string Scores)
{
    /// <summary>TEXT-3: «Принять» sends the clip to TikTok with exactly this text, seen by everyone; null: accepting sends it nowhere.</summary>
    public string? TextToPublish => Plan.Text;

    /// <summary>The account of its channel, the id at Zernio; null: as above.</summary>
    public string? AccountToPublish => Plan.Account;

    /// <summary>QUE-2: why accepting sends it nowhere; null: it does, or the clip has gone already.</summary>
    public string? WhyNotPublished => Plan.WhyNot;

    internal (string? Account, string? Text, string? WhyNot) Plan { get; init; }
}

/// <summary>
/// CLIP-2: every move of a clip from one state to another, each in one transaction with its row in the journal (CLIP-5).
/// A move that is not allowed from the present state is a <see cref="RefusedException"/>, and nothing changes.
/// </summary>
public static class ClipStates
{
    private const string NotChecked = "not_checked"; // the former mark of stage 2 in clips.safety (UPD-1)

    private static readonly StepName[] Checks = [.. Enum.GetValues<StepName>().Where(s => s.IsCheck())];

    public static StoredClip Find(SqliteConnection connection, Guid clip) =>
        Read(connection, "id = $id", ("$id", clip.ToString())).SingleOrDefault() ?? throw new RefusedException("такого клипа нет");

    /// <summary>All of them, for the screens.</summary>
    internal static List<StoredClip> Read(SqliteConnection connection, string where = "1", params (string, object?)[] values) => connection.Query(
        $"""
        SELECT recording_id, state, sha256, nullif(safety, '{NotChecked}'), decided_from, marks, edit IS NOT NULL, file_deleted_at IS NOT NULL,
            EXISTS (SELECT 1 FROM steps s WHERE s.clip_id = clips.id AND s.name = 'Render' AND s.state = 'Done'),
            EXISTS (SELECT 1 FROM steps s WHERE s.clip_id = clips.id AND s.name IN ('Layout', 'Render') AND s.state = 'Failed'),
            json_object('first', first_score, 'second', score), id
        FROM clips WHERE {where}
        """,
        r => new StoredClip(r.GetGuid(11), r.GetString(0), Enum.Parse<ClipState>(r.GetString(1)), r.Text(2),
            r.Text(3) is { } verdict ? JsonSerializer.Deserialize<Verdict>(verdict, ClipChecks.Json) : null,
            r.Text(4) is { } from ? Enum.Parse<ClipState>(from) : null, JsonSerializer.Deserialize<List<ClipMark>>(r.GetString(5), ClipChecks.Json)!,
            r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8), r.GetBoolean(9), r.GetString(10))
        { Plan = Releases.PlanOf(connection, r.GetGuid(11)) },
        values);

    /// <summary>The render is done; called in the transaction of its mark.</summary>
    public static void Rendered(SqliteTransaction transaction, TimeProvider clock, Guid clip, string sha256)
    {
        Move(transaction, clock, Find(transaction.Connection!, clip), ClipState.Checking, JournalEvent.ClipRendered, "клип собран");
        transaction.Connection!.Execute("UPDATE clips SET sha256 = $sha WHERE id = $id", ("$sha", sha256), ("$id", clip.ToString()));
    }

    /// <summary>UPD-1, «Проверить клипы»: every clip of the recording made before the update.</summary>
    public static void AskCheck(Database database, string recording) => database.Write(transaction =>
    {
        foreach (var clip in Ids(database.Connection, "recording_id = $recording AND state = 'Unchecked' AND file_deleted_at IS NULL", ("$recording", recording)))
            Move(transaction, database.Clock, Find(database.Connection, clip), ClipState.Checking, JournalEvent.ClipCheckAsked, "проверка по команде пользователя", Actor.User);
    });

    /// <summary>CHK-3: gives the clip its result when every required part has answered. False: not yet, or it is not in Checking.</summary>
    /// <param name="versions">The present version of every part.</param>
    public static bool Conclude(SqliteTransaction transaction, TimeProvider clock, Guid clip, IReadOnlyDictionary<CheckPart, string> versions)
    {
        var connection = transaction.Connection!;
        var row = Find(connection, clip);
        if (row.State != ClipState.Checking || row.HasEdit || row.FileDeleted)
            return false;
        var swearing = Enum.Parse<Swearing>(connection.Scalar<string>("SELECT swearing FROM settings")!);
        var answers = ClipChecks.Read(connection, clip);
        if (Verdict.Of(answers, row.Sha256, versions, swearing) is not { } verdict)
            return false;

        Move(transaction, clock, row, verdict.State, JournalEvent.ClipChecked, verdict.State switch
        {
            ClipState.Refused => "не прошёл проверку",
            ClipState.Doubt => "сомнение",
            _ => "проверки пройдены",
        }, details: new { verdict, sha256 = row.Sha256, versions, answers }); // what the strictness allows is in the answers only
        connection.Execute("UPDATE clips SET safety = $verdict WHERE id = $id", ("$verdict", JsonSerializer.Serialize(verdict, ClipChecks.Json)), ("$id", clip.ToString()));
        return true;
    }

    /// <summary>CHK-5, at the end of a step of the check and after "undo": the clips that have all their answers get the result, what is still not answered is queued.</summary>
    /// <inheritdoc cref="Conclude"/>
    internal static void ConcludeAll(SqliteTransaction transaction, TimeProvider clock, string recording, IReadOnlyDictionary<CheckPart, string> versions)
    {
        var connection = transaction.Connection!;
        var left = ClipChecks.InChecking(connection, recording).Where(clip => !Conclude(transaction, clock, clip, versions)).ToList();
        Steps.QueueChecks(connection, recording, versions.Where(v => left.Exists(c => ClipChecks.Lacks(connection, c, v.Key, v.Value))).Select(v => v.Key.Step()));
    }

    /// <summary>«Принять». The file is compared first (CLIP-3): another one is checked anew and not accepted.</summary>
    /// <param name="shown">The clip as the user saw it: another file or another result is not decided about.</param>
    public static void Accept(Database database, StoredClip shown, params IReadOnlyList<ClipMark> marks)
    {
        if (!CompareFile(database, shown.Id))
            throw new RefusedException("файл клипа изменился, клип проверится заново");
        Decide(database, shown, ClipState.Accepted, JournalEvent.ClipAccepted, "принят пользователем", marks);
    }

    /// <summary>«Отклонить».</summary>
    /// <inheritdoc cref="Accept"/>
    public static void Decline(Database database, StoredClip shown, params IReadOnlyList<ClipMark> marks) =>
        Decide(database, shown, ClipState.Declined, JournalEvent.ClipDeclined, "отклонён пользователем", marks);

    private static void Decide(Database database, StoredClip shown, ClipState to, JournalEvent what, string reason, IReadOnlyList<ClipMark> marks) =>
        database.Write(transaction =>
        {
            var row = Find(database.Connection, shown.Id);
            // In Checking there is no result to see yet, and its hash may be counted meanwhile.
            if (row.State != shown.State || (row.State != ClipState.Checking && row.Sha256 != shown.Sha256) || Text(row.Verdict) != Text(shown.Verdict))
                throw Changed();
            if (to == ClipState.Accepted && (row.TextToPublish, row.AccountToPublish) != (shown.TextToPublish, shown.AccountToPublish))
                throw new RefusedException("изменилась публикация, её текст или аккаунт; посмотрите на клип ещё раз");
            if (to == ClipState.Accepted && row.Verdict is { HasNoFile: true })
                throw new RefusedException("файла клипа нет или он повреждён, принять нечего");
            Move(transaction, database.Clock, row, to, what, reason, Actor.User, new { shown = shown.State, marks, verdict = row.Verdict });
            database.Connection.Execute("UPDATE clips SET decided_from = $from, term_from = $now, marks = $marks WHERE id = $id",
                ("$from", shown.State.ToString()), ("$now", database.Now()), ("$marks", JsonSerializer.Serialize(marks, ClipChecks.Json)), ("$id", shown.Id.ToString()));
            if (to == ClipState.Accepted)
                Releases.Accepted(transaction, database.Clock, shown.Id);

            static string Text(Verdict? verdict) => JsonSerializer.Serialize(verdict, ClipChecks.Json);
        });

    /// <summary>«Отменить»: the former state with its former result; the marks stay to be seen. Every answer came meanwhile — the result is given at once.</summary>
    /// <inheritdoc cref="Conclude"/>
    public static void Undo(Database database, Guid clip, IReadOnlyDictionary<CheckPart, string> versions) => database.Write(transaction =>
    {
        var row = Find(database.Connection, clip);
        Releases.RefuseIfGone(database.Connection, clip);
        Move(transaction, database.Clock, row, row.DecidedFrom ?? throw Changed(), JournalEvent.ClipDecisionUndone, "решение отменено пользователем", Actor.User, new { was = row.State });
        database.Connection.Execute("UPDATE clips SET decided_from = NULL, term_from = NULL WHERE id = $id", ("$id", clip.ToString()));
        ConcludeAll(transaction, database.Clock, row.Recording, versions);
    });

    /// <summary>«Вернуть»: the check goes anew; a clip that never had its MP4 is to be made, with its former failure, if there is a video to make it from.</summary>
    public static void Return(Database database, Guid clip) => database.Write(transaction =>
    {
        var row = Find(database.Connection, clip);
        Releases.RefuseIfGone(database.Connection, clip);
        if (!row.HasRendered && !HasVideo(database.Connection, database.Folder, row.Recording))
            throw new RefusedException("вернуть нельзя: клип не был собран, а видео записи нет");
        Move(transaction, database.Clock, row, row.HasRendered ? ClipState.Checking : ClipState.Making, JournalEvent.ClipReturned, "возвращён пользователем", Actor.User, new { was = row.State });
        Forget(database.Connection, clip);
    });

    /// <summary>CLIP-3: before a clip is shown, checked or accepted. False: the file is another one or is gone, so neither the check nor the decision holds, and the clip is in Checking with the new hash.</summary>
    /// <remarks>Reads the whole file: not for the thread of the window. A file another program holds is an <see cref="IOException"/>.</remarks>
    public static bool CompareFile(Database database, Guid clip)
    {
        var before = Find(database.Connection, clip);
        if (!IsCompared(before))
            return true;
        var sha256 = Sha256(database.Folder.Clip(clip));
        return sha256 == before.Sha256 || database.Write(transaction =>
        {
            var row = Find(database.Connection, clip);
            if (!IsCompared(row) || row.Sha256 != before.Sha256)
                return false; // rebuilt or compared meanwhile: what was read says nothing about it
            if (row.State != ClipState.Checking) // that one has no result to lose
                Move(transaction, database.Clock, row, ClipState.Checking, JournalEvent.ClipCheckedAnew, sha256 is null ? "файла клипа нет" : "файл клипа изменился", details: new { was = row.State });
            else
                Steps.QueueChecks(database.Connection, row.Recording, Checks);
            Forget(database.Connection, clip);
            database.Connection.Execute("UPDATE clips SET sha256 = $sha WHERE id = $id", ("$sha", sha256), ("$id", clip.ToString()));
            return false;
        });

        // A clip declined before its hash was ever counted has nothing to compare with. One without a hash but with a result had no file.
        static bool IsCompared(StoredClip row) => row is { HasEdit: false, FileDeleted: false, State: not (ClipState.Making or ClipState.Unchecked) }
            and not { State: ClipState.Declined, Sha256: null, Verdict: null };
    }

    /// <summary>DB-8: the user decides again about every clip; pending edits are gone, and so is the consent to deletions (KEEP-5). A declined clip with neither an MP4 nor a video stays declined.</summary>
    internal static void Restored(SqliteTransaction transaction, TimeProvider clock, DataFolder folder)
    {
        var connection = transaction.Connection!;
        connection.Execute("UPDATE settings SET deletion_answer = NULL");
        foreach (var clip in Ids(connection, "state NOT IN ('Making', 'Unchecked') AND file_deleted_at IS NULL"))
        {
            var row = Find(connection, clip);
            if (!row.HasRendered && !HasVideo(connection, folder, row.Recording))
                continue;
            Move(transaction, clock, row, row.HasRendered ? ClipState.Checking : ClipState.Making, JournalEvent.ClipCheckedAnew, "возврат к копии базы", Actor.User, new { was = row.State });
            Forget(connection, clip);
        }
    }

    private static bool HasVideo(SqliteConnection connection, DataFolder folder, string recording) => File.Exists(folder.Video(recording))
        && connection.Scalar<string>("SELECT video_deleted_at FROM recordings WHERE id = $id", ("$id", recording)) is null;

    /// <summary>Null: there is no file.</summary>
    internal static string? Sha256(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The table of CLIP-2; where the clip goes is up to the caller.</summary>
    private static bool IsAllowed(JournalEvent what, StoredClip clip) => what switch
    {
        JournalEvent.ClipRendered => clip.State == ClipState.Making,
        JournalEvent.ClipCheckAsked => clip.State == ClipState.Unchecked,
        JournalEvent.ClipChecked => clip.State == ClipState.Checking,
        JournalEvent.ClipAccepted => clip.State is ClipState.Waiting or ClipState.Doubt or ClipState.Refused,
        JournalEvent.ClipDeclined => clip.State is ClipState.Waiting or ClipState.Doubt or ClipState.Refused or ClipState.Checking or ClipState.Unchecked
            || clip is { State: ClipState.Making, HasFailed: true },
        JournalEvent.ClipDecisionUndone or JournalEvent.ClipReturned => clip.State is ClipState.Accepted or ClipState.Declined,
        JournalEvent.ClipCheckedAnew => clip.State is not (ClipState.Making or ClipState.Unchecked),
        _ => false,
    };

    private static void Move(SqliteTransaction transaction, TimeProvider clock, StoredClip clip, ClipState to, JournalEvent what, string reason,
        Actor actor = Actor.Program, object? details = null)
    {
        if (clip.HasEdit || clip.FileDeleted || !IsAllowed(what, clip))
            throw Changed();
        if (clip.State == ClipState.Accepted)
            Releases.Drop(transaction, clock, clip.Id, "клип больше не принят", actor);
        transaction.Connection!.Execute("UPDATE clips SET state = $to WHERE id = $id", ("$to", to.ToString()), ("$id", clip.Id.ToString()));
        if (to == ClipState.Checking && what != JournalEvent.ClipDecisionUndone) // "undo" needs only what is not answered
            Steps.QueueChecks(transaction.Connection!, clip.Recording, Checks);
        Journal.Write(transaction, clock, new JournalEntry(actor, what, reason)
        {
            RecordingId = clip.Recording,
            ClipId = clip.Id.ToString(),
            Scores = clip.Scores,
            Details = details is null ? null : JsonSerializer.Serialize(details, ClipChecks.Json),
        });
    }

    /// <summary>The former answers and the former decision are in the journal only.</summary>
    private static void Forget(SqliteConnection connection, Guid clip)
    {
        connection.Execute("DELETE FROM checks WHERE clip_id = $id", ("$id", clip.ToString()));
        connection.Execute($"UPDATE clips SET safety = '{NotChecked}', decided_from = NULL, term_from = NULL, marks = '[]' WHERE id = $id", ("$id", clip.ToString()));
    }

    private static List<Guid> Ids(SqliteConnection connection, string where, params (string, object?)[] values) =>
        connection.Query($"SELECT id FROM clips WHERE {where} ORDER BY rowid", r => r.GetGuid(0), values);

    private static RefusedException Changed() => new("клип уже в другом состоянии; посмотрите на него ещё раз");
}
