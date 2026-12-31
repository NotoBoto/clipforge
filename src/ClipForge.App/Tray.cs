using System.Drawing;
using System.Windows.Forms;
using ClipForge.Engine;
using ClipForge.Engine.Screens;
using Microsoft.Win32;

namespace ClipForge.App;

/// <summary>The icon in the tray. All of it is in this file: task 3.16 may put another one in its place.</summary>
internal sealed class Tray : IDisposable
{
    private readonly NotifyIcon icon;
    private bool? light;

    /// <param name="press">Pauses or takes the pause off (NOTE-8).</param>
    public Tray(Func<bool> open, Action exit, Func<bool> isPaused, Action<ScreenAction> press)
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false };
        var first = menu.Items.Add("Открыть ClipForge", null, (_, _) => open());
        first.Font = new Font(first.Font, System.Drawing.FontStyle.Bold);
        var pause = menu.Items.Add("", null, (_, _) => press(OfPause()));
        menu.Opening += (_, _) => pause.Text = ScreenActions.Of(OfPause());
        menu.Items.Add("Выйти: обработка остановится", null, (_, _) => exit());
        icon = new NotifyIcon { Text = Product.Name, ContextMenuStrip = menu };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                open();
        };
        Draw();
        icon.Visible = true;
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;

        ScreenAction OfPause() => isPaused() ? ScreenAction.Resume : ScreenAction.Pause;
    }

    internal ContextMenuStrip Menu => icon.ContextMenuStrip!;

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged; // it is static and would keep the icon
        icon.Visible = false;
        icon.ContextMenuStrip?.Dispose();
        icon.Dispose();
    }

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => Draw();

    /// <summary>The upright frame of the design, black or white: whatever is seen on the taskbar.</summary>
    private void Draw()
    {
        var now = Theme.IsTaskbarLight;
        if (now == light)
            return;
        light = now;
        var size = SystemInformation.SmallIconSize.Width;
        var unit = size / 16f;
        using var picture = new Bitmap(size, size);
        using (var canvas = Graphics.FromImage(picture))
        using (var brush = new SolidBrush(now ? Color.Black : Color.White))
        {
            canvas.FillRectangle(brush, 3 * unit, 1 * unit, 10 * unit, 14 * unit);
            canvas.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            canvas.FillRectangle(Brushes.Transparent, 5 * unit, 3 * unit, 6 * unit, 5 * unit);
        }

        icon.Icon = Icon.FromHandle(picture.GetHicon()); // two at most in the life of a theme: not worth DestroyIcon
    }
}
