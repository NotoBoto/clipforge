using System.Globalization;

namespace ClipForge.Engine.Montage;

public enum WideScreen
{
    /// <summary>The part of the screen that moves most, cut out (LAY-6).</summary>
    Crop,

    /// <summary>The whole screen across the width.</summary>
    Whole,
}

/// <summary>EDL-2: the look of a clip, in pixels of the 1080x1920 frame. The defaults are in style.json, not here.</summary>
public sealed record Style(
    string FontFile,
    string FontName,
    int FontSize,
    int Outline,
    string TextColor,
    string SpokenColor,
    string OutlineColor,
    int SideMargin,
    int BottomMargin,
    int MaxLines,
    bool FaceTracking,
    WideScreen WideScreen,
    int Fps,
    int Crf)
{
    public static string Folder { get; } = Path.Combine(AppContext.BaseDirectory, "Montage");

    public static string FontFolder { get; } = Path.Combine(Folder, "Fonts");

    /// <summary>Width left for the letters: the outline is drawn outside of them.</summary>
    internal int LineWidth => FfmpegClipRenderer.Width - 2 * SideMargin - 2 * Outline;

    public static Style Load() => Parse(File.ReadAllText(Path.Combine(Folder, "style.json")));

    public static Style Parse(string json) => MontageJson.Read<Style>(json).Checked();

    public Style Checked()
    {
        var ok = FontSize > 0 && Outline >= 0 && SideMargin >= 0 && LineWidth > 0
            && BottomMargin is >= 0 and < FfmpegClipRenderer.Height && MaxLines is 1 or 2 && Fps > 0 && Crf is >= 0 and <= 51
            && FontFile == Path.GetFileName(FontFile) && !FontName.Contains(',');
        if (!ok)
        {
            throw new InvalidDataException("style: a value is out of range");
        }
        _ = (AssColor(TextColor), AssColor(SpokenColor), AssColor(OutlineColor));
        return this;
    }

    /// <summary>#RRGGBB as ASS writes it: blue, green, red.</summary>
    internal static string AssColor(string color)
    {
        if (color.Length != 7 || color[0] != '#' || !int.TryParse(color.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
        {
            throw new InvalidDataException("style: a color is not #RRGGBB");
        }
        return $"{color[5..7]}{color[3..5]}{color[1..3]}".ToUpperInvariant();
    }
}
