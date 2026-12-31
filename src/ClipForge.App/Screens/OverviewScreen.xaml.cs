using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class OverviewScreen : UserControl, IScreen
{
    private readonly Action<string> openRecording, openFolder;
    private readonly Action<long> openStream;
    private readonly Action openSettings;
    private readonly ObservableCollection<Affair> affairs = [];
    private readonly ObservableCollection<OverviewRow> queue = [], past = [];
    private OverviewOpen open = new();
    private ScreenState? last;

    /// <param name="openRecording">Opens the screen of the recording with this number.</param>
    /// <param name="openStream">The same for a stream without a recording.</param>
    public OverviewScreen(Action<string> openRecording, Action<long> openStream, Action<string> openFolder, Action openSettings)
    {
        (this.openRecording, this.openStream, this.openFolder, this.openSettings) = (openRecording, openStream, openFolder, openSettings);
        InitializeComponent();
        (AffairList.ItemsSource, QueueList.ItemsSource, PastList.ItemsSource) = (affairs, queue, past);
    }

    public void Show(ScreenState state)
    {
        last = state;
        var now = Overview.From(state, open);
        if (now.Equals(DataContext)) // nothing new: nothing is redrawn
            return;
        DataContext = now;
        Change(affairs, now.Affairs, a => a.Key);
        Change(queue, now.Queue, r => r.Id);
        Change(past, now.Past, r => r.Id);
        Body.Visibility = Visibility.Visible;
    }

    /// <summary>What is the same stays where it is, and what has changed changes in its place: the focus is not lost and does not go to another recording (UI-7).</summary>
    private static void Change<T>(ObservableCollection<T> shown, List<T> now, Func<T, string> key)
    {
        for (var i = shown.Count - 1; i >= 0; i--)
            if (!now.Exists(n => key(n) == key(shown[i])))
                shown.RemoveAt(i);
        for (var i = 0; i < now.Count; i++)
        {
            var at = shown.ToList().FindIndex(s => key(s) == key(now[i]));
            if (at < 0)
                shown.Insert(i, now[i]);
            else
            {
                if (at != i)
                    shown.Move(at, i);
                if (!Equals(shown[i], now[i]))
                    shown[i] = now[i];
            }
        }
    }

    private void Open(OverviewOpen what)
    {
        open = what;
        Show(last!);
    }

    private void Open(OverviewRow row)
    {
        if (row.Recording is { } recording)
            openRecording(recording);
        else
            openStream(row.Stream);
    }

    private void OnRow(object sender, RoutedEventArgs e) => Open((OverviewRow)((FrameworkElement)sender).DataContext);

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
