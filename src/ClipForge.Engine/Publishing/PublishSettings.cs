using System.Text.Json;
using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Publishing;

/// <summary>PSET and TEXT-1 of docs/PUBLISH_SPEC.md: every TikTok account has its own (decision of 01.01.2027).</summary>
/// <param name="Account">The id at Zernio.</param>
/// <param name="ToHour">24: until midnight.</param>
/// <param name="Stopped">ONCE-6: why nothing goes there until the user says so; changed only by the program and <see cref="Publisher.AllowAsync"/>.</param>
public sealed record PublishSettings(string Account, bool On, int PerDay, int GapMinutes, int FromHour, int ToHour, string Before, string After, string? Stopped)
{
    /// <summary>TikTok: 15 videos in 24 hours, 2200 UTF-16 units of text (docs/stage01/17_zernio_direct.md, 17.1).</summary>
    public const int MostPerDay = 15, LongestText = 2200;

    private const int RoomForCaption = 150;

    /// <summary>TEXT-1: said when the settings are saved; null: there is enough room for a caption.</summary>
    public string? Warning => LongestText - Text("").Length is var room and < RoomForCaption
        ? $"Для подписи осталось знаков: {Math.Max(0, room)}. Клип, у которого текст длиннее {LongestText} знаков, не уйдёт"
        : null;

    /// <summary>One that was never chosen or changed has the numbers of a new one.</summary>
    public static PublishSettings Read(SqliteConnection connection, string account) =>
        All(connection).FirstOrDefault(s => s.Account == account) ?? new(account, false, 4, 120, 10, 22, "", "", null);

    public static List<PublishSettings> All(SqliteConnection connection) => connection.Query(
        "SELECT id, publish, per_day, gap_min, from_hour, to_hour, text_before, text_after, stopped FROM accounts ORDER BY rowid",
        r => new PublishSettings(r.GetString(0), r.GetBoolean(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6), r.GetString(7), r.Text(8)));

    /// <summary>Rule 8: the former and the new values go to the journal. The first turning on of any account is the consent with the rules of TikTok for all.</summary>
    public static void Change(Database database, string account, Func<PublishSettings, PublishSettings> change) => database.Write(transaction =>
    {
        var before = Read(database.Connection, account);
        var after = change(before) with { Account = account, Stopped = before.Stopped };
        if (after.Problem() is { } problem)
            throw new RefusedException(problem);
        if (after == before)
            return;
        Add(database.Connection, account);
        database.Connection.Execute(
            """
            UPDATE accounts SET publish = $on, per_day = $day, gap_min = $gap, from_hour = $from, to_hour = $to, text_before = $before, text_after = $after
            WHERE id = $id
            """,
            ("$on", after.On), ("$day", after.PerDay), ("$gap", after.GapMinutes), ("$from", after.FromHour), ("$to", after.ToHour),
            ("$before", after.Before), ("$after", after.After), ("$id", account));
        var isFirst = after.On && database.Connection.Execute("UPDATE settings SET publish_agreed_at = $now WHERE publish_agreed_at IS NULL", ("$now", database.Now())) > 0;
        Note(transaction, database.Clock, after.On == before.On ? "изменены настройки публикации"
            : isFirst ? "публикация включена, согласие с правилами TikTok дано" : after.On ? "публикация включена" : "публикация выключена", null, before, after);
    });

    /// <summary>ACC-1; null: not chosen, the clips of the channel go nowhere.</summary>
    public static string? AccountOf(SqliteConnection connection, string channel) =>
        connection.Scalar<string>("SELECT account FROM channels WHERE id = $id", ("$id", channel));

