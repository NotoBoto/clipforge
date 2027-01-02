using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Twitch;

namespace ClipForge.App.Screens;

/// <summary>What is typed on the screen of a channel and is not in the base; lives until the exit.</summary>
internal sealed class ChannelDraft
{
    public string Link { get; set; } = "";
    public MarkedWords? Answer { get; set; }

    /// <summary>The lines with one half only are here and not in the profile. Never changed in place: a save reads it on another thread.</summary>
    public IReadOnlyList<WordRow>? Words { get; set; }
}

/// <summary>CHN-3…CHN-9.</summary>
internal partial class ChannelScreen : UserControl, IScreen
{
    private static readonly TimeSpan BeforeRepeat = TimeSpan.FromMinutes(1);

    private readonly string channel;
    private readonly ChannelDraft draft;
    private readonly HandDesk? hand;
    private readonly Action<string> openRecording;
    private readonly Action openAll;
    private readonly ObservableCollection<WordRow> words = [];
    private readonly ObservableCollection<ChannelBox> boxes = [];
    private ChannelOpen open = new();
    private ScreenState? last;
    private DateTimeOffset? askAt = DateTimeOffset.MinValue; // null: it is being asked, or there is nothing more to ask
    private bool isPutting;
    private ChannelDeletionQuestion? asked;

    /// <param name="channel">Our id.</param>
    /// <param name="hand">Null: Twitch is not asked.</param>
    /// <param name="openRecording">As of the overview.</param>
    public ChannelScreen(string channel, ChannelDraft draft, HandDesk? hand, Action<string> openRecording, Action openAll)
    {
        (this.channel, this.draft, this.hand, this.openRecording, this.openAll) = (channel, draft, hand, openRecording, openAll);
        InitializeComponent();
        MinLength.Save = (database, text) => ChannelFields.MinLength(database, channel, text);
        Clips.Save = (database, text) => ChannelFields.Clips(database, channel, text);
        SelectionCard.Save = (database, text) => ChannelFields.SelectionCard(database, channel, text);
        CaptionCard.Save = (database, text) => ChannelFields.CaptionCard(database, channel, text);
        WordRows.ItemsSource = words;
        Boxes.ItemsSource = boxes;
        WillFinish.Text = ChannelPage.WillFinish;
        Link.Text = draft.Link;
        ShowAnswer(draft.Answer);
    }

    public bool IsAsking => asked is not null;

    private MainWindow Window => (MainWindow)System.Windows.Window.GetWindow(this);

    public void Show(ScreenState state)
    {
        last = state;
        if (draft.Words is null && state.Profiles.FirstOrDefault(p => p.Channel.Id == channel) is { } first)
            draft.Words = ChannelFields.Rows(first.Profile);
        ShowDraft();
        if (askAt <= state.Recordings.At)
            AskLast();
        if (ChannelPage.Of(state, channel, open) is not { } now || now.Equals(DataContext)) // nothing new: nothing is redrawn
            return;
        var focused = System.Windows.Window.GetWindow(this) is { } window && FocusManager.GetFocusedElement(window) is FrameworkElement one && IsAncestorOf(one) ? one : null;
        DataContext = now;
        RowList.Change(boxes, now.Boxes, b => b.Button); // the focus stays on a button whose words have changed
        MinLength.Show(now.MinLength);
        Clips.Show(now.ClipCount);
        SelectionCard.Show(now.SelectionCard);
        CaptionCard.Show(now.CaptionCard);
        (NoRecords.Visibility, RecordsBox.Visibility) = now.Records.Count == 0 ? (Visibility.Visible, Visibility.Collapsed) : (Visibility.Collapsed, Visibility.Visible);
        WatchedPlace.Visibility = now.Watched ? Visibility.Visible : Visibility.Collapsed;
        if (focused is null)
            return;
        UpdateLayout();
        if (!focused.IsVisible || !IsAncestorOf(focused)) // UI-7: what was pressed is done and gone
            Heading.Focus();
    }

