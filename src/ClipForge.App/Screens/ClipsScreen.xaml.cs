using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

/// <summary>INB-1…INB-8. What a press means and when it counts is decided by <see cref="ClipsPage"/>.</summary>
internal partial class ClipsScreen : UserControl, IScreen
{
    private const double Dimmed = 0.55, Swipe = 90;

    public static readonly DependencyProperty DimProperty = DependencyProperty.Register(nameof(Dim), typeof(double), typeof(ClipsScreen), new(1.0));

    private readonly ClipsPage page;
    private readonly ClipsMemory memory;
    private readonly ClipPlayer player;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private ScreenState state = null!;
    private ClipsView? view;
    private Guid? playing, prepared; // prepared: compared too (CLIP-3)
    private int opening; // grows with every clip that is to be opened
    private bool isOpened; // the player has the clip that is shown, not yet the former one
    private (ClipOrder Order, ClipOutcome Outcome, string? Why)? done;
    private double? dragFrom;
    private bool isLeft, hasMoved, isFilling, hasAskedNames;

    /// <param name="isFirst">What the menu opens.</param>
    public ClipsScreen(ClipsPage page, ClipsMemory memory, ClipPlayer player, bool isFirst)
    {
        (this.page, this.memory, this.player, IsFirst) = (page, memory, player, isFirst);
        InitializeComponent();
        PlayerPlace.Content = player;
        foreach (var list in Enum.GetValues<ClipList>())
        {
            var tab = new Button { Margin = new(0, 0, 4, 4) };
            tab.SetResourceReference(StyleProperty, "Tab");
            tab.Click += (_, _) => Window.OpenClips(list);
            Tabs.Children.Add(tab);
        }

        foreach (var mark in Enum.GetValues<ClipMark>())
        {
            var chip = new ToggleButton { Content = ClipsPage.Of(mark), Tag = $"{(int)mark + 1}" };
            AutomationProperties.SetName(chip, ClipsPage.Of(mark));
            AutomationProperties.SetAcceleratorKey(chip, $"{(int)mark + 1}");
            chip.SetResourceReference(StyleProperty, "Chip");
            chip.Click += (_, _) => Toggle(mark);
            Marks.Children.Add(chip);
        }

        SpeedList.ItemsSource = ClipsPage.Speeds.Select(ClipsPage.OfSpeed).ToList();
        Foot.No.Click += (_, _) => Run(page.Decline());
        Foot.Yes.Click += (_, _) => Run(page.Right());
        Foot.Return.Click += (_, _) => Run(page.Return());
        Foot.Undo.Click += (_, _) => Run(page.Undo(isKey: false));
        Foot.Folder.Click += (_, _) => ShowInFolder(view?.Clip?.ClipFile);
        Foot.Camera.Click += (_, _) => Window.OpenCamera(Window.Cameras!, page.Channel!, from: Section.Clips);
        player.Seen = OnSeen;
        player.Failed = () =>
        {
            if (!isOpened)
                return;
            page.Film = Film.Failed;
            Gate();
        };
        player.Ended = Gate;
        timer.Tick += (_, _) => Gate();
        Loaded += (_, _) =>
        {
            if (isLeft || timer.IsEnabled)
                return;
            timer.Start();
            Window.PreviewKeyDown += OnKey;
            Window.IsVisibleChanged += OnWindow;
            Window.SizeChanged += OnSize;
            Arrange();
        };
    }

    public ClipsFoot Foot { get; } = new();
    public bool IsFirst { get; }

    /// <summary>INB-4: how pale what changes a clip is during the 0.9 s.</summary>
    public double Dim { get => (double)GetValue(DimProperty); set => SetValue(DimProperty, value); }

    private MainWindow Window => (MainWindow)System.Windows.Window.GetWindow(this)!;

    /// <summary>INB-2, UI-12: before another screen takes the place.</summary>
    public void Leave()
    {
        Free();
        isLeft = true;
        timer.Stop();
        if (System.Windows.Window.GetWindow(this) is not { } window)
            return;
        window.PreviewKeyDown -= OnKey;
        window.IsVisibleChanged -= OnWindow;
        window.SizeChanged -= OnSize;
    }

