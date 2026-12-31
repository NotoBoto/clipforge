using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using Path = System.Windows.Shapes.Path;

namespace ClipForge.App.Screens.Settings;

internal partial class TwitchBlock : UserControl
{
    private bool checking;

    public TwitchBlock() => InitializeComponent();

    public Func<bool, Task> Check { get; set; } = _ => Task.CompletedTask;

    public void Show(KeyState? key, bool polls)
    {
        var now = Engine.Screens.TwitchBlock.From(key, polls);
        if (now.Equals(DataContext))
            return;
        DataContext = now;
        var (ink, back) = now.Mark switch
        {
            Mark.Done => ("Ok", "Surface"),
            Mark.Error => ("Bad", "BadSoft"),
            Mark.NeedsYou => ("Warn", "WarnSoft"),
            _ => ("Ink", "Sunken"),
        };
        Box.SetResourceReference(Border.BackgroundProperty, back);
        Box.Padding = now.Mark == Mark.Done ? new(0) : new(16, 12, 16, 12); // nothing to frame when all is well
        Sign.SetResourceReference(ForegroundProperty, ink);
        Picture.SetResourceReference(Path.DataProperty, $"Icon{now.Mark}");
        Folder.Visibility = now.Folder is null ? Visibility.Collapsed : Visibility.Visible;
        OpenFolder.IsEnabled = now.Folder is not null;
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            using var explorer = Process.Start(new ProcessStartInfo(((Engine.Screens.TwitchBlock)DataContext).Folder!) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            OnAgain(sender, e); // the folder has just gone: the block will say so
        }
    }

    private async void OnAgain(object sender, RoutedEventArgs e)
    {
        if (checking)
            return;
        checking = true;
        Again.Content = "Проверяем…"; // not disabled: the focus would be lost (UI-7)
        await Task.Run(() => Check(true));
        Again.Content = "Проверить ещё раз";
        checking = false;
    }
}