    /// <summary>ACC-3: the clips of the channel that wait leave the queue and do not move to the new account.</summary>
    /// <param name="account">Null: none.</param>
    public static void Choose(Database database, string channel, string? account) => database.Write(transaction =>
    {
        var before = AccountOf(database.Connection, channel);
        if (account == before)
            return;
        if (account is not null)
            Add(database.Connection, account);
        if (database.Connection.Execute("UPDATE channels SET account = $account WHERE id = $id", ("$account", account), ("$id", channel)) == 0)
            throw new RefusedException("такого стримера нет");
        foreach (var row in Releases.Queue(database.Connection).Where(r => r.Channel == channel))
            Releases.Drop(transaction, database.Clock, row.Clip, "у стримера сменился аккаунт TikTok", Actor.Program);
        Note(transaction, database.Clock, account is null ? "у стримера снят аккаунт TikTok" : "стримеру выбран аккаунт TikTok", channel, before, account);
    });

    /// <summary>ONCE-6.</summary>
    /// <param name="account">Null: all of them, whatever their own state is.</param>
    /// <param name="reason">Null: the user lets it go on.</param>
    internal static void Stop(SqliteConnection connection, string? account, string? reason) =>
        connection.Execute(account is null ? "UPDATE settings SET publish_stopped = $reason" : "UPDATE accounts SET stopped = $reason WHERE id = $id",
            ("$reason", reason), ("$id", account));

    /// <summary>ACC-7: the rows of one TikTok account under any id it had at the service; $account is one of them.</summary>
    internal const string Same =
        """
        (SELECT other.id FROM accounts one JOIN accounts other ON other.id = one.id OR other.user_id = one.user_id
            OR other.user_name <> '' AND other.user_name = one.user_name COLLATE NOCASE WHERE one.id = $account)
        """;

    /// <summary>Rule 3: until when the service asked to wait, this account or all of them; null: it did not.</summary>
    internal static DateTimeOffset? WaitOf(SqliteConnection connection, string account, bool isLook = false) => connection.Query(
        $"""
        SELECT nullif(max(ifnull((SELECT max({(isLook ? "look_after" : "send_after")}) FROM accounts WHERE id IN {Same}), ''),
            ifnull({(isLook ? "publish_look_after" : "publish_send_after")}, '')), '') FROM settings
        """, r => r.Time(0), ("$account", account)).Single();

    /// <summary>Rule 3: in the base, so neither a new start nor a new key forgets it. The looks wait only when a look was answered so (TIME-4).</summary>
    /// <param name="account">Null: all of them.</param>
    internal static void KeepWait(SqliteConnection connection, string? account, DateTimeOffset until, bool isLook)
    {
        var (table, prefix) = account is null ? ("settings", "publish_") : ("accounts", "");
        foreach (var column in isLook ? new[] { "send_after", "look_after" } : ["send_after"])
            connection.Execute($"UPDATE {table} SET {prefix}{column} = max(ifnull({prefix}{column}, ''), $until){(account is null ? "" : " WHERE id = $id")}",
                ("$until", Database.Stamp(until)), ("$id", account));
    }

    /// <summary>
    /// ACC-7, before every sending: who is behind the ids now, so that the limits stay with the TikTok account and not with the id.
    /// All that are connected are looked at, or one TikTok under two ids would have two limits.
    /// </summary>
    /// <param name="since">What went later still counts for the limits.</param>
    /// <returns>The accounts the user has to look at, and why.</returns>
    internal static List<(string Account, string Why)> Recognise(SqliteConnection connection, IReadOnlyCollection<TikTokAccount> connected, DateTimeOffset since)
    {
        var rows = connection.Query(
            """
            SELECT id, user_id, user_name, EXISTS (SELECT 1 FROM releases WHERE account = accounts.id AND step > 0 AND state <> 'NotOut' AND max(ifnull(sent_at, ''), changed_at) > $since)
            FROM accounts
            """, r => (Id: r.GetString(0), User: r.Text(1), Name: r.Text(2), HasGone: r.GetBoolean(3)), ("$since", Database.Stamp(since)));
        List<(string, string)> doubts = [];
        foreach (var now in connected)
        {
            if (rows.Where(r => r.Id == now.Id).ToList() is not [var before])
                continue;
            var why = before.Name is null
                ? rows.Any(r => r.Id != now.Id && r.HasGone && (connected.FirstOrDefault(c => c.Id == r.Id) is { } there
                    ? IsSame(there.User, there.Name, now) is null && (there.Name == "" || now.Name == "") // two logins at one time are two accounts
                    : IsSame(r.User, r.Name ?? "", now) is null))
                    ? "Неясно, не тот ли это аккаунт TikTok, на который клипы уже выходили через другое подключение. Если тот, его сегодняшний лимит начнётся заново" : null
                : IsSame(before.User, before.Name, now) == true || (before.User ?? now.User) is null && before.Name == "" && now.Name == "" ? null
                : "За этим подключением в Zernio теперь, похоже, другой аккаунт TikTok. Проверьте имя аккаунта";
            if (why is not null)
                doubts.Add((now.Id, why));
            // What was known stays only when it is surely the same one.
            connection.Execute(why is null
                ? "UPDATE accounts SET user_id = ifnull($user, user_id), user_name = coalesce(nullif($name, ''), user_name, '') WHERE id = $id"
                : "UPDATE accounts SET user_id = $user, user_name = $name WHERE id = $id", ("$user", now.User), ("$name", now.Name), ("$id", now.Id));
        }

        return doubts;

        // Null: it cannot be told; the login may have been changed.
        static bool? IsSame(string? user, string name, TikTokAccount now) => user is not null && now.User is not null ? user == now.User
            : name != "" && name.Equals(now.Name, StringComparison.OrdinalIgnoreCase) ? true : null;
    }

