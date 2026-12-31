namespace ClipForge.Engine.Screens.State;

/// <summary>The room on the disk (OVR-1, OVR-4, OVR-5), in bytes. Task 3.9 fills it.</summary>
public sealed record DiskState(long Free, long Total, long Recordings, long Limit);
