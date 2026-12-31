using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class OverviewScreen : UserControl, IScreen
{
    private readonly Action<string> open;

    /// <param name="open">Opens the screen of the recording with this number.</param>
    public OverviewScreen(Action<string> open)
    {
        this.open = open;
        InitializeComponent();
    }

    private void OnRow(object sender, RoutedEventArgs e) => open(((OverviewRow)((FrameworkElement)sender).DataContext).Id);

    public void Show(ScreenState state)
    {
        var now = Overview.From(state);
        if (!now.Equals(DataContext)) // nothing new: nothing is redrawn
            DataContext = now;
    }
}
