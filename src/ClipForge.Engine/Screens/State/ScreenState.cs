namespace ClipForge.Engine.Screens.State;

/// <summary>Everything the screens show, as it was at one moment. Null: the program does not know this yet.</summary>
/// <param name="Paused">WIN-2.</param>
/// <param name="Broken">The loop ended with an error of the program and will be started again.</param>
public sealed record ScreenState(RecordingsState Recordings, KeyState? Key = null, ChannelsState? Channels = null, DiskState? Disk = null,
    bool Paused = false, bool Broken = false, ClipLengthState? ClipLength = null);
