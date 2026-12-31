using System.Globalization;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Pipeline;

/// <summary>DISK-1: how much the videos may take together. It only holds back a new download: nothing is ever deleted for it (DEL-1).</summary>
internal static class RecordingsLimit
{
    /// <summary>The videos of all recordings of the base, whatever it says about them: marked as deleted but left, or not known to it after a return to a copy.</summary>
    public static long Used(Database database) => database.Connection.Query("SELECT id FROM recordings", r => new FileInfo(database.Folder.Video(r.GetString(0))))
        .Where(f => f.Exists).Sum(f => f.Length);

    /// <param name="more">The size of the new video; 0: not known yet.</param>
    /// <returns>Null: it may be downloaded. Otherwise the reason for the base, with the numbers.</returns>
    public static string? Reached(Database database, long more) => Reached(Used(database), (long)CommonSettings.Read(database.Connection).LimitGb << 30, more);

    /// <summary>
    /// OVR-3: a step that waits for the limit, as it is with this place on the disk. The base keeps what the loop saw last, and it does not
    /// look while another step goes or the stream of the recording is live again.
    /// The size was asked for, but no download has begun: on a pause it is not an interrupted step.
    /// </summary>
    public static StepRow Now(StepRow step, DiskState disk)
    {
        if (step.State != StepState.WaitsForLimit)
            return step;
        var more = (step.Reason ?? "").Split(' ') is [_, _, _, _, _, var size, ..] words && words.Length == 10
            ? (long)(decimal.Parse(size, CultureInfo.InvariantCulture) * (1L << 30)) : 0;
        return Reached(disk.Recordings, disk.Limit, more) is { } reason ? step with { Reason = reason } : step with { State = StepState.Queued, Reason = null, Begun = false };
    }

    /// <summary>What is needed is rounded up: by the words alone it must not seem that there is room (<see cref="Now"/>).</summary>
    private static string? Reached(long used, long limit, long more)
    {
        return used + more <= limit ? null : $"занято {GiB(used)} ГиБ, {(more > 0 ? $"нужно ещё {GiB(more, up: true)} ГиБ, " : "")}предел {limit >> 30} ГиБ";

        static string GiB(long bytes, bool up = false)
        {
            var size = bytes / (double)(1L << 30);
            return (up ? Math.Ceiling(size * 10) / 10 : size).ToString("0.#", CultureInfo.InvariantCulture);
        }
    }
}
