using ClipForge.Engine.Channels;
using ClipForge.Engine.Twitch;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Screens.State;

/// <summary>A channel as it is in the base: known at once, also without a key and before the first answer of Twitch.</summary>
public sealed record ChannelProfile(WatchedChannel Channel, Profile Profile)
{
    internal static List<ChannelProfile> Read(SqliteConnection connection) =>
        WatchedChannel.Read(connection).ConvertAll(c => new ChannelProfile(c, Engine.Channels.Channel.Read(connection, c.Id)));
}

/// <param name="Lost">WATCH-7: Twitch does not find the channel.</param>
public sealed record ChannelItem(string Name, bool Watched, bool Live, bool Lost);

/// <summary>The channels, watched or not (OVR-1, OVR-4, OVR-5).</summary>
/// <param name="Check">Of all the channels; a failure about one of them does not count.</param>
public sealed record ChannelsState(IReadOnlyList<ChannelItem> Items, CheckResult Check = CheckResult.Good)
{
    /// <summary>SET-6: the watched channels are being checked.</summary>
    public bool Polls => Check == CheckResult.Good && Items.Any(c => c.Watched);

    /// <returns>Null: the first check has not ended yet; that there are no channels is known without it (OVR-2).</returns>
    internal static ChannelsState? Read(SqliteConnection connection, Watching.LastLook? last) => WatchedChannel.Read(connection) is var all && last is null
        ? all.Count == 0 ? new([]) : null
        : new([.. all.Select(c => new ChannelItem(c.Name, c.Watched, last.Live.Contains(c.Id), c.Gone))], last.Check);
}
