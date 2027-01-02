using System.Text.Json;
using System.Text.Json.Serialization;
using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Publishing;

/// <summary>ONCE-1. The names are stored in the base and in releases.jsonl: a used one is never renamed.</summary>
public enum ReleaseState
{
    /// <summary>Waits for its time here, the service knows nothing of it.</summary>
    Queued,

    /// <summary>Written before the call. Found after a start, it means "unknown".</summary>
    Sending,

    /// <summary>The service has taken it, TikTok has not shown it yet.</summary>
    Sent,
    Out,

    /// <summary>It is known that it did not go.</summary>
    NotOut,

    /// <summary>It may have gone: never sent again by the program, the user is asked.</summary>
    Unknown,
}

/// <summary>One way of one clip to TikTok. What is not ignored in JSON is the line of releases.jsonl: no text, no names, no address.</summary>
/// <param name="Step">0: only in the base; then grows by one with every change, so the newer of two rows is known.</param>
public sealed record Release(Guid Id, Guid Clip, string Recording, string Channel, double Start, double End, string Account,
    ReleaseState State, int Step, DateTimeOffset? SentAt, DateTimeOffset ChangedAt, string? PostId)
{
    [JsonIgnore]
    public DateTimeOffset AskedAt { get; init; } = ChangedAt;
    [JsonIgnore]
    public string? Sha256 { get; init; }
    [JsonIgnore]
    public string? Text { get; init; }
    [JsonIgnore]
    public string? Url { get; init; }

    /// <summary>A ready phrase for the user.</summary>
    [JsonIgnore]
    public string? Reason { get; init; }
}

/// <summary>The rows of the table releases; every change with its row of the journal (rule 8).</summary>
public static class Releases
{
    /// <summary>QUE-3: time to take back a press by mistake.</summary>
    internal static readonly TimeSpan BeforeFirst = TimeSpan.FromMinutes(1);

    public const string SameMoment = "Этот момент уже ушёл или ждёт очереди в другом клипе",
        TooLong = "Текст длиннее 2200 знаков. Сократите свой текст в настройках",
        TooOld = "Вышел срок годности: клип слишком долго ждал в очереди",
        AlreadyGone = "Клип уже отправлен в TikTok",
        NoAccount = "У этого стримера не выбран аккаунт TikTok",
        IsOff = "Публикация в аккаунт TikTok этого стримера выключена";

    private const string Columns =
        "id, clip_id, recording_id, channel_id, start_s, end_s, account, state, step, sent_at, changed_at, post_id, asked_at, sha256, text, url, reason";

    /// <summary>The last one of a clip; null: there was none.</summary>
    public static Release? Of(SqliteConnection connection, Guid clip) =>
        Read(connection, "clip_id = $clip ORDER BY state = 'NotOut', rowid DESC LIMIT 1", ("$clip", clip.ToString())).SingleOrDefault();

    /// <summary>QUE-1: in the order they were accepted in.</summary>
    /// <param name="account">Null: of all accounts.</param>
    public static List<Release> Queue(SqliteConnection connection, string? account = null) =>
        Read(connection, "state = 'Queued' AND account = ifnull($account, account) ORDER BY asked_at, rowid", ("$account", account));

    /// <summary>QUE-4: when the first one of the queue of the account goes; null: nothing waits or publishing there is off.</summary>
    public static DateTimeOffset? NextAt(Database database, string account) => database.Clock.GetUtcNow() is var now
        ? NextAt(database, account, PublishSettings.WaitOf(database.Connection, account) is { } wait && wait > now ? wait : now) : null;

    internal static DateTimeOffset? NextAt(Database database, string account, DateTimeOffset now)
    {
        var settings = PublishSettings.Read(database.Connection, account);
        if (settings is not { On: true, Stopped: null } || PublishCommon.Read(database.Connection).Stopped is not null || Queue(database.Connection, account).FirstOrDefault() is not { } first)
            return null;
        var gone = Read(database.Connection, $"account IN {PublishSettings.Same} AND step > 0 AND state <> 'NotOut'", ("$account", account)).Select(r => (r.SentAt ?? r.ChangedAt, r.ChangedAt)).ToList();
        return Schedule.Next(settings, gone, first.AskedAt + BeforeFirst is var ready && ready > now ? ready : now, database.Clock.LocalTimeZone);
    }

    /// <summary>ACC-1, TEXT-3: where and with what text the clip goes if it is accepted now, or why it does not; all null: it has gone. «Принять» compares it with what was on the screen.</summary>
    internal static (string? Account, string? Text, string? WhyNot) PlanOf(SqliteConnection connection, Guid clip)
    {
        var target = TargetOf(connection, clip);
        return target is ({ } account, { } text, _) && ProblemOf(connection, RowOf(connection, clip, account, text, default)) is { } why ? (null, null, why) : target;
    }