    /// <summary>An answer or "Отменить" may have come to this screen as it was opened before.</summary>
    private void ShowDraft()
    {
        RowList.Change(words, [.. draft.Words ?? []], w => w);
        WordsHead.Visibility = words.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Link.Text != draft.Link)
            Link.Text = draft.Link;
        if (!Equals(Answer.Content, draft.Answer))
            ShowAnswer(draft.Answer);
    }

    private void Open(ChannelOpen what)
    {
        open = what;
        Show(last!);
    }

    /// <summary>WATCH-4: once when the screen is opened; while the answer is not known, again in a minute.</summary>
    private async void AskLast()
    {
        askAt = null;
        if (hand is null)
            return;
        var answer = await hand.LastAsync(channel);
        if (answer.AskAgain)
            askAt = last!.Recordings.At + BeforeRepeat;
        open = open with { Last = answer.Offer }; // seen at the next look: the user may be typing now (UI-7)
    }

    /// <summary>CHN-9. What will go is counted on the disk, so it is asked for at the press and not every second.</summary>
    private async void OnAsk(object sender, RoutedEventArgs e)
    {
        var window = Window;
        window.Say(null);
        if (await window.AskDeleteChannel(channel) is not { } question)
            window.Say("Не получилось: ошибка программы. Подробности — в техническом журнале, папка logs.");
        else if (IsVisible)
            ShowQuestion(question);
    }

    /// <summary>UI-9: the focus is on the answer that changes nothing; null: back to the link.</summary>
    private async void ShowQuestion(ChannelDeletionQuestion? question)
    {
        asked = question;
        Question.DataContext = question;
        (Question.Visibility, Ask.Visibility) = question is null ? (Visibility.Collapsed, Visibility.Visible) : (Visibility.Visible, Visibility.Collapsed);
        if (question is null)
        {
            Ask.Focus();
            return;
        }

        Keep.Content = question.MayDelete ? "Оставить" : "Понятно";
        Delete.Visibility = question.MayDelete ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayout();
        Keep.Focus();
        Question.BringIntoView(); // after the focus, which scrolls to the button only

        // With large text the red button comes where the link was: the second press of a double click must not answer.
        Delete.IsEnabled = false;
        await Task.Delay(TimeSpan.FromSeconds(1));
        if (ReferenceEquals(asked, question)) // otherwise it is another question, with a second of its own
            Delete.IsEnabled = true;
    }

    private void OnKeep(object sender, RoutedEventArgs e) => ShowQuestion(null);

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        Question.IsEnabled = false; // it is being done: "back" and Esc do not take it away
        await Window.DeleteChannelAsync(asked!);
        Question.IsEnabled = true;
        if (IsVisible) // it is still here: what was in the way is said, the numbers may be other ones now
            ShowQuestion(null);
    }

    private void OnQuestionKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || asked is null)
            return;
        ShowQuestion(null);
        e.Handled = true;
    }

    private void OnAll(object sender, RoutedEventArgs e) => openAll();

    private void OnOpened(string id) => openRecording(id);

    private void OnMore(object sender, RoutedEventArgs e) => Open(open with { All = !open.All });

    private void OnUnwatch(object sender, RoutedEventArgs e) => Watch(false);

    private void OnBox(object sender, RoutedEventArgs e)
    {
        var button = ((ChannelBox)((FrameworkElement)sender).DataContext).Button;
        if (button == ChannelButton.Last)
            PutLast();
        else
            Watch(button == ChannelButton.Watch);
    }

    private void OnCamera(object sender, RoutedEventArgs e) => Window.OpenCamera(Window.Cameras!, channel, from: Section.Channels);

    private void OnBanners(object sender, RoutedEventArgs e) => Window.OpenCamera(Window.Cameras!, channel, onlyBanners: true, from: Section.Channels);

    private void OnDonation(object sender, RoutedEventArgs e) => Window.OpenDonation(channel);

    /// <summary>CAM-12, UI-9.</summary>
    private async void OnGiveUp(object sender, RoutedEventArgs e)
    {
        var (window, desk) = (Window, Window.Cameras!);
        if (last!.Profiles.Single(p => p.Channel.Id == channel).Channel.Draft is not { } draft)
            return;
        var isDone = await SaveAsync(null);
        window.Say(isDone ? "Отметка отменена" : "Не сохранено: ошибка программы.", isDone ? async () => await SaveAsync(CameraDraft.Parse(draft)) : null, (typeof(CameraScreen), channel));

        async Task<bool> SaveAsync(CameraDraft? what)
        {
            await desk.One.WaitAsync();
            try
            {
                return await Task.Run(() => desk.Save(channel, what));
            }
            finally
            {
                desk.One.Release();
                _ = CameraScreen.ReloadAsync(window, channel);
                await window.RefreshAsync();
            }
        }
    }

    /// <summary>CHN-6.</summary>
    private async void Watch(bool on)
    {
        var window = Window;
        window.Say(null);
        if (await window.SaveAsync(null, database =>
            {
                StreamCommands.Watch(database, channel, on);
                return new(0, null, "");
            }) is null)
            window.Say("Не сохранено: ошибка программы.");
    }

    private async void PutLast()
    {
        if (isPutting || open.Last is not { } offer)
            return;
        var window = Window;
        isPutting = true;
        Open(open with { Busy = true });
        var answer = await hand!.PutAsync(channel, offer.Id, isLast: true);
        isPutting = false;
        open = open with { Busy = false }; // seen at the next look: the user may be typing now (UI-7)
        window.Say(answer.Words);
        await window.RefreshAsync();
    }

    /// <summary>CHN-7.</summary>
    private async void OnLink(object sender, RoutedEventArgs e)
    {
        if (isPutting || hand is null)
            return;
        var window = Window;
        isPutting = true;
        ShowAnswer(null);
        Process.Content = "Проверяем…";
        var link = Link.Text;
        var answer = await hand.PutAsync(channel, link);
        isPutting = false;
        Process.Content = "Обработать";
        if (answer.Done && draft.Link == link) // another screen of this channel may be open by now
            draft.Link = "";
        draft.Answer = new(answer.Words, answer.Mark);
        ShowDraft();
        await window.RefreshAsync();
    }

    private void OnLinkKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        Process.Focus(); // while the field has the focus the list below is not redrawn (UI-7)
        OnLink(sender, e);
    }

    private void OnLinkTyped(object sender, TextChangedEventArgs e) => draft.Link = Link.Text;

    private void ShowAnswer(MarkedWords? answer)
    {
        draft.Answer = answer;
        Answer.Content = Answer.DataContext = answer;
        Answer.Visibility = answer is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private Saved SaveWords(Database database) => ChannelFields.Words(database, channel, draft.Words!);

    private void OnWordLoaded(object sender, RoutedEventArgs e)
    {
        var field = (NumberField)sender;
        if (field.DataContext is not WordRow row)
            return;
        var isHeard = field.Name == "Heard";
        field.Show(isHeard ? row.Heard : row.Written);
        field.Save = (database, text) =>
        {
            var former = Put(text);
            try
            {
                return SaveWords(database);
            }
            catch
            {
                Put(former);
                throw;
            }
        };

        string Put(string text)
        {
            var former = isHeard ? row.Heard : row.Written;
            _ = isHeard ? row.Heard = text : row.Written = text;
            return former;
        }
    }

    private async void OnAddWord(object sender, RoutedEventArgs e)
    {
        draft.Words = [.. draft.Words ?? [], new()];
        ShowDraft();
        await Dispatcher.InvokeAsync(() => WordRows.ItemContainerGenerator.ContainerFromIndex(words.Count - 1) is ContentPresenter added
            ? ((NumberField)WordRows.ItemTemplate.FindName("Heard", added)).Input.Focus() : false, DispatcherPriority.Background); // when it is there
    }

    private async void OnRemoveWord(object sender, RoutedEventArgs e)
    {
        var (window, row) = (Window, (WordRow)((FrameworkElement)sender).DataContext);
        var at = words.IndexOf(row);
        AddWord.Focus(); // the button goes away
        window.Say(null);
        draft.Words = [.. draft.Words!.Where(w => w != row)];
        ShowDraft();
        if (await window.SaveAsync(null, SaveWords) is { } saved)
            window.Say(saved.Words, Return);
        else
        {
            Return();
            window.Say("Не сохранено: ошибка программы.");
        }

        async void Return()
        {
            List<WordRow> all = [.. draft.Words!];
            all.Insert(Math.Min(at, all.Count), row);
            draft.Words = all;
            ShowDraft();
            await window.SaveAsync(null, SaveWords);
        }
    }
}
