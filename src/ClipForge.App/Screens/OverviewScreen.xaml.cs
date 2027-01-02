using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class OverviewScreen : UserControl, IScreen
{
    private readonly Action<string> openRecording;
    private readonly Action<Guid?> openClips;
    private readonly Action<string> openFolder;
    private readonly Action<bool> openSettings;
    private readonly Action<string?> openChannel;
    private readonly ObservableCollection<Affair> affairs = [];
    private readonly Action<ScreenAction, string> press;
    private OverviewOpen open = new();
    private bool paused;
    private ScreenState? last;

    /// <param name="openRecording">Opens the screen of the row with this <see cref="OverviewRow.Id"/>.</param>
    /// <param name="openClips">INB-9; a clip: this one (NOTE-10).</param>
    /// <param name="openSettings">True: at the block of publishing.</param>
    /// <param name="openChannel">By the name; null: all of them.</param>
    /// <param name="press">Does this with the recording or the stream; with none — about all of them.</param>
    public OverviewScreen(Action<string> openRecording, Action<Guid?> openClips, Action<string> openFolder, Action<bool> openSettings, Action<ScreenAction, string> press, Action<string?> openChannel, NewChannelDraft adding)
    {
        (this.openRecording, this.openClips, this.openFolder, this.openSettings, this.press, this.openChannel) = (openRecording, openClips, openFolder, openSettings, press, openChannel);
        InitializeComponent();
        AffairList.ItemsSource = affairs;
        First.Show(adding);
        ShowPause();
    }

    private void OnPause(object sender, RoutedEventArgs e) => press(paused ? ScreenAction.Resume : ScreenAction.Pause, "");

    private void ShowPause()
    {
        Pause.Content = ScreenActions.Of(paused ? ScreenAction.Resume : ScreenAction.Pause);
        Pause.ToolTip = paused ? null : "Освободит компьютер сразу. Прерванный шаг потом продолжится или начнётся заново";
        Pause.SetResourceReference(StyleProperty, paused ? "Main" : typeof(Button));
    }

    public void Show(ScreenState state)
    {
        last = state;
        if (paused != state.Paused)
        {
            paused = state.Paused;
            ShowPause();
        }

        var now = Overview.From(state, open);
        if (now.Equals(DataContext)) // nothing new: nothing is redrawn
            return;
        DataContext = now;
        Waiting.Visibility = now.Waiting == "" ? Visibility.Collapsed : Visibility.Visible;
        First.Visibility = now.NoChannels ? Visibility.Visible : Visibility.Collapsed;
        Rest.Visibility = Pause.Visibility = now.NoChannels ? Visibility.Collapsed : Visibility.Visible;
        var focused = Window.GetWindow(this) is { } window && FocusManager.GetFocusedElement(window) is Button button && AffairList.IsAncestorOf(button) ? button : null;
        RowList.Change(affairs, now.Affairs, a => a.Key);
        Body.Visibility = Visibility.Visible;
        if (focused is null)
            return;
        UpdateLayout();
        if (!focused.IsVisible || !AffairList.IsAncestorOf(focused)) // UI-7: what was pressed is done and gone
            Heading.Focus();
    }

    private void Open(OverviewOpen what)
    {
        open = what;
        Show(last!);
    }

    private void Open(OverviewRow row) => openRecording(row.Id);

    private void OnOpened(string id) => openRecording(id);

    private void OnClips(object sender, RoutedEventArgs e) => openClips(null);

    private void OnNow(object sender, RoutedEventArgs e) => Open(((Overview)DataContext).Now!.Row);

    private void OnMoreAffairs(object sender, RoutedEventArgs e) => Open(open with { Affairs = !open.Affairs });

    private void OnMoreQueue(object sender, RoutedEventArgs e) => Open(open with { Queue = !open.Queue });

    private void OnMorePast(object sender, RoutedEventArgs e) => Open(open with { Past = !open.Past });

    private void OnAffairMore(object sender, RoutedEventArgs e)
    {
        var affair = (Affair)((FrameworkElement)sender).DataContext;
        if (affair.About.Count == 1)
            Open(affair.About[0]);
        else
            Open(open with { Affair = affair.IsOpen ? null : affair.Key });
    }

    private void OnAffairDo(object sender, RoutedEventArgs e)
    {
        var affair = (Affair)((FrameworkElement)sender).DataContext;
        if (affair.About.Count == 0 || (affair.Do & ScreenActions.Room) != 0) // the same place for all of them
            press(affair.Do, "");
        else
            foreach (var row in affair.Do == ScreenAction.MarkCamera ? affair.About.Take(1) : affair.About) // one screen, of the channel it names
                press(affair.Do, row.Id);
    }

    private void OnRoom(object sender, RoutedEventArgs e) => press(ScreenAction.FreeSpace, "");

    private void OnAffairCancel(object sender, RoutedEventArgs e) => press(ScreenAction.DoNotProcess, ((Affair)((FrameworkElement)sender).DataContext).About[0].Id);

    private void OnAffairButton(object sender, RoutedEventArgs e)
    {
        var affair = (Affair)((FrameworkElement)sender).DataContext;
        if (affair.Folder is { } folder)
            openFolder(folder);
        else if (affair.Button == AffairButton.Folder)
            press(ScreenAction.OpenData, "");
        else if (affair.Button == AffairButton.Channel)
            openChannel(affair.Channel);
        else if (affair.Button == AffairButton.Clip)
            openClips(affair.ClipId);
        else
            openSettings(affair.Button == AffairButton.Publishing);
    }
}
