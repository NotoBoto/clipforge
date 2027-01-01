using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class RecordingScreen : UserControl, IScreen
{
    private readonly Func<ScreenState, RecordingPage?> look;
    private readonly Action<string> explorer;
    private readonly ObservableCollection<Said> boxes = [];
    private readonly ObservableCollection<ClipRow> clips = [];
    private readonly ObservableCollection<StepLine> steps = [];
    private readonly List<TextBlock> numbers = [];
    private Tape? tape;
    private DeletionQuestion? asked;

    /// <param name="explorer">Starts explorer.exe with these arguments.</param>
    public RecordingScreen(string recording, Action<string> explorer) : this(state => RecordingPage.Of(state, recording), explorer)
    {
    }

    internal RecordingScreen(Func<ScreenState, RecordingPage?> look, Action<string> explorer)
    {
        (this.look, this.explorer) = (look, explorer);
        InitializeComponent();
        (Boxes.ItemsSource, Clips.ItemsSource, Steps.ItemsSource) = (boxes, clips, steps);
    }

    /// <summary>Does what a button says with this recording.</summary>
    public Action<ScreenAction> Press { get; init; } = _ => { };

    /// <summary>The user has agreed to this question.</summary>
    public Action<DeletionQuestion> DeleteVideo { get; init; } = _ => { };

    /// <summary>By the name.</summary>
    public Action<string> OpenChannel { get; init; } = _ => { };

    public bool IsAsking => asked is not null;

    private void OnChannel(object sender, RoutedEventArgs e) => OpenChannel(((RecordingHead)DataContext).Channel);

    public void Show(ScreenState state)
    {
        if (look(state) is not { } now)
            return;
        var focused = Window.GetWindow(this) is { } window && FocusManager.GetFocusedElement(window) is FrameworkElement one && IsAncestorOf(one) ? one : null;
        var action = (focused?.DataContext as ActionButton)?.Action;
        if (!now.Head.Equals(DataContext))
            DataContext = now.Head;
        Change(boxes, now.Boxes);
        Change(clips, now.Clips);
        Change(steps, now.Steps);
        ClipsPlace.Visibility = clips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        StepsPlace.Visibility = steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Draw(now.Tape);
        if (Cancel.Tag is not bool offers || offers != now.OffersCancel)
        {
            Cancel.Tag = now.OffersCancel;
            Cancel.Content = now.OffersCancel ? new ActionButton(ScreenAction.DoNotProcess, ScreenActions.Of(ScreenAction.DoNotProcess), false) : null;
            Cancel.Visibility = now.OffersCancel ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!Equals(VideoPlace.DataContext, now.Deletion))
        {
            VideoPlace.DataContext = now.Deletion;
            VideoPlace.Visibility = now.Deletion is null ? Visibility.Collapsed : Visibility.Visible;
            if (asked is not null) // REC-4: other consequences are another question
                ShowQuestion(now.Deletion);
        }

        if (focused is null)
            return;
        UpdateLayout();
        if (!focused.IsVisible || !IsAncestorOf(focused)) // UI-7: the button is drawn anew or gone
            ((FrameworkElement?)Buttons(this).FirstOrDefault(b => b.IsVisible && b.DataContext is ActionButton a && a.Action == action) ?? Heading).Focus();
    }

    /// <summary>UI-9: the question and the focus on the answer that changes nothing; null: back to the button.</summary>
    private void ShowQuestion(DeletionQuestion? question)
    {
        asked = question;
        Question.Visibility = question is null ? Visibility.Collapsed : Visibility.Visible;
        Offer.Visibility = question is null ? Visibility.Visible : Visibility.Collapsed;
        if (question is null)
        {
            Ask.Focus();
            return;
        }

        UpdateLayout();
        Keep.Focus();
        Question.BringIntoView(); // after the focus, which scrolls to the button only
    }

    private void OnAsk(object sender, RoutedEventArgs e) => ShowQuestion((DeletionQuestion)VideoPlace.DataContext);

    private void OnKeep(object sender, RoutedEventArgs e) => ShowQuestion(null);

    private void OnDelete(object sender, RoutedEventArgs e) => DeleteVideo(asked!);

    private void OnAction(object sender, RoutedEventArgs e)
    {
        if (((ActionButton)((FrameworkElement)sender).DataContext).Action is var action && action == ScreenAction.DeleteAgain) // REC-5
            OnAsk(sender, e);
        else
            Press(action);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || asked is null)
            return;
        ShowQuestion(null);
        e.Handled = true;
    }

    private static IEnumerable<Button> Buttons(DependencyObject of) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(of))
        .Select(i => VisualTreeHelper.GetChild(of, i)).SelectMany(c => c is Button button ? [button] : Buttons(c));

    /// <summary>What is the same stays: the focus and an opened reason are not lost (UI-7).</summary>
    private static void Change<T>(ObservableCollection<T> shown, IReadOnlyList<T> now)
    {
        for (var i = 0; i < now.Count; i++)
            if (i == shown.Count)
                shown.Add(now[i]);
            else if (!Equals(shown[i], now[i]))
                shown[i] = now[i];
        while (shown.Count > now.Count)
            shown.RemoveAt(now.Count);
    }

    private void Draw(Tape now)
    {
        if (tape is not null && tape.Length == now.Length && tape.Done == now.Done && tape.Marks.SequenceEqual(now.Marks))
            return;
        tape = now;
        TapePlace.Visibility = now.Length == "" ? Visibility.Collapsed : Visibility.Visible;
        TapeEnd.Text = now.Length;
        AutomationProperties.SetName(TapeMarks, $"Лента стрима, {now.Length}, отмечено мест, откуда взяты клипы: {now.Marks.Count}");
        TapeMarks.Children.Clear();
        numbers.Clear();
        if (now.Done > 0)
            Put("TapeDone", 0, now.Done, "").Margin = new(1, 4, 0, 4);
        foreach (var mark in now.Marks)
            Put("Accent", mark.At, mark.Length, mark.Number).ToolTip = mark.Tip;

        Rectangle Put(string brush, double at, double length, string number)
        {
            var row = new Grid();
            foreach (var part in new[] { at, length, Math.Max(0, 1 - at - length) })
                row.ColumnDefinitions.Add(new() { Width = new(part, GridUnitType.Star) });
            row.ColumnDefinitions[1].MinWidth = 4;
            var place = new Rectangle();
            place.SetResourceReference(Shape.FillProperty, brush);
            var text = new TextBlock { Text = number };
            text.SetResourceReference(TextBlock.FontSizeProperty, "F12");
            text.SizeChanged += OnTapeWidth;
            numbers.Add(text);
            var above = new Canvas { VerticalAlignment = VerticalAlignment.Top, Children = { text } }; // a canvas cuts nothing
            Canvas.SetBottom(text, 2);
            Grid.SetColumn(place, 1);
            Grid.SetColumn(above, 1);
            row.Children.Add(place);
            row.Children.Add(above);
            TapeMarks.Children.Add(row);
            return place;
        }
    }

    /// <summary>A number that would lie on another one is not shown; the first clips have the right of way.</summary>
    private void OnTapeWidth(object sender, SizeChangedEventArgs e)
    {
        List<Rect> taken = [];
        foreach (var number in numbers)
        {
            var place = new Rect(number.TranslatePoint(default, TapeMarks), number.RenderSize);
            var fits = !taken.Exists(place.IntersectsWith);
            number.Visibility = fits ? Visibility.Visible : Visibility.Hidden; // hidden, not collapsed: it keeps its size
            if (fits)
                taken.Add(Rect.Inflate(place, 3, 0));
        }
    }

    /// <summary>As many columns as fit, not narrower than 300 at the ordinary size of the text.</summary>
    private void OnClipsWidth(object sender, SizeChangedEventArgs e)
    {
        var least = 300 * (double)FindResource("F14") / Engine.Screens.Frame.Text;
        ((WrapPanel)sender).ItemWidth = Math.Floor(e.NewSize.Width / Math.Max(1, Math.Floor(e.NewSize.Width / least)));
    }

    private void OnWatch(object sender, RoutedEventArgs e) => Open(sender, "");

    private void OnShowInFolder(object sender, RoutedEventArgs e) => Open(sender, "/select,");

    private void Open(object sender, string how)
    {
        // Without the file Explorer would open some other folder; the row will say so in a second.
        if (((ClipRow)((FrameworkElement)sender).DataContext).ClipFile is { } file && File.Exists(file))
            explorer($"{how}\"{file}\"");
    }
}
