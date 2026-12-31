using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class OverviewScreen : UserControl, IScreen
{
    private readonly Action<string> open;
    private readonly Action<ScreenAction> press;
    private bool paused;

    /// <param name="open">Opens the screen of the recording with this number.</param>
    public OverviewScreen(Action<string> open, Action<ScreenAction> press)
    {
        (this.open, this.press) = (open, press);
        InitializeComponent();
        ShowPause();
    }

    private void OnPause(object sender, RoutedEventArgs e) => press(paused ? ScreenAction.Resume : ScreenAction.Pause);

    private void ShowPause()
    {
        Pause.Content = ScreenActions.Of(paused ? ScreenAction.Resume : ScreenAction.Pause);
        Pause.ToolTip = paused ? null : "Освободит компьютер сразу. Прерванный шаг потом продолжится или начнётся заново";
        Pause.SetResourceReference(StyleProperty, paused ? "Main" : typeof(Button));
    }

    private void OnRow(object sender, RoutedEventArgs e) => open(((OverviewRow)((FrameworkElement)sender).DataContext).Id);

    public void Show(ScreenState state)
    {
        if (paused != state.Paused)
        {
            paused = state.Paused;
            ShowPause();
        }

        var now = Overview.From(state);
        if (!now.Equals(DataContext)) // nothing new: nothing is redrawn
            DataContext = now;
    }
}
