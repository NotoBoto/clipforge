using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens.Settings;

internal partial class DiskBlock : UserControl
{
    private readonly ObservableCollection<DiskRow> rows = [];
    private DiskOpen open = new();
    private ScreenState? last;

    public DiskBlock()
    {
        InitializeComponent();
        List.ItemsSource = rows;
        Field.Save = Engine.Screens.DiskBlock.Save;
    }

    /// <summary>The user has agreed to this question.</summary>
    public Action<DeletionQuestion> DeleteVideo { get; set; } = _ => { };

    public bool IsAsking => open.Asked is not null;

    public void Show(ScreenState state)
    {
        last = state;
        if (Engine.Screens.DiskBlock.From(state, open) is not { } now)
            return;
        Visibility = Visibility.Visible;
        Field.Show(now.Limit);
        if (now.Equals(DataContext)) // nothing new: nothing is redrawn
            return;
        DataContext = now;
        var before = rows.FirstOrDefault(r => r.IsAsked);
        RowList.Change(rows, now.Rows, r => r.Row.Id);
        Nothing.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var asked = rows.FirstOrDefault(r => r.IsAsked);
        if (asked is null)
            open = open with { Asked = null }; // answered, or the video is gone
        if (asked?.Deletion == before?.Deletion) // REC-4: other consequences are another question
            return;
        UpdateLayout();
        if (asked is not null) // UI-9: the focus is on the answer that changes nothing
        {
            Find("Keep", asked).Focus();
            Find("Question", asked).BringIntoView(); // after the focus, which scrolls to the button only
        }
        else // UI-7: what had the focus is gone
            (rows.FirstOrDefault(r => r.Row.Id == before!.Row.Id) is { } row ? Find("Ask", row) : Heading).Focus();
    }

    private FrameworkElement Find(string name, DiskRow row) =>
        (FrameworkElement)List.ItemTemplate.FindName(name, (ContentPresenter)List.ItemContainerGenerator.ContainerFromItem(row));

    private void Open(DiskOpen what)
    {
        open = what;
        Show(last!);
    }

    private void OnAsk(object sender, RoutedEventArgs e) => Open(open with { Asked = Row(sender).Row.Id });

    private void OnKeep(object sender, RoutedEventArgs e) => Open(open with { Asked = null });

    private void OnDelete(object sender, RoutedEventArgs e) => DeleteVideo(Row(sender).Deletion);

    private void OnMore(object sender, RoutedEventArgs e) => Open(open with { All = !open.All });

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsAsking)
            return;
        Open(open with { Asked = null });
        e.Handled = true;
    }

    private static DiskRow Row(object button) => (DiskRow)((FrameworkElement)button).DataContext;
}
