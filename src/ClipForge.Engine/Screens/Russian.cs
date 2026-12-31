using System.Globalization;

namespace ClipForge.Engine.Screens;

/// <summary>Numbers and times as the screens write them.</summary>
internal static class Russian
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>1 клип, 2 клипа, 5 клипов.</summary>
    public static string Count(long n, string one, string few, string many) => $"{n} " + (n % 10, n % 100) switch
    {
        (_, >= 11 and <= 14) => many,
        (1, _) => one,
        ( >= 2 and <= 4, _) => few,
        _ => many,
    };

    public static string Clips(int n) => Count(n, "клип", "клипа", "клипов");

    public static string Number(double value) => value.ToString("0.#", Culture);

    /// <summary>UI-6: as Explorer counts, by 1024.</summary>
    public static string Gb(long bytes) => $"{Number(bytes / (double)(1L << 30))} ГБ";

    /// <summary>4 ч 12 мин.</summary>
    public static string Length(double seconds) => (long)Math.Round(seconds / 60) switch
    {
        < 60 and var minutes => $"{minutes} мин",
        var minutes => $"{minutes / 60} ч" + (minutes % 60 > 0 ? $" {minutes % 60} мин" : ""),
    };

    /// <summary>1:16:44, the place in the recording.</summary>
    public static string Place(double seconds) => TimeSpan.FromSeconds(Math.Floor(seconds)).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>25 декабря; the year only when it is another one.</summary>
    public static string Day(DateTimeOffset day, DateTimeOffset now) => day.ToString(day.Year == now.Year ? "d MMMM" : "d MMMM yyyy", Culture);

    public static string Time(DateTimeOffset time) => time.ToString("H:mm", Culture);
}
