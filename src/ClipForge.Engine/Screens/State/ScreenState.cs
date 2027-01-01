namespace ClipForge.Engine.Screens.State;

/// <summary>Everything the screens show, as it was at one moment. Null: the program does not know this yet.</summary>
/// <param name="Paused">WIN-2.</param>
/// <param name="Broken">The loop ended with an error of the program and will be started again.</param>
/// <param name="Sound">SET-4.</param>
public sealed record ScreenState(RecordingsState Recordings, KeyState? Key = null, ChannelsState? Channels = null, DiskState? Disk = null,
    bool Paused = false, bool Broken = false, ClipLengthState? ClipLength = null, bool? Sound = null)
{
    /// <summary>INB-5.</summary>
    public double ClipSpeed { get; init; } = 1;

    public IReadOnlyList<ChannelProfile> Profiles { get; init; } = [];

    /// <summary>SET-8.</summary>
    public PublishState? Publish { get; init; }

    /// <summary>The connected accounts of TikTok with their names; null: not known.</summary>
    public IReadOnlyList<Publishing.TikTokAccount>? Accounts { get; init; }
}
