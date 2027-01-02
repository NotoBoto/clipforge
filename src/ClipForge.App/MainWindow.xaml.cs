using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClipForge.App.Screens;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Twitch;

namespace ClipForge.App;

/// <summary>A screen shows what the engine has decided and nothing else.</summary>
internal interface IScreen
{
    void Show(ScreenState state);

    /// <summary>UI-9: a question waits for an answer, "back" and "forward" do not take it away (UI-12).</summary>
    bool IsAsking => false;
}

/// <summary>Not a record: the list keeps its items by their hash, and the number changes.</summary>
internal sealed class MenuItem(Section section, string name, Geometry icon) : INotifyPropertyChanged
{
    public Section Section => section;
    public string Name => name;
    public Geometry Icon => icon;

    private string count = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>INB-1: how many clips wait; empty: none, or it is another section.</summary>
    public string Count
    {
        get => count;
        set
        {
            if (count == value)
                return;
            count = value;
            PropertyChanged?.Invoke(this, new(null));
        }
    }

    public string Aloud => Count == "" ? Name : $"{Name}, ждут вас: {Count}";
}

/// <summary>UI-12: a place in the history.</summary>
/// <param name="Section">What is chosen in the menu there.</param>
/// <param name="Make">The screen, new every time; null: what it was about is gone.</param>
internal sealed record Stop(Section Section, Func<UserControl?> Make);

/// <summary>The frame: the menu, the place for a screen, the refresh of what is shown.</summary>
internal partial class MainWindow : Window
{
    private static readonly TimeSpan InTray = TimeSpan.FromSeconds(10);

    private readonly Func<ScreenState> read;
    internal DispatcherTimer Timer { get; } = new() { Interval = InTray };
    private double textScale = 1;
    private readonly DispatcherTimer silence = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly SemaphoreSlim one = new(1); // reading or saving: what was read before a change is not shown after it
    private Action? undo;
    private object? undoOf;
    private object? acting; // the last press while it is at work
    private ScreenState? last;
    private readonly Stack<Stop> back = [], forward = [];
    private Stop? here;
    private readonly Dictionary<string, ChannelDraft> drafts = []; // by our id of the channel
    private readonly HashSet<string> deleted = []; // as above
    private readonly NewChannelDraft adding = new();
    private readonly ClipsMemory clips = new();

    /// <summary>UI-12: WPF gives these commands Backspace and Alt with arrows too; one Backspace too many in a number would leave the screen.</summary>
    static MainWindow()
    {
        NavigationCommands.BrowseBack.InputGestures.Clear();
        NavigationCommands.BrowseForward.InputGestures.Clear();
    }

    /// <param name="read">The state for the screens; called on another thread.</param>
    /// <param name="palette">For tests; as in Windows if not given.</param>
    public MainWindow(Func<ScreenState> read, Palette? palette = null, double textScale = 1)
    {
        this.read = read;
        InitializeComponent();
        if (palette is { } given)
        {
            Theme.Apply(this, given, textScale);
            this.textScale = textScale;
        }
        else
            Theme.Follow(this, OnTextScale);
        Sections.ItemsSource = Engine.Screens.Menu.Ready.Select(s => new MenuItem(s, Engine.Screens.Menu.Of(s), (Geometry)FindResource($"Icon{s}"))).ToList();
        Sections.SelectedIndex = 0;
        SizeChanged += (_, _) => Arrange();
        Timer.Tick += async (_, _) => await RefreshAsync();
        silence.Tick += (_, _) =>
        {
            if (!Undo.IsKeyboardFocused && !Said.IsMouseOver) // not from under the hands (UI-7)
                Say(null);
        };
        Timer.Start();
        Loaded += (_, _) => Arrange();
        IsVisibleChanged += async (_, _) =>
        {
            Timer.Interval = IsVisible ? TimeSpan.FromSeconds(1) : InTray;
            if (IsVisible)
                await RefreshAsync();
        };
    }

    /// <summary>UI-5: true only at the exit; otherwise the cross only hides the window.</summary>
    public bool MayClose { get; set; }

    /// <summary>SET-6: looks at the key of Twitch; true: the user asked for it.</summary>
    public Func<bool, Task> CheckKey { get; init; } = _ => Task.CompletedTask;

