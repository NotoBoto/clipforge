namespace ClipForge.Engine.Processes;

/// <summary>RUN-3: how long a program may show no sign of life.</summary>
/// <param name="Silence">The longest silence.</param>
/// <param name="BeforeFirst">The longest silence before the first sign of life; not given — the same as <paramref name="Silence"/>.</param>
/// <param name="ProgressOnly">Only a progress line (RUN-4) is a sign of life; otherwise any output and any growth of the watched files.</param>
public sealed record HangLimit(TimeSpan Silence, TimeSpan? BeforeFirst = null, bool ProgressOnly = false)
{
    public static readonly HangLimit Python = new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), ProgressOnly: true);
    public static readonly HangLimit Ffmpeg = new(TimeSpan.FromMinutes(5));
    public static readonly HangLimit TwitchDownloader = new(TimeSpan.FromMinutes(10));
}

/// <summary>Counts the silence of one program.</summary>
internal sealed class HangClock(HangLimit limit, TimeProvider time)
{
    // The program is looked at every second; a much longer gap means that the PC slept (STEP-9).
    private static readonly TimeSpan Slept = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();
    private long alive = time.GetTimestamp();
    private long looked = time.GetTimestamp();
    private bool started;

    public void Alive()
    {
        lock (gate)
        {
            started = true;
            alive = time.GetTimestamp();
        }
    }

    public bool IsHung()
    {
        lock (gate)
        {
            var now = time.GetTimestamp();
            if (time.GetElapsedTime(looked, now) > Slept)
            {
                alive = now;
            }

            looked = now;
            return time.GetElapsedTime(alive, now) > (started ? limit.Silence : limit.BeforeFirst ?? limit.Silence);
        }
    }
}
