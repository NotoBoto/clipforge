using System.Drawing;
using System.Windows.Forms;
using ClipForge.Engine;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using Microsoft.Win32;

namespace ClipForge.App;

/// <summary>The icon in the tray (NOTE-6…NOTE-8).</summary>
internal sealed class Tray : IDisposable
{
    private const int Longest = 127; // of a hint: a longer one is an error

    private static readonly Dictionary<(TrayForm, bool), Icon> Drawn = []; // eight at most in the life of the program: not worth DestroyIcon

    private readonly NotifyIcon icon;
    private readonly Action click;
    private TrayForm form;

    /// <param name="overview">Opens the window at the overview: there is an affair.</param>
    /// <param name="press">Pauses or takes the pause off (NOTE-8).</param>
    public Tray(Func<bool> open, Action overview, Action exit, Func<bool> isPaused, Action<ScreenAction> press)
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false };
        var first = menu.Items.Add("Открыть ClipForge", null, (_, _) => open());
        first.Font = new Font(first.Font, System.Drawing.FontStyle.Bold);
        var pause = menu.Items.Add("", null, (_, _) => press(OfPause()));
        menu.Opening += (_, _) => pause.Text = ScreenActions.Of(OfPause());
        menu.Items.Add("Выйти: обработка остановится", null, (_, _) => exit());
        icon = new NotifyIcon { Text = Product.Name, ContextMenuStrip = menu };
        click = () =>
        {
            if (form == TrayForm.NeedsYou)
                overview();
            else
                open();
        };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                click();
        };
        Draw();
        icon.Visible = true;
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;

        ScreenAction OfPause() => isPaused() ? ScreenAction.Resume : ScreenAction.Pause;
    }

    internal ContextMenuStrip Menu => icon.ContextMenuStrip!;

    internal NotifyIcon Icon => icon;

    /// <summary>The left button.</summary>
    internal void Click() => click();

    public void Show(ScreenState state)
    {
        (form, var hint) = TrayIcon.From(state);
        icon.Text = hint.Length > Longest ? hint[..Longest] : hint;
        Draw();
    }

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
        var light = Theme.IsTaskbarLight;
        if (!Drawn.TryGetValue((form, light), out var drawn))
            Drawn[(form, light)] = drawn = Draw(form, light);
        icon.Icon = drawn;
    }

    private static Icon Draw(TrayForm form, bool light)
    {
        var size = SystemInformation.SmallIconSize.Width;
        var unit = size / 16f;
        using var picture = new Bitmap(size, size);
        using (var canvas = Graphics.FromImage(picture))
        using (var brush = new SolidBrush(light ? Color.Black : Color.White))
        {
            canvas.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            switch (form)
            {
                case TrayForm.Paused:
                    Fill(brush, 3, 1, 4, 14);
                    Fill(brush, 9, 1, 4, 14);
                    break;
                case TrayForm.NeedsYou: // with an exclamation mark
                    Fill(brush, 1, 1, 8, 14);
                    Fill(Brushes.Transparent, 3, 3, 4, 10);
                    Fill(brush, 11, 2, 3, 7);
                    Fill(brush, 11, 11, 3, 3);
                    break;
                default:
                    Fill(brush, 3, 1, 10, 14);
                    Fill(Brushes.Transparent, 5, 3, 6, form == TrayForm.Works ? 5 : 10);
                    break;
            }

            void Fill(Brush with, int x, int y, int width, int height) => canvas.FillRectangle(with, x * unit, y * unit, width * unit, height * unit);
        }

        return System.Drawing.Icon.FromHandle(picture.GetHicon());
    }
}
