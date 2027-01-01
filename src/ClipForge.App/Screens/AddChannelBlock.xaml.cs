using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace ClipForge.App.Screens;

/// <summary>CHN-1: one for all the screens with this field; lives until the exit.</summary>
internal sealed class NewChannelDraft
{
    public string Text { get; set; } = "";
    public string Error { get; private set; } = "";
    public bool IsAsked { get; private set; }

    /// <summary>Redraws the field that was opened last: the user may leave the screen and come back during the check.</summary>
    public Action Changed { get; set; } = () => { };

    public void Put(bool isAsked, string error)
    {
        (IsAsked, Error) = (isAsked, error);
        Changed();
    }
}

internal partial class AddChannelBlock : UserControl
{
    private NewChannelDraft draft = new();

    public AddChannelBlock() => InitializeComponent();

    public void Show(NewChannelDraft what)
    {
        draft = what;
        draft.Changed = Show;
        Show();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            OnGo(sender, e);
    }

    private void OnTyped(object sender, TextChangedEventArgs e) => draft.Text = Input.Text;

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        if (draft.IsAsked || Window.GetWindow(this) is not MainWindow window)
            return;
        Input.Focus(); // a disabled button would lose it
        draft.Put(true, "");
        var (name, words) = await window.AddChannel(draft.Text);
        if (name is not null)
            draft.Text = "";
        draft.Put(false, name is null ? words : "");
        var isHere = Window.GetWindow(this) is not null; // the user may have left the screen meanwhile
        if (name is not null || !isHere)
            window.Say(words);
        if (name is not null && isHere)
            await window.OpenNewAsync(name);
    }

    private void Show()
    {
        if (Input.Text != draft.Text)
            Input.Text = draft.Text;
        Input.IsReadOnly = draft.IsAsked;
        Go.IsEnabled = !draft.IsAsked;
        Go.Content = draft.IsAsked ? "Проверяем на Twitch…" : "Добавить";
        Error.Text = draft.Error;
        AutomationProperties.SetHelpText(Input, draft.Error);
        if (draft.Error == "")
        {
            Input.ClearValue(BorderBrushProperty);
            return;
        }

        Input.SetResourceReference(BorderBrushProperty, "Bad");
        UIElementAutomationPeer.CreatePeerForElement(Error).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
