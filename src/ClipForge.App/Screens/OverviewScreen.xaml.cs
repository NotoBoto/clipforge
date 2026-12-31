using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class OverviewScreen : UserControl, IScreen
{
    private readonly Action<string, bool> openRecording;
    private readonly Action<string> openFolder;
    private readonly Action<long> openStream;
    private readonly Action openSettings;
    private readonly ObservableCollection<Affair> affairs = [];
    private OverviewOpen open = new();
    private ScreenState? last;

    /// <param name="openRecording">Opens the screen of the recording with this number; true: at its clips.</param>
    /// <param name="openStream">The same for a stream without a recording.</param>
    public OverviewScreen(Action<string, bool> openRecording, Action<long> openStream, Action<string> openFolder, Action openSettings)
    {
        (this.openRecording, this.openStream, this.openFolder, this.openSettings) = (openRecording, openStream, openFolder, openSettings);
        InitializeComponent();
        AffairList.ItemsSource = affairs;
    }

    public void Show(ScreenState state)
    {
        last = state;
        var now = Overview.From(state, open);
        if (now.Equals(DataContext)) // nothing new: nothing is redrawn
            return;
        DataContext = now;
        RowList.Change(affairs, now.Affairs, a => a.Key);
        Body.Visibility = Visibility.Visible;
    }

    private void Open(OverviewOpen what)
    {
        open = what;
        Show(last!);
    }

    private void Open(OverviewRow row)
    {
        if (row.Recording is { } recording)
            openRecording(recording, false);
        else
            openStream(row.Stream);
    }

    private void OnRow(object sender, RoutedEventArgs e) => Open((OverviewRow)((FrameworkElement)sender).DataContext);

    private void OnWatch(object sender, RoutedEventArgs e) => openRecording(((OverviewRow)((FrameworkElement)sender).DataContext).Recording!, true);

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

    private void OnAffairButton(object sender, RoutedEventArgs e)
    {
        if (((Affair)((FrameworkElement)sender).DataContext).Folder is { } folder)
            openFolder(folder);
        else
            openSettings();
    }
}
