using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Controls;

namespace ClipForge.App.Screens.Settings;

internal partial class StartupBlock : UserControl
{
    public StartupBlock() => InitializeComponent();

    public Autostart Autostart { get; set; } = null!; // given by the screen

    /// <summary>What Windows has now: it can be changed there too.</summary>
    public void Show() => Switch.IsChecked = Autostart.IsOn;

    private void OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Autostart.IsOn = Switch.IsChecked == true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or SecurityException)
        {
            ((MainWindow)Window.GetWindow(this)).Say("Не сохранено: Windows не даёт менять автозапуск.");
        }

        Show();
    }
}
