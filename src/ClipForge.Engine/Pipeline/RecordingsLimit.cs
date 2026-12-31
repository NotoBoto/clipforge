using System.Globalization;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline;

/// <summary>DISK-1: how much the videos may take together. It only holds back a new download: nothing is ever deleted for it (DEL-1).</summary>
internal static class RecordingsLimit
{
    /// <summary>The videos of all recordings of the base, whatever it says about them: marked as deleted but left, or not known to it after a return to a copy.</summary>
    public static long Used(Database database) => database.Connection.Query("SELECT id FROM recordings", r => new FileInfo(database.Folder.Video(r.GetString(0))))
        .Where(f => f.Exists).Sum(f => f.Length);

    /// <param name="more">The size of the new video; 0: not known yet.</param>
    /// <returns>Null: it may be downloaded. Otherwise the reason for the base, with the numbers.</returns>
    public static string? Reached(Database database, long more)
    {
        var (used, limit) = (Used(database), CommonSettings.Read(database.Connection).LimitGb);
        return used + more <= (long)limit << 30 ? null : $"занято {GiB(used)} ГиБ, {(more > 0 ? $"нужно ещё {GiB(more)} ГиБ, " : "")}предел {limit} ГиБ";

        static string GiB(long bytes) => (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture);
    }
}