    /// <summary>The same before TEXT-4 and ONCE-7 are looked at.</summary>
    private static (string? Account, string? Text, string? WhyNot) TargetOf(SqliteConnection connection, Guid clip)
    {
        if (IsGone(Of(connection, clip)))
            return default;
        var (account, caption) = connection.Query(
            "SELECT h.account, c.caption FROM clips c JOIN recordings r ON r.id = c.recording_id JOIN channels h ON h.id = r.channel_id WHERE c.id = $id",
            r => (r.Text(0), r.Text(1)), ("$id", clip.ToString())).Single();
        return account is null ? (null, null, NoAccount)
            : PublishSettings.Read(connection, account) is { On: true } settings ? (account, settings.Text(caption ?? ""), null)
            : (null, null, IsOff);
    }

    /// <summary>QUE-1: in the transaction of «Принять». What cannot go is kept with the reason.</summary>
    internal static void Accepted(SqliteTransaction transaction, TimeProvider clock, Guid clip)
    {
        if (TargetOf(transaction.Connection!, clip) is ({ } account, { } text, _))
            Add(transaction, clock, clip, account, text, Actor.Program);
    }

    /// <summary>QUE-2, «Опубликовать» at an accepted clip: one accepted before publishing was on, taken out of the queue, or known not to have gone.</summary>
    public static void Ask(Database database, StoredClip shown) => database.Write(transaction =>
    {
        var clip = ClipStates.Find(database.Connection, shown.Id);
        var there = Of(database.Connection, shown.Id);
        if (IsGone(there))
            throw new RefusedException(AlreadyGone);
        if (there is { State: ReleaseState.Queued })
            throw new RefusedException("Клип уже в очереди");
        if (clip is not { State: ClipState.Accepted, HasEdit: false, FileDeleted: false } || clip.Sha256 != shown.Sha256 || (clip.TextToPublish, clip.AccountToPublish) != (shown.TextToPublish, shown.AccountToPublish))
            throw new RefusedException("клип или его текст изменились; посмотрите на него ещё раз");
        if (clip.WhyNotPublished is { } why)
            throw new RefusedException(why);
        if (Add(transaction, database.Clock, shown.Id, clip.AccountToPublish!, clip.TextToPublish!, Actor.User) is { } problem)
            throw new RefusedException(problem);
    });

    /// <summary>QUE-5: out of the queue while it is still here; the clip stays accepted.</summary>
    public static void Withdraw(Database database, Guid clip) => database.Write(transaction =>
    {
        if (!Drop(transaction, database.Clock, clip, "убран из очереди пользователем", Actor.User))
            throw new RefusedException("Клипа уже нет в очереди");
    });

    /// <summary>Out of the queue, if it is there.</summary>
    internal static bool Drop(SqliteTransaction transaction, TimeProvider clock, Guid clip, string reason, Actor actor)
    {
        if (Of(transaction.Connection!, clip) is not { State: ReleaseState.Queued } row)
            return false;
        transaction.Connection!.Execute("DELETE FROM releases WHERE id = $id", ("$id", row.Id.ToString()));
        Note(transaction, clock, row, JournalEvent.ReleaseWithdrawn, reason, actor);
        return true;
    }

    /// <summary>ONCE-7 and PSET-6, just before a sending: what may not go any more leaves the queue, the reason stays to be seen.</summary>
    internal static void Weed(SqliteTransaction transaction, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var oldest = now - TimeSpan.FromDays(PublishCommon.Read(transaction.Connection!).ShelfDays);
        foreach (var row in Queue(transaction.Connection!))
            if ((IsSameMoment(transaction.Connection!, row) ? SameMoment : row.AskedAt <= oldest ? TooOld : null) is { } reason)
                Save(transaction, clock, row with { State = ReleaseState.NotOut, ChangedAt = now, Reason = reason });
    }

    internal static void Clear(SqliteTransaction transaction, TimeProvider clock, string reason)
    {
        foreach (var row in Queue(transaction.Connection!))
            Drop(transaction, clock, row.Clip, reason, Actor.Program);
    }

    /// <summary>QUE-5: «Отменить» and «Вернуть» are refused for a clip that went or may have gone.</summary>
    internal static void RefuseIfGone(SqliteConnection connection, Guid clip)
    {
        if (IsGone(Of(connection, clip)))
            throw new RefusedException(AlreadyGone);
    }

    /// <summary>ONCE-6: nothing goes until the user says so; what went after the copy comes back from releases.jsonl.</summary>
    internal static void Restored(SqliteTransaction transaction, TimeProvider clock)
    {
        Clear(transaction, clock, "возврат к копии базы");
        PublishSettings.Stop(transaction.Connection!, null, "База вернулась к копии. Проверьте настройки публикации");
    }

    internal static List<Release> Read(SqliteConnection connection, string where, params (string, object?)[] values) => connection.Query(
        $"SELECT {Columns} FROM releases WHERE {where}",
        r => new Release(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetDouble(4), r.GetDouble(5), r.GetString(6),
            Enum.Parse<ReleaseState>(r.GetString(7)), r.GetInt32(8), r.Time(9), r.Time(10)!.Value, r.Text(11))
        {
            AskedAt = r.Time(12)!.Value,
            Sha256 = r.Text(13),
            Text = r.Text(14),
            Url = r.Text(15),
            Reason = r.Text(16),
        }, values);

