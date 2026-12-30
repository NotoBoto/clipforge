using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Sources;

/// <summary>
/// SRC-1: where recordings come from. A failure is a <see cref="RefusedException"/> with a ready phrase; a clear answer
/// that the recording is not open to everybody is a <see cref="RecordingGoneException"/> (SRC-3).
/// </summary>
public interface IRecordingSource
{
    Task<RecordingInfo> AskAsync(string recording, CancellationToken cancel);

    /// <returns>How many chunks Twitch refused to give with their sound (SRC-7).</returns>
    Task<int> VideoAsync(string recording, Quality quality, string file, CancellationToken cancel);

    Task ChatAsync(string recording, string file, CancellationToken cancel);
}

/// <param name="Best">SRC-3; null: no quality can be ordered by its exact name.</param>
public sealed record RecordingInfo(DateTimeOffset StartedAt, double Seconds, Quality? Best)
{
    private const double GiBPerHour = 2.6; // docs/stage01/05_video.md

    /// <summary>STEP-8: the size before the download.</summary>
    public long Bytes => (long)(Best is { Bandwidth: > 0 and var bits } ? bits / 8.0 * Seconds : GiBPerHour * (1L << 30) * Seconds / 3600);
}
