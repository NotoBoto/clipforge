using System.Globalization;
using System.Text;

namespace ClipForge.Engine.Selection;

/// <summary>Numbers written and rounded the way the Python source does (SEL-13): questions and ties depend on it.</summary>
internal static class PythonNumbers
{
    /// <summary>f"{x:.nf}": the exact value of the double decides, a tie goes to the even digit.</summary>
    public static string Fixed(double x, int digits) =>
        x.ToString("F" + digits, CultureInfo.InvariantCulture);

    /// <summary>round(x, n). Math.Round is not used: it multiplies first and turns 2.45 into 2.4.</summary>
    public static double Round(double x, int digits) =>
        double.Parse(Fixed(x, digits), CultureInfo.InvariantCulture);

    /// <summary>f"{x:g}".</summary>
    public static string General(double x) => x.ToString("G6", CultureInfo.InvariantCulture);

    /// <summary>str(x) of a float: 100.0, not 100.</summary>
    public static string Text(double x)
    {
        var text = x.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') ? text : text + ".0";
    }

    /// <summary>zlib.crc32.</summary>
    public static uint Crc32(string text)
    {
        var crc = uint.MaxValue;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320;
            }
        }

        return ~crc;
    }
}