    /// <summary>Both files are free, and the place in the clip is kept.</summary>
    private void Free()
    {
        if (isOpened && playing is { } clip && page.Film == Film.Seen)
            memory.Place = (clip, player.At);
        opening++;
        isOpened = false;
        prepared = null;
        page.Film = Film.Opening;
        player.Close();
    }

    public void Show(ScreenState state)
    {
        if (isLeft)
            return;
        this.state = state;
        memory.Speed ??= state.ClipSpeed;
        if (done is var (order, outcome, why))
        {
            done = null;
            page.Finish(order, outcome, why);
        }

        if (!hasAskedNames && ClipPublication.NeedsNames(state))
        {
            hasAskedNames = true;
            _ = Window.Publishing?.LookAsync(); // ACC-2: they come with one of the next states
        }

        Draw();
    }

    private void Draw()
    {
        var focused = FocusManager.GetFocusedElement(Window) as FrameworkElement;
        var isMine = focused is not null && (IsAncestorOf(focused) || Foot.IsAncestorOf(focused));
        var former = view?.Clip;
        var now = page.Look(state);
        for (var i = 0; i < Tabs.Children.Count; i++)
        {
            var (tab, list) = ((Button)Tabs.Children[i], (ClipList)i);
            var count = list switch { ClipList.Waiting => now.Waiting, ClipList.NotReady => now.NotReady, _ => 0 };
            (tab.Content, tab.Tag) = (ClipsPage.Of(list) + (count > 0 ? $" {count}" : ""), list == now.List ? "Now" : null);
            AutomationProperties.SetName(tab, tab.Content + (list == now.List ? ", открыт" : ""));
        }

        Big.Visibility = If(now.Clip is not null);
        Lists.Visibility = If(now.Clip is null);
        if (now.Clip is { } clip)
            Fill(clip);
        else
        {
            if (!now.Groups.Equals(view?.Groups))
                Groups.ItemsSource = now.Groups;
            EmptyPlace.DataContext = now.Empty;
            EmptyPlace.Visibility = If(now.Empty is not null);
        }

        Foot.NoCamera.Text = now.Foot.NoCamera;
        Foot.Decided.ToolTip = now.Foot.Text;
        Foot.Camera.Content = now.Foot.Camera;
        Foot.Decided.Visibility = Foot.Undo.Visibility = If(now.Foot.Text != "");
        Foot.Camera.Visibility = If(now.Foot.Camera != "");
        Foot.No.Visibility = If(now.Clip is { CanDecline: true });
        Foot.Yes.Visibility = If(now.Clip is { HasArrow: true });
        Foot.Return.Visibility = If(now.Clip is { CanReturn: true });
        Foot.Folder.Visibility = If(now.Clip is { CanShowInFolder: true } and { CanMark: false, Mark: Mark.Done });
        Foot.Visibility = If(now.Clip is not null || now.Foot is not { Text: "", Said: "" });
        Say(Foot.Said, now.Foot.Said);
        Say(Foot.Decided, now.Foot.Text);
        view = now;
        if (now.Clip is null ? former is not null || playing is not null : playing != now.Clip.Id || !now.Clip.IsSameFile(former))
        {
            EndDrag();
            Window.Scroll.ScrollToTop();
            OpenClip(now.Clip);
            (now.Clip is null ? Heading : (UIElement)Card).Focus(); // INB-4: not on a button of the next clip
        }
        else if (isMine)
        {
            UpdateLayout();
            if (!focused!.IsVisible)
                (now.Clip is null ? Heading : (UIElement)Card).Focus();
        }

        Gate();
    }

