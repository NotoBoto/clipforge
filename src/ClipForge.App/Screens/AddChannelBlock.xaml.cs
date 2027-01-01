using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace ClipForge.App.Screens;

internal partial class AddChannelBlock : UserControl
{
    public AddChannelBlock() => InitializeComponent();

    /// <summary>The name of the new channel. Not called when the user has left the screen; takes the focus from the field (UI-7).</summary>
    public Action<string> Added { get; set; } = _ => { };

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            OnGo(sender, e);
    }

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        if (Input.IsReadOnly || Window.GetWindow(this) is not MainWindow window)
            return;
        Input.Focus(); // a disabled button would lose it
        Say("");
        Wait(true);
        var (name, words) = await window.AddChannel(Input.Text);
        Wait(false);
        if (name is null)
        {
            Say(words);
            return;
        }

        Input.Clear();
        window.Say(words);
        if (Window.GetWindow(this) is not null) // also when the window is in the tray
            Added(name);
        await window.RefreshAsync();
    }

    private void Wait(bool on)
    {
        Input.IsReadOnly = on;
        Go.IsEnabled = !on;
        Go.Content = on ? "Проверяем на Twitch…" : "Добавить";
    }

    private void Say(string error)
    {
        Error.Text = error;
        AutomationProperties.SetHelpText(Input, error);
        if (error == "")
        {
            Input.ClearValue(BorderBrushProperty);
            return;
        }

        Input.SetResourceReference(BorderBrushProperty, "Bad");
        UIElementAutomationPeer.CreatePeerForElement(Error).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