    /// <summary>WIN-2…WIN-5: does what a button says with this recording. The answer: null or what did not work out.</summary>
    public Func<ScreenAction, string, Task<string?>> Do { get; init; } = (_, _) => Task.FromResult<string?>(null);

    /// <summary>WIN-4: the video of this question; the user has agreed.</summary>
    public Func<DeletionQuestion, Task<string?>> DeleteVideo { get; init; } = _ => Task.FromResult<string?>(null);

    /// <summary>CHN-9, by our id: what to ask before the channel is deleted; null: not known.</summary>
    public Func<string, Task<ChannelDeletionQuestion?>> AskDeleteChannel { get; init; } = _ => Task.FromResult<ChannelDeletionQuestion?>(null);

    /// <summary>DEL-6: the user has agreed to this question. The answer: what became of it.</summary>
    public Func<ChannelDeletionQuestion, Task<string?>> DeleteChannel { get; init; } = _ => Task.FromResult<string?>(null);

    /// <summary>NOTE-7: every state that was read, also when the window is in the tray.</summary>
    public Action<ScreenState> Seen { get; init; } = _ => { };

    /// <summary>SET-4.</summary>
    public Action PlaySound { get; init; } = () => { };

    /// <summary>WATCH-4, WATCH-5; null: Twitch is not asked.</summary>
    public HandDesk? Hand { get; init; }

    /// <summary>The data folder, for the button that opens it.</summary>
    public string Data { get; init; } = "";

    /// <summary>For the screen of the camera: one for the whole session, or an answer that is still being saved could be lost.</summary>
    public CameraDesk? Cameras { get; init; }

    /// <summary>SET-8, and on the screen of clips the names of the accounts and the answers about the unclear clips (ONCE-5); null: nobody to ask.</summary>
    public PublishDesk? Publishing { get; init; }

    /// <summary>SET-3; if not given, nothing outside the window is read or changed.</summary>
    public Autostart Autostart { get; init; } = new(_ => null, (_, _) => { }, "");

    /// <summary>UI-8: a change of the base, called on another thread; null: it was not saved.</summary>
    public Func<Func<Database, Saved>, Saved?> Change { get; init; } = _ => null;

    /// <summary>CHN-1: what was typed; the answer is the name of the new channel (null: nothing changed) and what to say.</summary>
    public Func<string, Task<(string? Name, string Words)>> AddChannel { get; init; } = _ => Task.FromResult<(string?, string)>((null, ""));

    /// <summary>INB-2: a new one for every opening of the screen of clips.</summary>
    public Func<ClipPlayer> Player { get; init; } = () => new WindowsClipPlayer();

    /// <summary>INB-4: counts the time in which a press does not.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>REC-6: starts explorer.exe with these arguments. It opens the player itself, so the player outlives this program (RUN-2).</summary>
    public Action<string> Explorer { get; init; } = arguments => Process.Start("explorer.exe", arguments)?.Dispose();

    /// <summary>KEY-2: opens this page. Through the shell and not explorer.exe, which divides its arguments at the commas.</summary>
    public Action<string> Browser { get; init; } = page => Process.Start(PageOf(page))?.Dispose();

    internal static ProcessStartInfo PageOf(string page) => new(page) { UseShellExecute = true };

    /// <summary>UI-7: what is under the hands of the person is not redrawn; the next look comes in a second.</summary>
    private bool IsBusy => FocusManager.GetFocusedElement(this) is TextBoxBase or PasswordBox || Mouse.LeftButton == MouseButtonState.Pressed;

    /// <summary>From the tray, at the start and for a second start. After the exit has begun there is nothing to show.</summary>
    /// <returns>False: the program is closing.</returns>
    public bool Open()
    {
        if (MayClose)
            return false;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal; // Windows itself makes it maximized again if it was
        Activate();
        return true;
    }

    /// <summary>NOTE-6.</summary>
    public void OpenOverview()
    {
        if (!Open() || Place.Content is OverviewScreen)
            return;
        if (Sections.SelectedIndex == 0) // a recording is open
            OpenSection();
        else
            Sections.SelectedIndex = 0;
    }

    /// <summary>UI-5: a second start brings this window forward.</summary>
    public void OpenFor(Session session) => session.Listen(() => Dispatcher.BeginInvoke(() =>
    {
        if (Open())
            session.Shown();
    }));