    private static Visibility If(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Fill(BigClip clip)
    {
        if (!clip.Equals(view?.Clip))
        {
            Big.DataContext = clip;
            StateSign.DataContext = clip;
            WhySign.DataContext = new NoteLine(clip.IsDoubt ? Mark.Doubt : Mark.Error, "");
            WhyNot.Visibility = If(clip.Heading != "");
            WhyNot.SetResourceReference(Border.BackgroundProperty, clip.IsDoubt ? "WarnSoft" : "BadSoft");
            Force.Visibility = If(clip.Accept != "");
            Counter.Visibility = If(clip.Count != "");
            FromList.Visibility = If(clip.Count == "");
            StateLine.Visibility = If(!clip.CanMark || clip.Heading == "");
            Former.Visibility = Following.Visibility = If(clip.HasOthers);
            MarksPlace.Visibility = If(clip.CanMark);
            Controls.Visibility = PlayerPlace.Visibility = If(clip.ClipFile is not null);
            Nothing.Text = clip.Nothing;
            ToRight.Background = (Brush)new BrushConverter().ConvertFrom(clip.HasArrow ? "#1A6B3F" : "#7D4A00")!;
            ToRightWords.Text = clip.HasArrow ? clip.Publication is { Goes: true } ? "Принять и в TikTok" : "Принять" : "Только кнопкой";
            AutomationProperties.SetName(Card, $"{clip.Title}. Пробел — пауза" + (clip.CanDecline ? ", стрелка влево — отклонить" : "") + (clip.HasArrow ? $", стрелка вправо — {char.ToLowerInvariant(clip.Yes[0])}{clip.Yes[1..]}" : ""));
            DrawTicks(clip);
            DrawPublication(clip);
        }

        var marks = page.Marks;
        foreach (ToggleButton chip in Marks.Children)
            chip.IsChecked = marks.Contains((ClipMark)Marks.Children.IndexOf(chip));
        Say(Hint, page.Hint);
        WhyNot.SetResourceReference(Border.BorderBrushProperty, page.Hint == "" ? clip.IsDoubt ? "WarnSoft" : "BadSoft" : clip.IsDoubt ? "Warn" : "Bad");
        DrawSpeed();
    }

    private void DrawPublication(BigClip clip)
    {
        Foot.YesWords.Text = clip.Yes;
        AutomationProperties.SetName(Foot.Yes, clip.Yes);
        var now = clip.Publication;
        Publication.Visibility = If(now is not null);
        PublicationSign.DataContext = now;
        PublicationSign.Visibility = If(now is { Mark: not Mark.Nothing });
        Where.Visibility = If(now is { Account: not "" });
        Publish.Visibility = If(now is { CanAsk: true });
        Withdraw.Visibility = If(now is { CanWithdraw: true });
        CameOut.Visibility = DidNot.Visibility = If(now is { Asks: not null });
        InTikTok.Visibility = If(now is { Url: not "" });
        PublicationActs.Visibility = If(now is { CanAsk: true } or { CanWithdraw: true } or { Asks: not null } or { Url: not "" });
    }

    /// <summary>A screen reader is told too.</summary>
    private static void Say(TextBlock place, string words)
    {
        if (place.Text == words)
            return;
        place.Text = words;
        if (words != "")
            UIElementAutomationPeer.CreatePeerForElement(place).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void DrawTicks(BigClip clip)
    {
        Ticks.Children.Clear();
        foreach (var reason in clip.Reasons.Where(r => r.From is not null))
        {
            var tick = new Rectangle { Width = 4, Height = 18 };
            tick.SetResourceReference(Shape.FillProperty, reason.IsDoubt ? "Warn" : "Bad");
            Canvas.SetTop(tick, 1);
            Canvas.SetLeft(tick, (Math.Min(1, reason.From!.Value / clip.Length) * Stage.Width) - 2);
            Ticks.Children.Add(tick);
        }
    }

    private void DrawSpeed()
    {
        var speed = memory.Speed!.Value;
        isFilling = true;
        SpeedList.SelectedIndex = ClipsPage.Speeds.ToList().IndexOf(speed);
        isFilling = false;
        SpeedList.Tag = speed == 1 ? null : "Changed";
        Rate.Visibility = If(speed != 1 && view is not { Clip: { Nothing: not "" } });
        RateWords.Text = ClipsPage.OfSpeed(speed);
        player.Speed = speed;
    }

    /// <summary>INB-2: as high as the window lets it be (--ch of the design).</summary>
    private void Arrange()
    {
        var narrow = Columns.GetIsNarrow(this);
        var scale = (double)FindResource("F14") / Engine.Screens.Frame.Text;
        var height = Math.Clamp(Window.ActualHeight - (narrow ? 278 : 228) - (62 * scale), 230, 620);
        (Card.Height, Stage.Width) = (height, height * 9 / 16);
        Card.Clip = new RectangleGeometry(new(0, 0, Stage.Width, height), 10, 10);
        DockPanel.SetDock(SpeedList, Stage.Width < 185 * scale ? Dock.Bottom : Dock.Right);
        Side.Margin = new(narrow ? 16 : 28, 0, 0, 0);
        Heading.Visibility = If(!narrow || view?.Clip is null);
        if (view?.Clip is { } clip)
            DrawTicks(clip);
    }

    private void OnSize(object sender, SizeChangedEventArgs e) => Dispatcher.BeginInvoke(Arrange, DispatcherPriority.Loaded); // after the window has decided whether it is narrow

    /// <summary>Many times a second: what may be pressed now, and how far the clip is.</summary>
    private void Gate()
    {
        if (isLeft || view is null || System.Windows.Window.GetWindow(this) is not MainWindow window)
            return;
        Dim = page.CanDecide ? 1 : Dimmed;
        Foot.No.Opacity = Foot.Return.Opacity = Foot.Undo.Opacity = Dim;
        if (view.Clip is not { } clip)
            return;
        var top = WhyNot.IsVisible ? Reasons.TranslatePoint(default, window.Scroll).Y : 0;
        page.Watch(top, top + Reasons.ActualHeight, window.IsVisible && WhyNot.IsVisible ? window.Scroll.ViewportHeight : 0);
        Foot.Yes.Opacity = page.CanAccept ? 1 : Dimmed;
        Force.IsEnabled = page.CanAcceptAnyway;
        Publish.IsEnabled = page.CanPublish;
        if (clip.ClipFile is null)
        {
            Over.Visibility = Visibility.Collapsed;
            return;
        }

        var (at, failed) = (isOpened ? Math.Clamp(player.At, 0, clip.Length) : 0, page.Film == Film.Failed);
        var ended = page.Film == Film.Seen && !player.IsPlaying && at >= clip.Length - 0.1;
        Bar.Value = ended ? 1 : at / clip.Length;
        Time.Text = $"{Clock(ended ? clip.Length : at)} / {Clock(clip.Length)}";
        Over.Visibility = If(ended || failed);
        NotPlayed.Visibility = If(failed);
        Pause.SetResourceReference(TagProperty, player.IsPlaying ? "IconPause" : ended ? "IconAgain" : "IconPlay");
        var words = player.IsPlaying ? "Пауза" : ended ? "Ещё раз" : "Играть";
        AutomationProperties.SetName(Pause, words);
        Pause.ToolTip = $"{words}, пробел";

        static string Clock(double s) => $"{(int)s / 60}:{(int)s % 60:00}";
    }

    private async void OpenClip(BigClip? clip, bool play = true)
    {
        playing = clip?.Id;
        isOpened = false; // what the player says from here on is about the former clip
        var mine = ++opening;
        if (clip?.ClipFile is not { } file)
        {
            prepared = null;
            player.Close();
            return;
        }

        player.Pause();
        if (!Window.IsVisible) // opened when it is shown again
            return;
        if (memory.Place?.Clip != clip.Id)
            memory.Place = null;
        var at = memory.Place?.At ?? 0;
        if (prepared != clip.Id && !await IsSameAsync(clip.Id)) // CLIP-3: before it is shown
            return;
        if (isLeft || mine != opening)
            return;
        prepared = null;
        isOpened = true;
        player.Speed = memory.Speed!.Value;
        player.Open(file, at, play: play && at < clip.Length - 0.1);
    }

    private async void OnSeen()
    {
        if (!isOpened)
            return;
        page.Film = Film.Seen;
        memory.Place = null;
        var mine = opening;
        Gate();
        if (page.Next is var (id, file) && id != prepared && await IsSameAsync(id) && !isLeft && mine == opening && page.Next?.Id == id)
        {
            player.Prepare(file);
            prepared = id;
        }
    }

    /// <summary>False: another file, the clip is checked anew and is not shown.</summary>
    private async Task<bool> IsSameAsync(Guid clip)
    {
        if (page.Compare(clip) is not { } order)
            return true;
        var (window, outcome) = (Window, ClipOutcome.NotSaved);
        await Task.Run(() => window.Change(database =>
        {
            outcome = ClipsPage.Do(database, order);
            return new Saved(0, null, "");
        }));
        if (outcome != ClipOutcome.FileChanged)
            return true; // not read: what is wrong the player will say, and nothing is accepted without the comparison
        if (!isLeft)
        {
            page.Finish(order, outcome);
            await window.RefreshAsync();
        }

        return false;
    }

    /// <param name="order">Null: it does not count now.</param>
    private async void Run(ClipOrder? order)
    {
        if (order is null)
        {
            Draw();
            if (Hint.Text != "")
                WhyNot.BringIntoView();
            return;
        }

        var (window, focused) = (Window, FocusManager.GetFocusedElement(Window) as FrameworkElement);
        var wasList = view?.Clip is null;
        var tag = focused?.Tag as string;
        var index = focused is Button button ? Same(tag).IndexOf(button) : -1;
        bool isSaved;
        if (order.Release is { } release)
        {
            var error = await window.Publishing!.ResolveAsync(release, order.Deed == ClipDeed.CameOut);
            done = (order, error is null ? ClipOutcome.Done : ClipOutcome.NotSaved, error);
            isSaved = true;
            await window.SaveAsync(null, _ => new Saved(0, null, "")); // a read that began after the answer, unlike that of RefreshAsync
        }
        else
            isSaved = await window.SaveAsync(null, database =>
            {
                done = (order, ClipsPage.Do(database, order), null);
                return new Saved(0, null, "");
            }) is not null;
        if (isLeft)
            return;
        if (!isSaved)
            page.Finish(order, ClipOutcome.NotSaved);
        Show(window.Last!); // also when the window did not: a button of the mouse is down
        if (wasList && view?.Clip is null && index >= 0)
            FocusSame(tag, index);
        else if (view?.Clip is not null)
            Card.Focus();
    }

    /// <summary>INB-1: the next button like the one just pressed; none: the last one; none at all: the heading.</summary>
    private void FocusSame(string? tag, int index)
    {
        UpdateLayout();
        var same = Same(tag);
        (same.Count > 0 ? same[Math.Min(index, same.Count - 1)] : (UIElement)Heading).Focus();
    }

    private List<Button> Same(string? tag)
    {
        List<Button> found = [];
        if (tag is not null)
            Look(Groups);
        return found;

        void Look(DependencyObject of)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(of); i++)
                if (VisualTreeHelper.GetChild(of, i) is var child && child is Button button)
                {
                    if (button.IsVisible && Equals(button.Tag, tag))
                        found.Add(button);
                }
                else
                    Look(child);
        }
    }

