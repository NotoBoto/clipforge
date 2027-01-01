using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ClipForge.Engine.Screens;
using Microsoft.Win32;

namespace ClipForge.App;

internal enum Palette { Light, Dark, Contrast }

/// <summary>UI-2: the colours and the size of text of Windows; there are no settings of our own.</summary>
internal static class Theme
{
    private const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>The registry; the tests give their own.</summary>
    internal static Func<string, string, object, object?> Read { get; set; } = Registry.GetValue;

    public static bool IsTaskbarLight => Read(Personalize, "SystemUsesLightTheme", 0) is 1;

    private static Palette Current => SystemParameters.HighContrast ? Palette.Contrast
        : Read(Personalize, "AppsUseLightTheme", 1) is 0 ? Palette.Dark
        : Palette.Light;

    /// <summary>"Size of text" in the settings of Windows, 100–225 %; the scale of the display is applied by WPF itself.</summary>
    private static double TextScale =>
        Read(@"HKEY_CURRENT_USER\Software\Microsoft\Accessibility", "TextScaleFactor", 100) is int percent ? Math.Clamp(percent, 100, 225) / 100.0 : 1;

    /// <summary>The window looks as Windows does, from now on and after every change.</summary>
    public static void Follow(Window window, Action<double>? onScale = null)
    {
        Update();
        SystemEvents.UserPreferenceChanged += OnChanged;
        window.SourceInitialized += (_, _) => PaintTitle(window, Current == Palette.Dark);
        window.Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnChanged;

        void OnChanged(object sender, UserPreferenceChangedEventArgs e) => window.Dispatcher.BeginInvoke(Update);

        void Update()
        {
            Apply(window, Current, TextScale);
            PaintTitle(window, Current == Palette.Dark);
            onScale?.Invoke(TextScale);
        }
    }

    public static void Apply(FrameworkElement element, Palette palette, double textScale)
    {
        var resources = new ResourceDictionary();
        resources.MergedDictionaries.Add(palette == Palette.Contrast ? OfWindows() : Load(palette.ToString()));
        resources.MergedDictionaries.Add(Load("Styles"));
        foreach (var size in (int[])[12, 14, 16, 26])
            resources[$"F{size}"] = size * textScale;
        resources["MenuWidth"] = 168 * textScale;
        resources["SideWidth"] = 240 * textScale;
        resources["ThumbWidth"] = 134 * textScale;
        resources["NameWidth"] = 392 * textScale;
        resources["CardWidth"] = 270 * textScale;
        resources["NumberWidth"] = 84 * textScale;
        resources["IconSize"] = 1.15 * Frame.Text * textScale;
        element.Resources = resources;
    }

    private static ResourceDictionary Load(string name) =>
        new() { Source = new Uri($"pack://application:,,,/ClipForge.App;component/Themes/{name}.xaml") };

    /// <summary>High contrast: every colour is one of Windows, and text is always on its own pair: Windows promises contrast only inside a pair.</summary>
    private static ResourceDictionary OfWindows()
    {
        var brushes = new ResourceDictionary();
        foreach (var (brush, names) in new (Brush, string)[]
        {
            (SystemColors.WindowBrush, "Bg Rail Surface Sunken AccentSoft OkSoft WarnSoft BadSoft OnAccent OnBad Tape"),
            (SystemColors.WindowTextBrush, "Line Edge Ink Ink2 Accent Ok Warn Bad TapeDone"),
            (SystemColors.HighlightBrush, "Hover"),
            (SystemColors.HighlightTextBrush, "OnHover"),
        })
            foreach (var name in names.Split(' '))
                brushes[name] = brush;
        return brushes;
    }

    private static void PaintTitle(Window window, bool dark)
    {
        var on = dark ? 1 : 0;
        if (new WindowInteropHelper(window).Handle is var handle and not 0)
            _ = DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE; an old Windows just refuses
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