    internal void StartExplorer(string arguments)
    {
        try
        {
            Explorer(arguments);
        }
        catch (Win32Exception) // UI-10: a step may be going, so the program stays
        {
            Say("Не открыто: Windows не смогла запустить Проводник.");
        }
    }

    private void OpenPage(string page)
    {
        try
        {
            Browser(page);
        }
        catch (Win32Exception) // as above
        {
            Say("Не открыто: Windows не смогла запустить браузер.");
        }
    }

    /// <summary>A button of any screen or of the tray.</summary>
    public async void Press(ScreenAction action, string recording = "") => await PressAsync(action, recording);

    internal async Task PressAsync(ScreenAction action, string recording)
    {
        if (action == ScreenAction.OpenData)
            StartExplorer($"\"{Data}\"");
        else if (action == ScreenAction.OpenLogs)
            StartExplorer($"\"{new DataFolder(Data).LogsToOpen}\"");
        else if (action == ScreenAction.MarkCamera)
            OpenCamera(Cameras!, last!.Recordings.Items.First(i => i.Row.Id == recording).ChannelId);
        else if ((action & ScreenActions.Room) != 0) // the place on the disk is at the top of the settings
            Sections.SelectedItem = ItemOf(Section.Settings);
        else
            await ActAsync((action, recording), () => Do(action, recording));
    }

    /// <param name="what">The same twice in a row is one press; another one waits for its turn in the engine.</param>
    private async Task ActAsync(object what, Func<Task<string?>> act)
    {
        if (what.Equals(acting))
            return;
        acting = what;
        Say(null); // now and not at the end: what another press has said by then stays
        try
        {
            if (await act() is { } words)
                Say(words);
        }
        finally
        {
            if (what.Equals(acting))
                acting = null;
        }

        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (MayClose || !one.Wait(0))
            return;
        try
        {
            var busy = IsBusy;
            var state = await Task.Run(read);
            if (MayClose) // the exit has begun meanwhile: there is no icon any more
                return;
            Seen(state);
            if (busy)
                return;
            Keep(state);
            if (IsVisible && !IsBusy) // may have begun to type meanwhile
                (Place.Content as IScreen)?.Show(state);
        }
        finally
        {
            one.Release();
        }
    }

    /// <summary>What was read last.</summary>
    internal ScreenState? Last => last;

    private void Keep(ScreenState state)
    {
        last = state;
        ItemOf(Section.Clips).Count = ClipsPage.CountWaiting(state) is > 0 and var n ? $"{n}" : "";
    }

    /// <summary>UI-8: saves what was typed into a field (null: a switch) and shows the screen as it is now.</summary>
    public async Task<Saved?> SaveAsync(TextBox? field, Func<Database, Saved> change)
    {
        await one.WaitAsync();
        try
        {
            var saved = await Task.Run(() => Change(change));
            Keep(await Task.Run(read));
            if (!IsBusy || field is { IsFocused: true }) // the hands may already be in another field
                (Place.Content as IScreen)?.Show(last!);
            return saved;
        }
        finally
        {
            one.Release();
        }
    }

    /// <param name="words">Null: silence.</param>
    /// <param name="undo">Null: there is nothing to take back.</param>
    /// <param name="of">What it would bring back, for <see cref="DropUndo"/>.</param>
    public void Say(string? words, Action? undo = null, object? of = null)
    {
        silence.Stop();
        (this.undo, undoOf) = (undo, of);
        SaidWords.Text = words;
        Said.Visibility = words is null ? Visibility.Collapsed : Visibility.Visible;
        Undo.Visibility = undo is null ? Visibility.Collapsed : Visibility.Visible;
        if (words is not null)
            silence.Start();
    }

    /// <summary>"Отменить" would write over what the user has just done; that of anything else stays.</summary>
    public void DropUndo(object of)
    {
        if (undo is not null && of.Equals(undoOf))
            Say(null);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (MayClose)
            return;
        e.Cancel = true;
        Hide();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
            Hide();
    }