    private async void OnRow(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: string tag, DataContext: ClipLine row } button)
            return;
        button.Focus(); // a click through the screen reader does not move it
        switch (tag)
        {
            case "Watch": Window.OpenClips(view!.List, row.Id); break;
            case "Folder": ShowInFolder(row.ClipFile); break;
            case "Decline": Run(page.Decline(row.Id)); break;
            case "Return": Run(page.Return(row.Id)); break;
            case "Recording": Window.OpenRecording(Section.Clips, row.Recording); break;
            case "Retry" when page.CanDecide:
                var index = Same(tag).IndexOf(button);
                await Window.PressAsync(ScreenAction.Retry, row.Recording);
                if (!isLeft)
                    FocusSame(tag, index);
                break;
        }
    }

    private void OnCheck(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.Focus(); // as in OnRow
        Run(page.Check(((ClipGroup)button.DataContext).Rows[0].Id));
    }

    private void ShowInFolder(string? file)
    {
        if (File.Exists(file)) // otherwise Explorer would open some other folder; the row will say so in a second
            Window.StartExplorer($"/select,\"{file}\"");
    }

    private void Toggle(ClipMark mark)
    {
        page.Toggle(mark);
        Draw();
    }

    private void Step(int by)
    {
        page.Step(by);
        Draw();
    }

    private void OnFormer(object sender, RoutedEventArgs e) => Step(-1);

    private void OnFollowing(object sender, RoutedEventArgs e) => Step(1);

    private void OnToList(object sender, RoutedEventArgs e) => Window.OpenClips(view!.List);

    private void OnNotReady(object sender, RoutedEventArgs e) => Window.OpenClips(ClipList.NotReady);

    private void OnForce(object sender, RoutedEventArgs e) => Run(page.AcceptAnyway());

    private void OnPublish(object sender, RoutedEventArgs e) => Run(page.Publish());

    private void OnWithdraw(object sender, RoutedEventArgs e) => Run(page.Withdraw());

    private void OnCameOut(object sender, RoutedEventArgs e) => Run(page.Resolve(isOut: true));

    private void OnDidNot(object sender, RoutedEventArgs e) => Run(page.Resolve(isOut: false));

    private void OnInTikTok(object sender, RoutedEventArgs e) => Window.StartExplorer($"\"{view!.Clip!.Publication!.Url}\"");

    private void OnMarkPlace(object sender, RoutedEventArgs e) => Window.OpenDonation(page.ChannelOfShown!, Section.Clips);

    private void OnPause(object sender, RoutedEventArgs e) => PlayOrPause();

    private void OnAgain(object sender, RoutedEventArgs e)
    {
        PlayAgain();
        Card.Focus(); // the button goes away
    }

    private void OnShow(object sender, RoutedEventArgs e)
    {
        if (page.Film != Film.Seen)
            return;
        player.Seek(((TimedLine)((FrameworkElement)sender).DataContext).Start!.Value);
        player.Play();
        Gate();
    }

    private void PlayOrPause()
    {
        if (view?.Clip?.ClipFile is null || !isOpened)
            return;
        if (Over.IsVisible)
            PlayAgain();
        else if (player.IsPlaying)
            player.Pause();
        else
            player.Play();
        Gate();
    }

    private void PlayAgain()
    {
        if (page.Film == Film.Failed)
        {
            page.Film = Film.Opening;
            player.Open(view!.Clip!.ClipFile!, 0, play: true);
        }
        else
        {
            player.Seek(0);
            player.Play();
        }

        Gate();
    }

    private void OnSeek(object sender, MouseButtonEventArgs e)
    {
        if (view?.Clip is { } clip && page.Film == Film.Seen)
            player.Seek(Math.Clamp(e.GetPosition(Bar).X / Bar.ActualWidth, 0, 1) * clip.Length);
        Gate();
    }

    /// <summary>INB-2: in the tray the clip stands, its file is free, and it still stands when the window comes back.</summary>
    private void OnWindow(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!Window.IsVisible)
            Free();
        else if (view?.Clip is { } clip)
            OpenClip(clip, play: false);
        Gate();
    }

    private void OnSpeed(object sender, SelectionChangedEventArgs e)
    {
        if (!isFilling && SpeedList.SelectedIndex >= 0)
            SetSpeed(ClipsPage.Speeds[SpeedList.SelectedIndex]);
    }

    private void OnSpeedClosed(object? sender, EventArgs e)
    {
        if (InputManager.Current.MostRecentInputDevice is MouseDevice) // INB-5: the arrows are for the clip again
            Card.Focus();
    }

    private async void SetSpeed(double speed)
    {
        if (speed == memory.Speed)
            return;
        memory.Speed = speed;
        DrawSpeed();
        var window = Window;
        await Task.Run(() => window.Change(database =>
        {
            database.Write(t => CommonSettings.Change(t, database.Clock, s => s with { ClipSpeed = memory.Speed!.Value }));
            return new Saved(0, null, "");
        })); // the newest of several quick presses, whichever is written last; not saved: the next start has the former one
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.IsRepeat) // INB-4: held, it does not press the button of the next clip
            e.Handled = true;
        var place = PlaceOf(e.Key);
        if (Keyboard.Modifiers == ModifierKeys.Control && place == 0x2C) // Z
            Do(() => { if (page.CanUndo) Run(page.Undo(isKey: true)); });
        if (view?.Clip is null || e.Handled || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift) || Window.Sections.IsKeyboardFocusWithin)
            return;
        var isArrow = e.Key is Key.Left or Key.Right or Key.Up or Key.Down;
        if (SpeedList.IsKeyboardFocusWithin && (isArrow || SpeedList.IsDropDownOpen))
            return;
        if (Keyboard.Modifiers == ModifierKeys.Shift)
        {
            if (place is 0x33 or 0x34) // the keys of the comma and of the full stop
                Do(() => SetSpeed(ClipsPage.Faster(memory.Speed!.Value, place == 0x34 ? 1 : -1)));
            return;
        }

        if (e.Key is >= Key.NumPad1 and <= Key.NumPad8)
            Do(() => Toggle((ClipMark)(e.Key - Key.NumPad1)));
        else if (place is >= 2 and <= 9 && !isArrow)
            Do(() => Toggle((ClipMark)(place - 2)));
        else
            switch (e.Key)
            {
                case Key.Left: Do(() => Run(page.Decline())); break;
                case Key.Right: Do(() => Run(page.Right())); break;
                case Key.Up: Do(() => Step(-1)); break;
                case Key.Down: Do(() => Step(1)); break;
                case Key.Space: Do(PlayOrPause); break;
            }

        void Do(Action act)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                act();
        }
    }

    /// <summary>INB-5: a key is known by its place, whatever the layout says it is: the scan code.</summary>
    internal static uint PlaceOf(Key key) => MapVirtualKey((uint)KeyInterop.VirtualKeyFromKey(key), 0);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint kind);

    private void OnCardDown(object sender, MouseButtonEventArgs e)
    {
        Card.Focus();
        Card.CaptureMouse();
        Grab(e.GetPosition(Stage).X);
    }

    private void OnCardMove(object sender, MouseEventArgs e) => Pull(e.GetPosition(Stage).X);

    private void OnCardUp(object sender, MouseButtonEventArgs e) => LetGo(e.GetPosition(Stage).X);

    private void OnCardLost(object sender, MouseEventArgs e) => EndDrag();

    internal void Grab(double x) => (dragFrom, hasMoved) = (x, false);

    internal void Pull(double x)
    {
        if (dragFrom is not { } from || view?.Clip is not { } clip)
            return;
        var by = x - from;
        hasMoved |= Math.Abs(by) > 6;
        if (!hasMoved || !clip.CanDecline)
            return;
        var goes = by > 0 && !clip.HasArrow ? by / 4 : by;
        Card.RenderTransform = new TransformGroup { Children = { new RotateTransform(goes / 40, Card.ActualWidth / 2, Card.ActualHeight / 2), new TranslateTransform(goes, 0) } };
        ToLeft.Opacity = by < -20 ? Math.Min(1, -by / Swipe) : 0;
        ToRight.Opacity = by > 20 && clip.CanMark ? Math.Min(1, by / Swipe) : 0;
    }

    internal void LetGo(double x)
    {
        if (dragFrom is not { } from)
            return;
        var by = x - from;
        EndDrag();
        if (!hasMoved)
            PlayOrPause();
        else if (by < -Swipe)
            Run(page.Decline());
        else if (by > Swipe)
            Run(page.Right());
    }

    /// <summary>Also when the clip has changed under the hand: the rest of the gesture is not about the new one.</summary>
    private void EndDrag()
    {
        dragFrom = null;
        Card.ReleaseMouseCapture();
        Card.RenderTransform = null;
        ToLeft.Opacity = ToRight.Opacity = 0;
    }
}