    /// <summary>The row as it is now, with its row of the journal.</summary>
    internal static void Save(SqliteTransaction transaction, TimeProvider clock, Release row, Actor actor = Actor.Program)
    {
        Put(transaction, row);
        Note(transaction, clock, row, JournalEvent.ReleaseChanged, row.Reason ?? row.State switch
        {
            ReleaseState.Sending => "отправляется в TikTok",
            ReleaseState.Sent => "сервис принял клип",
            ReleaseState.Out => "опубликован",
            ReleaseState.Unknown => "неясно, вышел ли клип",
            _ => "клип не вышел",
        }, actor);
    }

    /// <summary>Without the journal: only the address came.</summary>
    internal static void Put(SqliteTransaction transaction, Release row) => transaction.Connection!.Execute(
        $"""
        INSERT INTO releases ({Columns})
        VALUES ($id, $clip, $recording, $channel, $start, $end, $account, $state, $step, $sent, $changed, $post, $asked, $sha, $text, $url, $reason)
        ON CONFLICT (id) DO UPDATE SET state = $state, step = $step, sent_at = $sent, changed_at = $changed, post_id = $post, url = $url, reason = $reason
        """,
        ("$id", row.Id.ToString()), ("$clip", row.Clip.ToString()), ("$recording", row.Recording), ("$channel", row.Channel), ("$start", row.Start), ("$end", row.End),
        ("$account", row.Account), ("$state", row.State.ToString()), ("$step", row.Step), ("$sent", Database.Stamp(row.SentAt)), ("$changed", Database.Stamp(row.ChangedAt)),
        ("$post", row.PostId), ("$asked", Database.Stamp(row.AskedAt)), ("$sha", row.Sha256), ("$text", row.Text), ("$url", row.Url), ("$reason", row.Reason));

    private static bool IsGone(Release? row) => row is { State: not (ReleaseState.Queued or ReleaseState.NotOut) };

    private static bool IsSameMoment(SqliteConnection connection, Release row) =>
        Read(connection, "recording_id = $recording AND clip_id <> $clip AND state <> 'NotOut' AND start_s < $end AND end_s > $start",
            ("$recording", row.Recording), ("$clip", row.Clip.ToString()), ("$start", row.Start), ("$end", row.End)).Count > 0;

    /// <summary>TEXT-4, ONCE-7; null: it may go.</summary>
    private static string? ProblemOf(SqliteConnection connection, Release row) => row.Text!.Length > PublishSettings.LongestText ? TooLong : IsSameMoment(connection, row) ? SameMoment : null;

    /// <summary>A new one for this clip, not written yet.</summary>
    private static Release RowOf(SqliteConnection connection, Guid clip, string account, string text, DateTimeOffset now) => connection.Query(
        "SELECT c.recording_id, r.channel_id, c.start_s, c.end_s, c.sha256 FROM clips c JOIN recordings r ON r.id = c.recording_id WHERE c.id = $id",
        r => new Release(Guid.NewGuid(), clip, r.GetString(0), r.GetString(1), r.GetDouble(2), r.GetDouble(3), account, ReleaseState.Queued, 0, null, now, null)
        {
            Sha256 = r.Text(4),
            Text = text,
        }, ("$id", clip.ToString())).Single();

    /// <returns>Null: it is in the queue.</returns>
    private static string? Add(SqliteTransaction transaction, TimeProvider clock, Guid clip, string account, string text, Actor actor)
    {
        var connection = transaction.Connection!;
        var row = RowOf(connection, clip, account, text, clock.GetUtcNow());
        var problem = ProblemOf(connection, row);
        if (problem is not null)
            row = row with { State = ReleaseState.NotOut, Reason = problem };
        connection.Execute("DELETE FROM releases WHERE clip_id = $clip AND step = 0", ("$clip", clip.ToString())); // a former reason; nothing went with it
        Ask(transaction, clock, row, problem ?? "поставлен в очередь на публикацию", actor);
        return problem;
    }

    /// <summary>A new row with its row of the journal.</summary>
    internal static void Ask(SqliteTransaction transaction, TimeProvider clock, Release row, string reason, Actor actor)
    {
        Put(transaction, row);
        Note(transaction, clock, row, JournalEvent.ReleaseAsked, reason, actor);
    }

    private static void Note(SqliteTransaction transaction, TimeProvider clock, Release row, JournalEvent what, string reason, Actor actor)
    {
        // After a return to a copy the base may not know the clip: then it is only in the details.
        var scores = transaction.Connection!.Scalar<string>("SELECT json_object('first', first_score, 'second', score) FROM clips WHERE id = $id", ("$id", row.Clip.ToString()));
        Journal.Write(transaction, clock, new JournalEntry(actor, what, reason)
        {
            RecordingId = scores is null ? null : row.Recording,
            ClipId = scores is null ? null : row.Clip.ToString(),
            Scores = scores,
            Details = JsonSerializer.Serialize(new { release = row, text = row.Text, url = row.Url }, ReleaseFile.Json),
        });
    }
}
