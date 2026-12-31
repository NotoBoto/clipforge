using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace ClipForge.Engine.Tests.Screens;

[TestClass]
public class ThemeTests
{
    /// <summary>UI-1: text — 4.5 at least, borders of fields and icons — 3.</summary>
    [TestMethod]
    [DataRow("Light")]
    [DataRow("Dark")]
    public void Ui1_ColoursAreSeen(string theme)
    {
        var colours = XDocument.Load(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "..", "src", "ClipForge.App", "Themes", $"{theme}.xaml"))
            .Root!.Elements().ToDictionary(e => e.Attributes().Single(a => a.Name.LocalName == "Key").Value, e => e.Attribute("Color")!.Value);
        var bad = Pairs().Select(p => (p, Is: Contrast(colours[p.On], colours[p.What]))).Where(p => p.Is < p.p.Least).ToList();
        Assert.IsEmpty(bad, string.Join("; ", bad));
        CollectionAssert.AreEquivalent(new[] { "Bg", "Rail", "Surface", "Sunken", "Line", "Hover", "OnHover", "Edge", "Ink", "Ink2", "Accent", "OnAccent", "AccentSoft",
            "Ok", "OkSoft", "Warn", "WarnSoft", "Bad", "BadSoft", "OnBad", "Tape", "TapeDone" }, colours.Keys);
    }

    /// <summary>What is drawn on what.</summary>
    internal static List<(string On, string What, double Least)> Pairs()
    {
        var pairs = new List<(string On, string What, double Least)> { ("Accent", "OnAccent", 4.5), ("Bad", "OnBad", 4.5), ("Hover", "OnHover", 4.5) };
        foreach (var on in new[] { "Bg", "Rail", "Surface", "Sunken", "AccentSoft", "OkSoft", "WarnSoft", "BadSoft" })
            pairs.AddRange([(on, "Ink", 4.5), (on, "Ink2", 4.5)]);
        foreach (var what in new[] { "Accent", "Ok", "Warn", "Bad" })
            pairs.AddRange([("Bg", what, 4.5), ("Surface", what, 4.5), ($"{what}Soft", what, 4.5)]);
        foreach (var on in new[] { "Bg", "Surface", "Sunken" })
            pairs.Add((on, "Edge", 3));
        return pairs;
    }

    private static double Contrast(string one, string other)
    {
        var (a, b) = (Light(one), Light(other));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>WCAG 2: relative luminance.</summary>
    private static double Light(string colour)
    {
        var parts = Convert.FromHexString(colour[1..]).Select(p => p / 255.0).Select(p => p <= 0.04045 ? p / 12.92 : Math.Pow((p + 0.055) / 1.055, 2.4)).ToArray();
        return 0.2126 * parts[0] + 0.7152 * parts[1] + 0.0722 * parts[2];
    }

    private static string Here([CallerFilePath] string path = "") => path;
}