    /// <summary>CAM-1.</summary>
    /// <param name="channel">Our id: the name may change while this place is in the history (WATCH-7).</param>
    /// <param name="onlyBanners">CHN-4: "Отметить баннеры".</param>
    internal void OpenCamera(CameraDesk desk, string channel, bool onlyBanners = false, Section from = Section.Overview) =>
        Go(new(from, () => deleted.Contains(channel) ? null : new CameraScreen(desk, channel, onlyBanners) { Leave = () => OpenChannelOf(channel) }));

    /// <summary>CHN-5: the place of the donations.</summary>
    /// <param name="channel">Our id.</param>
    internal void OpenDonation(string channel, Section from = Section.Channels) => Go(new(from, () =>
        last!.Profiles.FirstOrDefault(p => p.Channel.Id == channel) is { } it && ChannelPage.Newest(last, it.Channel.Name) is { } recording
            ? new DonationScreen(Cameras!, it, recording) { Leave = () => OpenChannelOf(channel) } : null));

    private void OnSectionChanged(object sender, SelectionChangedEventArgs e) => OpenSection();

    /// <summary>The section of an opened recording is still chosen in the menu: choosing it again leads back.</summary>
    private void OnSectionAgain(object sender, InputEventArgs e)
    {
        if (Place.Content is RecordingScreen or CameraScreen or ChannelScreen or DonationScreen or ClipsScreen { IsFirst: false } && e is MouseEventArgs or KeyEventArgs { Key: Key.Enter or Key.Space })
            OpenSection();
    }

    private void OpenSection()
    {
        if (Sections.SelectedItem is MenuItem { Section: Section.Clips })
        {
            OpenClips();
            return;
        }

        if (Sections.SelectedItem is MenuItem item)
            Go(new(item.Section, () => item.Section switch
            {
                Section.Overview => new OverviewScreen(id => OpenRecording(Section.Overview, id), clip => OpenClips(clip is null ? null : ClipList.Accepted, clip), folder => StartExplorer($"\"{folder}\""),
                    OpenSettings, Press, OpenChannel, adding),
                Section.Channels => new ChannelsScreen(OpenChannel, adding),
                Section.Settings => new SettingsScreen(CheckKey, Autostart, Data, folder => StartExplorer($"\"{folder}\""), question => _ = ActAsync(question, () => DeleteVideo(question)), PlaySound, Publishing, OpenPage),
                _ => throw new InvalidOperationException(),
            }));
    }

    /// <param name="atPublishing">NOTE-10: this block is in the middle of the screen of settings.</param>
    private void OpenSettings(bool atPublishing)
    {
        Sections.SelectedItem = ItemOf(Section.Settings);
        if (!atPublishing || Place.Content is not SettingsScreen screen)
            return;
        UpdateLayout();
        Scroll.ScrollToVerticalOffset(screen.Publish.TranslatePoint(default, screen).Y);
        screen.Publish.Heading.Focus();
    }

    /// <summary>INB-1.</summary>
    /// <param name="list">Null: where there is something to do.</param>
    /// <param name="clip">Opened from that list.</param>
    internal void OpenClips(ClipList? list = null, Guid? clip = null) =>
        Go(new(Section.Clips, () => new ClipsScreen(new(Clock, clips, list, clip), clips, Player(), isFirst: list is null)));

    private MenuItem ItemOf(Section section) => Sections.Items.Cast<MenuItem>().Single(i => i.Section == section);

    /// <param name="from">Stays chosen in the menu.</param>
    internal void OpenRecording(Section from, string id) => Go(new(from, () => RecordingPage.Of(last!, id) is null ? null : new RecordingScreen(id, StartExplorer)
    {
        Press = action => Press(action, id),
        DeleteVideo = question => _ = ActAsync(question, () => DeleteVideo(question)),
        OpenChannel = OpenChannel,
    }));

    /// <param name="name">Null, or no longer there, as after a change of the name at Twitch: the list of all of them.</param>
    internal void OpenChannel(string? name) => OpenChannelOf(last?.Profiles.FirstOrDefault(p => p.Channel.Name == name)?.Channel.Id);

    /// <param name="id">Our id; null or not there: the list of all of them.</param>
    private void OpenChannelOf(string? id)
    {
        if (id is not null && last?.Profiles.Any(p => p.Channel.Id == id) == true)
            Go(new(Section.Channels, () => ChannelPage.Of(last!, id, new()) is null ? null
                : new ChannelScreen(id, drafts.TryGetValue(id, out var draft) ? draft : drafts[id] = new(), Hand, recording => OpenRecording(Section.Channels, recording), OpenSection)));
        else
        {
            Choose(Section.Channels);
            OpenSection();
        }
    }

