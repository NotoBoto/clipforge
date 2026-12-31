namespace ClipForge.Engine.Screens.State;

/// <summary>The room on the disk (OVR-1, OVR-4, OVR-5, SET-1), in bytes.</summary>
/// <param name="Limit">DISK-1.</param>
public sealed record DiskState(long Free, long Total, long Recordings, long Limit);
