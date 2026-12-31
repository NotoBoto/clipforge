using ClipForge.Engine.Channels;
using ClipForge.Engine.Twitch;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Screens.State;

/// <param name="Lost">WATCH-7: Twitch does not find the channel.</param>
public sealed record ChannelItem(string Name, bool Watched, bool Live, bool Lost);

/// <summary>The channels, watched or not (OVR-1, OVR-4, OVR-5).</summary>
/// <param name="NoConnection">Twitch does not answer.</param>
public sealed record ChannelsState(IReadOnlyList<ChannelItem> Items, bool NoConnection)
{
    /// <summary>SET-6: the watched channels are being checked.</summary>
    public bool Polls { get; init; }

    /// <returns>Null: the first check has not ended yet.</returns>
    internal static ChannelsState? Read(SqliteConnection connection, Watching.LastLook? last, bool noConnection)
    {
        if (last is null)
            return null;
        var channels = WatchedChannel.Read(connection);
        return new([.. channels.Select(c => new ChannelItem(c.Name, c.Watched, last.Live.Contains(c.Id), c.Gone))], noConnection)
        {
            Polls = last.Succeeded && channels.Exists(c => c.Watched),
        };
    }
}
