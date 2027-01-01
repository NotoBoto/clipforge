using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>SET-5: the longest clip, one for all channels.</summary>
/// <param name="Warning">Empty: nothing to warn of.</param>
public sealed record ClipLengthBlock(int Longest, string Warning)
{
    private const int Near = 20;

    public static ClipLengthBlock From(ClipLengthState state)
    {
        var near = state.Channels.Where(c => state.Longest - c.Shortest < Near).Select(c => c.Channel).ToList();
        return new(state.Longest, near.Count == 0 ? "" : $"{NearWords} Каналы: {string.Join(", ", near)}.");
    }

    private static readonly string NearWords = $"Между самым коротким и самым длинным клипом меньше {Near} секунд: клипов может почти не быть.";

    /// <summary>CHN-5: the same for one channel.</summary>
    internal static string Warn(int longest, int shortest) => longest - shortest < Near ? NearWords : "";

    public static Saved Save(Database database, string text) => database.Write(transaction =>
    {
        var state = ClipLengthState.Read(database);
        var least = state.Channels.Select(c => c.Shortest).Append(Profile.LeastLength).Max();
        var holding = state.Channels.Where(c => c.Shortest == least && least > Profile.LeastLength).Select(c => c.Channel).ToList();
        var saved = Saved.Of(text, state.Longest, least, Profile.MostLength,
            holding.Count == 0 ? "" : $"Меньше не даёт самый короткий клип. Каналы: {string.Join(", ", holding)}.");
        CommonSettings.Change(transaction, database.Clock, s => s with { MaxLength = saved.Value });
        return saved;
    });
}