    internal static void Note(SqliteTransaction transaction, TimeProvider clock, string reason, string? channel, object? before, object? after) =>
        Journal.Write(transaction, clock, new JournalEntry(Actor.User, JournalEvent.PublishingChanged, reason)
        {
            ChannelId = channel,
            Details = JsonSerializer.Serialize(new { before, after }, Journal.Json),
        });

    internal static void Add(SqliteConnection connection, string account) => connection.Execute("INSERT OR IGNORE INTO accounts (id) VALUES ($id)", ("$id", account));

    /// <summary>TEXT-2: the whole text of a release. What the user typed stays as it is, but for the ends of the whole.</summary>
    public string Text(string caption) =>
        string.Join('\n', new[] { Before, caption, After }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.ReplaceLineEndings("\n"))).Trim();

    private string? Problem() => this switch
    {
        { PerDay: < 1 or > MostPerDay } => $"Клипов в сутки — от 1 до {MostPerDay}: больше TikTok не принимает",
        { GapMinutes: < 1 or > 1440 } => "Промежуток между клипами — от 1 минуты до суток",
        { FromHour: < 0 or > 23 } or { ToHour: < 1 or > 24 } => "Часы публикации — от 0 до 24",
        _ when FromHour >= ToHour => "Начало часов публикации должно быть раньше конца",
        _ when Text("").Length > LongestText => $"Свой текст длиннее {LongestText} знаков: TikTok такой не примет",
        _ => null,
    };
}

/// <summary>What is one for all accounts.</summary>
/// <param name="ShelfDays">PSET-6: a clip that has waited in the queue for so many days does not go.</param>
/// <param name="AgreedAt">PSET-1: when the user agreed with the rules of TikTok, for all channels and accounts; null: not yet.</param>
/// <param name="Stopped">ONCE-6: why nothing goes to any account until the user says so.</param>
public sealed record PublishCommon(int ShelfDays, DateTimeOffset? AgreedAt, string? Stopped)
{
    private const int LongestShelf = 90;

    public static PublishCommon Read(SqliteConnection connection) => connection.Query("SELECT publish_shelf_days, publish_agreed_at, publish_stopped FROM settings",
        r => new PublishCommon(r.GetInt32(0), r.Time(1), r.Text(2))).Single();

    public static void ChangeShelf(Database database, int days) => database.Write(transaction =>
    {
        if (days is < 1 or > LongestShelf)
            throw new RefusedException($"Срок годности клипа — от 1 до {LongestShelf} дней");
        var before = Read(database.Connection).ShelfDays;
        if (days == before)
            return;
        database.Connection.Execute("UPDATE settings SET publish_shelf_days = $days", ("$days", days));
        PublishSettings.Note(transaction, database.Clock, "изменён срок годности клипов", null, before, days);
    });
}
