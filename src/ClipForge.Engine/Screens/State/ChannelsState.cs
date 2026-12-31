using ClipForge.Engine.Channels;
using ClipForge.Engine.Twitch;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Screens.State;

/// <param name="Lost">WATCH-7: Twitch does not find the channel.</param>
public sealed record ChannelItem(string Name, bool Watched, bool Live, bool Lost);

/// <summary>The channels, watched or not (OVR-1, OVR-4, OVR-5).</summary>
/// <param name="NoConnection">The last check of the channels failed.</param>
public sealed record ChannelsState(IReadOnlyList<ChannelItem> Items, bool NoConnection)
{
    /// <summary>SET-6: the watched channels are being checked.</summary>
    public bool Polls => !NoConnection && Items.Any(c => c.Watched);

    /// <returns>Null: the first check has not ended yet.</returns>
    internal static ChannelsState? Read(SqliteConnection connection, Watching.LastLook? last) => last is null ? null
        : new([.. WatchedChannel.Read(connection).Select(c => new ChannelItem(c.Name, c.Watched, last.Live.Contains(c.Id), c.Gone))], !last.Succeeded);
}
