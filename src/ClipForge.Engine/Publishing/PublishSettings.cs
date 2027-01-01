using System.Text.Json;
using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Publishing;

/// <summary>PSET-1…PSET-6 and TEXT-1 of docs/PUBLISH_SPEC.md.</summary>
/// <param name="On">Turning it on is the only consent with the rules of TikTok, for all channels (decision of 01.01.2027).</param>
/// <param name="Account">The id at Zernio; null: not chosen.</param>
/// <param name="ToHour">24: until midnight.</param>
/// <param name="Stopped">ONCE-6: why nothing is sent until the user says so; changed only by the program and <see cref="Publisher.AllowAsync"/>.</param>
public sealed record PublishSettings(bool On, string? Account, int PerDay, int GapMinutes, int FromHour, int ToHour, string Before, string After, string? Stopped)
{
    /// <summary>TikTok: 15 videos in 24 hours, 2200 UTF-16 units of text (docs/stage01/17_zernio_direct.md, 17.1).</summary>
    public const int MostPerDay = 15, LongestText = 2200;

    private const int RoomForCaption = 150, LongestShelf = 90;

    /// <summary>PSET-6: a clip that has waited in the queue for so many days does not go.</summary>
    public int ShelfDays { get; init; } = 7;

    /// <summary>TEXT-1: said when the settings are saved; null: there is enough room for a caption.</summary>
    public string? Warning => LongestText - Text("").Length is var room and < RoomForCaption
        ? $"Для подписи осталось знаков: {Math.Max(0, room)}. Клип, у которого текст длиннее {LongestText} знаков, не уйдёт"
        : null;

    public static PublishSettings Read(SqliteConnection connection) => connection.Query(
        "SELECT publish, publish_account, publish_per_day, publish_gap_min, publish_from, publish_to, text_before, text_after, publish_stopped, publish_shelf_days FROM settings",
        r => new PublishSettings(r.GetBoolean(0), r.Text(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6), r.GetString(7), r.Text(8)) { ShelfDays = r.GetInt32(9) }).Single();

    /// <summary>Rule 8: the former and the new values go to the journal. Another account empties the queue and turns publishing off.</summary>
    public static void Change(Database database, Func<PublishSettings, PublishSettings> change) => database.Write(transaction =>
    {
        var before = Read(database.Connection);
        var after = change(before) with { Stopped = before.Stopped };
        if (after.Account != before.Account)
        {
            after = after with { On = false };
            Releases.Clear(transaction, database.Clock, "сменился аккаунт TikTok");
        }

        if (after.Problem() is { } problem)
            throw new RefusedException(problem);
        if (after == before)
            return;
        database.Connection.Execute(
            """
            UPDATE settings SET publish = $on, publish_account = $account, publish_per_day = $day, publish_gap_min = $gap,
                publish_from = $from, publish_to = $to, text_before = $before, text_after = $after, publish_shelf_days = $shelf
            """,
            ("$on", after.On), ("$account", after.Account), ("$day", after.PerDay), ("$gap", after.GapMinutes),
            ("$from", after.FromHour), ("$to", after.ToHour), ("$before", after.Before), ("$after", after.After), ("$shelf", after.ShelfDays));
        Journal.Write(transaction, database.Clock, new JournalEntry(Actor.User, JournalEvent.PublishingChanged,
            after.On == before.On ? "изменены настройки публикации" : after.On ? "публикация включена, согласие с правилами TikTok дано" : "публикация выключена")
        {
            Details = JsonSerializer.Serialize(new { before, after }, Journal.Json),
        });
    });

    /// <summary>TEXT-2: the whole text of a release. What the user typed stays as it is, but for the ends of the whole.</summary>
    public string Text(string caption) =>
        string.Join('\n', new[] { Before, caption, After }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.ReplaceLineEndings("\n"))).Trim();

    private string? Problem() => this switch
    {
        { PerDay: < 1 or > MostPerDay } => $"Клипов в сутки — от 1 до {MostPerDay}: больше TikTok не принимает",
        { GapMinutes: < 1 or > 1440 } => "Промежуток между клипами — от 1 минуты до суток",
        { ShelfDays: < 1 or > LongestShelf } => $"Срок годности клипа — от 1 до {LongestShelf} дней",
        { FromHour: < 0 or > 23 } or { ToHour: < 1 or > 24 } => "Часы публикации — от 0 до 24",
        _ when FromHour >= ToHour => "Начало часов публикации должно быть раньше конца",
        _ when Text("").Length > LongestText => $"Свой текст длиннее {LongestText} знаков: TikTok такой не примет",
        { On: true, Account: null } => "Сначала подключите аккаунт TikTok",
        _ => null,
    };
}
