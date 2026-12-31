namespace ClipForge.Engine.Screens;

/// <summary>UI-3: the sizes of the window, in units of 1/96 inch.</summary>
public static class Frame
{
    public const double Width = 1120, Height = 740, LeastWidth = 560, LeastHeight = 480;

    /// <summary>The size of the main text at 100 %.</summary>
    public const double Text = 14;

    /// <summary>Narrower than 58 sizes of the main text: the menu goes to the top, the right column — down.</summary>
    public static bool IsNarrow(double width, double textScale) => width < 58 * Text * textScale;
}