    /// <summary>CHN-1, CHN-3: the screen of a channel that has just been added; what was read before does not know it.</summary>
    public async Task OpenNewAsync(string name)
    {
        var from = Place.Content;
        await ReadAsync();
        if (MayClose || Place.Content != from)
            return;
        OpenChannel(name);
        FocusManager.SetFocusedElement(this, (Place.Content as ChannelScreen)?.Heading); // not Focus(): the window may be in the tray
    }

    private async Task ReadAsync()
    {
        await one.WaitAsync();
        try
        {
            last = await Task.Run(read);
        }
        finally
        {
            one.Release();
        }
    }

    /// <summary>DEL-6. Whatever was about the channel gives way to the list of them, here and in the history.</summary>
    internal async Task DeleteChannelAsync(ChannelDeletionQuestion question)
    {
        await ActAsync(question, () => DeleteChannel(question));
        await ReadAsync(); // the refresh may have been skipped
        if (MayClose || last!.Broken || last.Profiles.Any(p => p.Channel.Id == question.Channel))
            return;
        deleted.Add(question.Channel);
        if (Place.Content is ChannelScreen or RecordingScreen or CameraScreen or DonationScreen && here!.Make() is null)
            OpenChannelOf(null);
    }

    /// <summary>Without opening it.</summary>
    private void Choose(Section section)
    {
        Sections.SelectionChanged -= OnSectionChanged;
        Sections.SelectedItem = ItemOf(section);
        Sections.SelectionChanged += OnSectionChanged;
    }

    /// <summary>Every way to another screen except "back" and "forward".</summary>
    private void Go(Stop stop)
    {
        if (stop.Make() is not { } screen)
            return;
        if (here is not null)
            back.Push(here);
        forward.Clear();
        Choose(stop.Section);
        Put(stop, screen);
    }

    /// <summary>UI-12: Windows makes the same command of a side button of the mouse and of the keys "back" and "forward".</summary>
    private void OnBack(object sender, ExecutedRoutedEventArgs e) => Step(back, forward);

    private void OnForward(object sender, ExecutedRoutedEventArgs e) => Step(forward, back);

    private void Step(Stack<Stop> from, Stack<Stop> to)
    {
        if (Mouse.Captured is not null || Place.Content is IScreen { IsAsking: true }) // captured: a menu is open or something is dragged
            return;
        while (from.TryPop(out var stop))
            if (stop.Make() is { } screen)
            {
                to.Push(here!);
                Choose(stop.Section);
                (Sections.ItemContainerGenerator.ContainerFromItem(Sections.SelectedItem) as UIElement)?.Focus(); // as by the menu: a field is left while it is still in the window (UI-8)
                Put(stop, screen);
                return;
            }
    }

    private async void Put(Stop stop, UserControl screen)
    {
        here = stop;
        (Place.Content as ClipsScreen)?.Leave();
        Place.Content = screen;
        Foot.Content = (screen as CameraScreen)?.Foot ?? (object?)(screen as ClipsScreen)?.Foot;
        if (last is not null) // UI-7 is about what is already shown; the mouse button is still down here
            (Place.Content as IScreen)?.Show(last);
        Scroll.ScrollToTop();
        await RefreshAsync();
    }

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        var action = undo;
        Say(null);
        action?.Invoke();
    }

    private void OnTextScale(double scale)
    {
        textScale = scale;
        Arrange();
    }

    /// <summary>UI-3: once for all screens; the right column of a screen is <see cref="Columns"/>.</summary>
    private void Arrange()
    {
        var narrow = Engine.Screens.Frame.IsNarrow(Shell.ActualWidth, textScale);
        Columns.SetIsNarrow(this, narrow);
        DockPanel.SetDock(MenuPlace, narrow ? Dock.Top : Dock.Left);
        MenuPlace.Width = narrow ? double.NaN : (double)FindResource("MenuWidth");
        MenuPlace.Padding = narrow ? new(10, 6, 10, 6) : new(8, 12, 8, 12);
        Place.Margin = narrow ? new(16, 18, 16, 32) : new(28, 24, 28, 40);
    }
}
