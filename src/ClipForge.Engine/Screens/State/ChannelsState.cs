namespace ClipForge.Engine.Screens.State;

/// <param name="Lost">WATCH-7: Twitch does not find the channel.</param>
public sealed record ChannelItem(string Name, bool Watched, bool Live, bool Lost);

/// <summary>The watched channels (OVR-1, OVR-4, OVR-5). Task 3.7 fills it.</summary>
/// <param name="NoConnection">Twitch does not answer.</param>
public sealed record ChannelsState(IReadOnlyList<ChannelItem> Items, bool NoConnection);
