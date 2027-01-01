using System.ComponentModel;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Screens;

/// <summary>CHN-5: a line of "heard → written" as it is on the screen; half of it is not in the profile.</summary>
public sealed class WordRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Heard { get; set; } = "";
    public string Written { get; set; } = "";

    public override string ToString() => Heard == "" ? "Новое слово" : Heard;

    /// <summary>Why the line does nothing; empty: it works, or there is nothing in it.</summary>
    public string Hint
    {
        get;
        internal set
        {
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Hint)));
        }
    } = "";
}

/// <summary>CHN-5, UI-8: the fields of a channel. Only the named field of the profile changes.</summary>
public static class ChannelFields
{
    private const int MostClips = 50;

    /// <param name="channel">Our id.</param>
    public static Saved MinLength(Database database, string channel, string text) => Number(database, channel, text,
        p => p.MinLength, Profile.LeastLength, CommonSettings.Read(database.Connection).MaxLength, (p, value) => p with { MinLength = value });

    public static Saved Clips(Database database, string channel, string text) => Number(database, channel, text,
        p => p.Clips, 1, MostClips, (p, value) => p with { Clips = value });

    /// <summary>CH-2: both may be empty.</summary>
    public static Saved SelectionCard(Database database, string channel, string text) => Change(database, channel, p => p with { SelectionCard = Card(text) });

    public static Saved CaptionCard(Database database, string channel, string text) => Change(database, channel, p => p with { CaptionCard = Card(text) });

    /// <param name="area">Null: there is none.</param>
    public static Saved DonationArea(Database database, string channel, Rect? area) => Change(database, channel, p => p with { DonationArea = area });

    public static List<WordRow> Rows(Profile profile) => [.. profile.Words.Select(w => new WordRow { Heard = w.Key, Written = w.Value })];

    public static Saved Words(Database database, string channel, IReadOnlyList<WordRow> rows)
    {
        var words = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var (heard, written) = (row.Heard.Trim(), row.Written.Trim());
            row.Hint = (heard == "") != (written == "") ? "Заработает, когда заполнены обе части"
                : heard != "" && !words.TryAdd(heard, written) ? "Не действует: это слово уже есть выше" : "";
        }

        return Change(database, channel, p => p with { Words = words });
    }

    private static string? Card(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static Saved Number(Database database, string channel, string text, Func<Profile, int> of, int least, int most, Func<Profile, int, Profile> with) => database.Write(transaction =>
    {
        var saved = Saved.Of(text, of(Channel.Read(database.Connection, channel)), least, most);
        Channel.Change(transaction, database.Clock, channel, p => with(p, saved.Value));
        return saved;
    });

    /// <returns>Not a number: only whether there is something to take back.</returns>
    private static Saved Change(Database database, string channel, Func<Profile, Profile> change) =>
        new(0, database.Write(t => Channel.Change(t, database.Clock, channel, change)) ? 0 : null, "Сохранено");
}
