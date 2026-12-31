using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipForge.App;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Pipeline;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>
/// The frame of the window with made-up data, beyond the edge of the screen. Pictures for the comparison with the design:
/// set CLIPFORGE_SHOTS to a folder and run Ui3_….
/// </summary>
[TestClass]
[DoNotParallelize] // the focus and the resources of WPF are one for the process
public class WindowTests
{
    private static ScreenState State(string channel = "primer_studio")
    {
        RecordingItem Item(int n, params (StepName Name, StepState State)[] steps) => new(
            new RecordingRow($"100000000{n}", null, "yes", false,
                [.. steps.Select((s, i) => new StepRow(i, $"100000000{n}", null, s.Name, s.State, 0, 0, 0, null, true, null, false))]),
            n == 1 ? channel : "severny_veter_i_ochen_dlinnoe", DateTimeOffset.UnixEpoch, null, null);
        return new(new RecordingsState([
            Item(1, (StepName.Chat, StepState.Done), (StepName.Speech, StepState.Running)),
            Item(2, (StepName.Chat, StepState.Done), (StepName.Speech, StepState.WaitsForGpu)),
            Item(3, (StepName.Chat, StepState.Done), (StepName.Selection, StepState.WaitsForCamera)),
            Item(4, (StepName.Chat, StepState.Done), (StepName.Speech, StepState.Failed)),
            Item(5, (StepName.Chat, StepState.Done), (StepName.Speech, StepState.Done)),
            Item(6, (StepName.Chat, StepState.Done), (StepName.Speech, StepState.Cancelled))]));
    }

    private static MainWindow Make(Func<ScreenState> read, Palette palette = Palette.Light, double textScale = 1) => new(read, palette, textScale)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -5000,
        ShowActivated = false,
        ShowInTaskbar = false,
    };

    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Ui3_NothingIsCutAtAnySize(int width, int height) => OnWindowThread(async () =>
    {
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                var paused = false;
                var window = Make(() => State() with { Paused = paused }, palette, textScale);
                (window.Width, window.Height) = (width, height);
                window.Show();
                await window.RefreshAsync();
                await Until(() => Texts(window).Any(t => t.Text == "Обрабатывается стрим primer_studio"));
                window.UpdateLayout();

                if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } folder)
                    Shoot(window, Path.Combine(folder, $"overview-{width}x{height}-{textScale * 100:0}-{palette}.png"));

                paused = true;
                await window.RefreshAsync();
                window.UpdateLayout();
                NothingIsCut(window);
                if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                    Shoot(window, Path.Combine(shots, $"overview-paused-{width}x{height}-{textScale * 100:0}-{palette}.png"));

                var narrow = width < 58 * 14 * textScale;
                Assert.AreEqual(narrow ? Dock.Top : Dock.Left, DockPanel.GetDock(window.MenuPlace));
                var side = Texts(window).Single(t => t.Text == "Работа");
                var main = Texts(window).Single(t => t.Text == "Последние записи");
                Assert.AreEqual(narrow, Place(side).Top > Place(main).Bottom, "the right column goes down");
                NothingIsCut(window);

                window.MayClose = true;
                window.Close();

                Rect Place(FrameworkElement of) => of.TransformToAncestor(window.Shell).TransformBounds(new Rect(of.RenderSize));
            }
    });

    /// <summary>SET-6 in the window: nothing is cut, the buttons work.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Set6_TheBlockOfTwitch(int width, int height) => OnWindowThread(async () =>
    {
        const string folder = @"D:\Primer\secrets";
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                KeyState? key = null;
                var asked = new System.Collections.Concurrent.ConcurrentQueue<bool>();
                var window = new MainWindow(() => State() with { Key = key }, palette, textScale)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -5000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Width = width,
                    Height = height,
                    CheckKey = again =>
                    {
                        asked.Enqueue(again);
                        return Task.CompletedTask;
                    },
                };
                window.Show();
                window.Sections.SelectedIndex = 1;
                await Until(() => asked.Count == 1);
                foreach (var (name, now) in new (string, KeyState?)[]
                {
                    ("asking", null),
                    ("works", new(KeyFile.None, KeyCopy.Works, SecretsFolder.There, folder)),
                    ("offline", new(KeyFile.None, KeyCopy.Works, SecretsFolder.There, folder, NoConnection: true)),
                    ("delete", new(KeyFile.Accepted, KeyCopy.Works, SecretsFolder.There, folder)),
                    ("new-offline", new(KeyFile.NotChecked, KeyCopy.None, SecretsFolder.There, folder, NoConnection: true)),
                    ("rejected", new(KeyFile.Rejected, KeyCopy.None, SecretsFolder.There, folder)),
                    ("none", new(KeyFile.None, KeyCopy.None, SecretsFolder.There, folder)),
                    ("no-folder", new(KeyFile.None, KeyCopy.None, SecretsFolder.Missing, folder)),
                })
                {
                    key = now;
                    await window.RefreshAsync();
                    await Until(() => Texts(window).Any(t => t.Text == Engine.Screens.TwitchBlock.From(now).Title));
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                        Shoot(window, Path.Combine(shots, $"twitch-{name}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    NothingIsCut(window);

                    var block = ((App.Screens.SettingsScreen)window.Place.Content).Twitch;
                    Assert.AreEqual(now is { Folder: SecretsFolder.There }, block.OpenFolder.IsEnabled);
                    Assert.IsTrue(block.Again is { IsEnabled: true, IsVisible: true });
                }

                ((App.Screens.SettingsScreen)window.Place.Content).Twitch.Again.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Until(() => asked.Count == 2);
                CollectionAssert.AreEqual(new[] { false, true }, asked.ToArray());
                window.MayClose = true;
                window.Close();
            }
    });

    /// <summary>REC-1 in the window: every state at every size.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Rec1_EveryStateInTheWindow(int width, int height) => OnWindowThread(() =>
    {
        var pages = RecordingPageTests.Rows().Select(r => (r.Name, State: new ScreenState(RecordingPageTests.Going(r.Item), Paused: r.Paused),
                Look: (Func<ScreenState, RecordingPage?>)(s => RecordingPage.Of(s, RecordingPageTests.Id))))
            .Concat(RecordingPageTests.Streams().Select(r => (r.Name, new ScreenState(r.State), (Func<ScreenState, RecordingPage?>)(s => RecordingPage.Of(s, r.State.Streams[^1].Row.Id))))).ToList();
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                var window = Make(() => State(), palette, textScale);
                (window.Width, window.Height) = (width, height);
                window.Show();
                foreach (var (name, state, look) in pages)
                {
                    var screen = new App.Screens.RecordingScreen(look, _ => { });
                    screen.Show(state);
                    window.Place.Content = screen;
                    window.UpdateLayout();
                    NothingIsCut(window);
                    foreach (var box in look(state)!.Boxes)
                        Assert.IsTrue(Texts(screen).Any(t => t.Text == box.Text), name);
                    Assert.IsFalse(Texts(screen).Any(t => t.Text.Contains("ClipForge.Cli")), $"{name}: status has no command for some of them");
                    var numbers = Texts(screen.TapeMarks).Where(t => t.Text != "").OrderBy(Left).ToList();
                    Assert.AreEqual(look(state)!.Tape.Marks.Count > 0, numbers.Exists(t => t.Text == "1"), name);
                    if (name == "done")
                        Assert.HasCount(10, numbers);
                    foreach (var (one, next) in numbers.Zip(numbers.Skip(1)))
                        Assert.IsLessThanOrEqualTo(Left(next), Left(one) + one.ActualWidth, $"{name}: the numbers {one.Text} and {next.Text}");
                    if (state.Recordings.Items.Any(i => i.VideoBytes is not null) && screen.VideoPlace.IsVisible && name is "done" or "off" or "running" or "failed")
                    {
                        Click(screen.Ask);
                        window.UpdateLayout();
                        NothingIsCut(window);
                        if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } folder && palette != Palette.Contrast)
                            Shoot(window, Path.Combine(folder, $"{width}x{height}-{textScale * 100:0}-{palette}", $"ask-{name}.png"));
                        Click(screen.Keep);
                        window.Scroll.ScrollToTop();
                        window.UpdateLayout();
                    }

                    double Left(TextBlock text) => text.TranslatePoint(default, screen.TapeMarks).X;
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots && palette != Palette.Contrast)
                        Shoot(window, Path.Combine(shots, $"{width}x{height}-{textScale * 100:0}-{palette}", $"recording-{name}.png"));
                }

                window.MayClose = true;
                window.Close();
            }

        return Task.CompletedTask;
    });

    /// <summary>The way there and back, REC-6 and no button that does nothing.</summary>
    [TestMethod]
    public void Rec6_ARecordingIsOpenedAndItsClipsToo() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await bench.FillAsync();
        await bench.DoAsync("run");
        List<string> asked = [];
        var window = new MainWindow(() => new(bench.Look(RecordingsState.Read)), Palette.Light)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Explorer = asked.Add,
        };
        window.Show();
        await Until(() => Buttons().Any(b => b.DataContext is OverviewRow));
        Click(Buttons().Single(b => b.DataContext is OverviewRow));
        await Until(() => Texts(window).Any(t => t.Text == "2 клипа"));
        CollectionAssert.AreEqual(new[] { "Смотреть", "Показать в папке", "Почему выбран", "Смотреть", "Показать в папке", "Почему выбран", "Удалить видео" }, Buttons().Select(b => b.Content).ToList());
        Assert.AreEqual(2, Texts(window).Count(t => t.Text == "не проверен")); // SAFE-1
        Assert.AreEqual(1, Texts(window).Count(t => t.Text == "Проверку безопасности клипы не проходили: посмотрите сами, прежде чем выкладывать."));

        var file = RecordingPage.Of(new(bench.Look(RecordingsState.Read)), Bench.First)!.Clips[0].ClipFile!;
        Click(Buttons().First());
        Click(Buttons().Skip(1).First());
        CollectionAssert.AreEqual(new[] { $"\"{file}\"", $"/select,\"{file}\"" }, asked);

        var why = (System.Windows.Controls.Primitives.ToggleButton)Buttons().Skip(2).First();
        why.IsChecked = true;
        await window.RefreshAsync();
        window.UpdateLayout();
        Assert.IsTrue(why.IsVisible && Texts(window).Any(t => t.Text == $"{Imitation.Bait}. Балл 90."), "a refresh does not close it");

        var other = (System.Windows.Controls.Primitives.ToggleButton)Buttons().SkipLast(1).Last();
        other.IsChecked = true;
        File.Delete(file); // the list does not know it yet: nothing is opened instead
        Click(Buttons().First());
        Assert.HasCount(2, asked);
        await window.RefreshAsync();
        window.UpdateLayout();
        Assert.IsTrue(Texts(window).Any(t => t.Text == "Файла нет на диске"));
        Assert.AreEqual(5, Buttons().Count());
        Assert.IsTrue(other.IsVisible && Buttons().Contains(other) && other.IsChecked == true, "the row that did not change is the same");

        var item = (ListBoxItem)window.Sections.ItemContainerGenerator.ContainerFromIndex(0);
        item.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter) { RoutedEvent = UIElement.KeyDownEvent });
        Assert.IsInstanceOfType<App.Screens.OverviewScreen>(window.Place.Content);
        window.MayClose = true;
        window.Close();

        IEnumerable<System.Windows.Controls.Primitives.ButtonBase> Buttons() => Below(window.Place).OfType<System.Windows.Controls.Primitives.ButtonBase>().Where(b => b.IsVisible);
    });

    private static void Click(UIElement button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>REC-4, UI-7, UI-9: the question, the focus, the way back, and only the red button deletes.</summary>
    [TestMethod]
    public void Rec4_TheQuestionBeforeAVideoIsDeleted() => OnWindowThread(() =>
    {
        var item = RecordingPageTests.Item(StepName.Speech, StepState.Running);
        List<DeletionQuestion> deleted = [];
        List<ScreenAction> pressed = [];
        var window = Make(() => State());
        window.Show();
        var screen = new App.Screens.RecordingScreen(s => RecordingPage.Of(s, RecordingPageTests.Id), _ => { }) { DeleteVideo = deleted.Add, Press = pressed.Add };
        window.Place.Content = screen;
        Show(item);
        Assert.IsTrue(screen.Ask.IsVisible && !screen.Question.IsVisible);

        Click(screen.Ask);
        Assert.IsTrue(screen.Question.IsVisible && !screen.Ask.IsVisible);
        Assert.AreSame(screen.Keep, Focused());
        Assert.IsTrue(Texts(screen).Any(t => t.Text == "Удалить видео, 10,9 ГБ"));
        Press(Key.Escape);
        Assert.AreSame(screen.Ask, Focused());
        Assert.IsFalse(screen.Question.IsVisible);
        Click(screen.Ask);
        Click(screen.Keep);
        Assert.AreSame(screen.Ask, Focused());
        Assert.IsEmpty(deleted);

        // Another step with the same consequences leaves the question alone, other consequences ask anew.
        Click(screen.Ask);
        screen.Delete.Focus();
        Show(RecordingPageTests.Item(StepName.Selection, StepState.Running));
        Assert.AreSame(screen.Delete, Focused());
        Show(RecordingPageTests.Item(StepName.Selection, StepState.Failed));
        Assert.IsTrue(screen.Question.IsVisible && Texts(screen).Any(t => t.Text.Contains(" Обработка этой записи прекратится.")));
        Assert.AreSame(screen.Keep, Focused());
        Assert.IsEmpty(deleted);

        Click(screen.Delete);
        Assert.AreEqual((RecordingPageTests.Id, "10,9 ГБ"), (deleted.Single().Recording, deleted[0].Size));
        Assert.Contains(" Обработка этой записи прекратится.", deleted[0].Text);
        Show(RecordingPageTests.With(RecordingPageTests.Item(StepName.Selection, StepState.Cancelled), r => r with { VideoDeleted = true }) with { VideoBytes = null });
        Assert.IsFalse(screen.VideoPlace.IsVisible);
        Assert.AreSame(screen.Heading, Focused()); // the button is gone

        // A box that is drawn anew keeps the focus on the same button.
        Show(RecordingPageTests.Item(StepName.Selection, StepState.WaitsForGpu, "занято 6246 МиБ, нужно не больше 4000; 60 °C, нужно не больше 78"));
        Button(ScreenAction.DoNotProcess).Focus();
        Show(RecordingPageTests.Item(StepName.Selection, StepState.WaitsForGpu, "занято 7000 МиБ, нужно не больше 4000; 60 °C, нужно не больше 78"));
        Assert.AreSame(Button(ScreenAction.DoNotProcess), Focused());
        Click(Button(ScreenAction.DoNotProcess));
        Show(RecordingPageTests.Item(StepName.Selection, StepState.Failed, "программа зависла и закрыта", 3));
        Click(Button(ScreenAction.Retry));
        Show(RecordingPageTests.Item(StepName.Speech, StepState.Running));
        Click(Button(ScreenAction.DoNotProcess)); // no box: it stands alone
        CollectionAssert.AreEqual(new[] { ScreenAction.DoNotProcess, ScreenAction.Retry, ScreenAction.DoNotProcess }, pressed);
        Assert.HasCount(1, deleted);

        window.MayClose = true;
        window.Close();
        return Task.CompletedTask;

        void Show(RecordingItem now)
        {
            screen.Show(new(RecordingPageTests.Going(now)));
            window.UpdateLayout();
        }

        Button Button(ScreenAction action) => Below(screen).OfType<Button>().Single(b => b.IsVisible && b.DataContext is ActionButton a && a.Action == action);
        IInputElement? Focused() => FocusManager.GetFocusedElement(window);
        void Press(Key key) => screen.Keep.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, key) { RoutedEvent = UIElement.KeyDownEvent });
    });

    /// <summary>The buttons of the window with a real session and imitations of the steps: pause, cancel, return, delete.</summary>
    [TestMethod]
    public void Win2_TheButtonsOfTheWindowWork() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await bench.FillAsync();
        bench.Behaviors[StepName.Speech] = async (_, start, cancel) =>
        {
            if (start < 3)
                await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        List<string> explored = [];
        var fail = false;
        var window = new MainWindow(session.Read, Palette.Light)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Do = (action, recording) => fail ? Task.FromResult<string?>("не вышло") : session.Actions.DoAsync(action, recording),
            DeleteVideo = session.Actions.DeleteVideoAsync,
            Data = bench.Folder.Data.Root,
            Explorer = explored.Add,
        };
        window.Show();
        await Until(() => Shows("Обрабатывается стрим channel_one"));
        Click(Named("Пауза"));
        await Until(() => Shows("Пауза: записи не обрабатываются"));
        Assert.IsTrue(bench.Step(StepName.Speech) is { State: StepState.Queued, Attempts: 0 });

        Click(Below(window.Place).OfType<Button>().Single(b => b.DataContext is OverviewRow));
        await Until(() => Shows("Пока она включена, записи не обрабатываются."));
        fail = true;
        Click(Named("Снять паузу"));
        await Until(() => window.NoticePlace.IsVisible && window.Notice.Text == "не вышло");
        fail = false;
        Click(Named("Снять паузу"));
        await Until(() => !window.NoticePlace.IsVisible && !Shows("Пауза"));
        await Until(() => bench.Step(StepName.Speech).State == StepState.Running);
        Click(Named("Не обрабатывать эту запись"));
        await Until(() => Shows("Вы отменили обработку"));
        Click(Named("Вернуть в очередь"));
        await Until(() => Shows("2 клипа"));
        window.Press(ScreenAction.OpenData);
        CollectionAssert.AreEqual(new[] { $"\"{bench.Folder.Data.Root}\"" }, explored);

        var video = bench.Folder.Data.Video(Bench.First);
        Click(Named("Удалить видео"));
        await window.RefreshAsync();
        Assert.IsTrue(File.Exists(video));
        Click(((App.Screens.RecordingScreen)window.Place.Content).Delete);
        await Until(() => Shows("Видео записи удалено."));
        Assert.IsFalse(File.Exists(video));

        // NOTE-8: the menu of the tray.
        var asked = new List<ScreenAction>();
        using (var tray = new Tray(() => true, () => { }, () => session.Paused, asked.Add))
            foreach (var word in new[] { "Пауза", "Снять паузу" })
            {
                tray.Menu.Show(-5000, -5000);
                Assert.AreEqual($"Открыть ClipForge, {word}, Выйти: обработка остановится", string.Join(", ", tray.Menu.Items.Cast<System.Windows.Forms.ToolStripItem>().Select(i => i.Text)));
                tray.Menu.Items[1].PerformClick();
                tray.Menu.Close();
                await session.Actions.DoAsync(asked[^1]);
            }

        CollectionAssert.AreEqual(new[] { ScreenAction.Pause, ScreenAction.Resume }, asked);
        window.MayClose = true;
        window.Close();

        Button Named(string name)
        {
            window.UpdateLayout();
            return Below(window.Place).OfType<Button>().Single(b => b.IsVisible && Equals(b.DataContext is ActionButton a ? a.Text : b.Content, name));
        }

        bool Shows(string text)
        {
            window.UpdateLayout();
            return Texts(window).Any(t => t.Text == text);
        }
    });

    [TestMethod]
    public void Ui4_OnlyWhatIsWrittenIsInTheMenu() => OnWindowThread(() =>
    {
        var window = Make(() => State());
        window.Show();
        window.UpdateLayout();
        CollectionAssert.AreEqual(new[] { "Обзор", "Настройки" }, window.Sections.Items.Cast<App.MenuItem>().Select(i => i.Name).ToList());
        window.MayClose = true;
        window.Close();
        return Task.CompletedTask;
    });

    [TestMethod]
    public void Ui5_TheCrossAndMinimizeOnlyHide() => OnWindowThread(() =>
    {
        var window = Make(() => State());
        window.ShowActivated = true;
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        window.Close();
        Assert.IsTrue(!closed && !window.IsVisible);
        window.Open();
        Assert.IsTrue(window.IsVisible);
        window.WindowState = WindowState.Minimized;
        Assert.IsFalse(window.IsVisible);
        window.Open();
        Assert.IsTrue(window is { IsVisible: true, WindowState: WindowState.Normal });
        window.WindowState = WindowState.Maximized;
        window.WindowState = WindowState.Minimized;
        window.Open();
        Assert.IsTrue(window is { IsVisible: true, WindowState: WindowState.Maximized });
        window.MayClose = true;
        window.Close();
        Assert.IsTrue(closed);
        return Task.CompletedTask;
    });

    [TestMethod]
    public void Ui5_ASecondStartBringsTheWindowBack() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        var data = bench.Folder.Data.Root;
        await using var session = Session.Open(data, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        var window = Make(session.Read);
        window.ShowActivated = true; // as in the application: WPF shows a maximized window only so
        window.Open();
        window.OpenFor(session);
        foreach (var (how, state) in new (Action, WindowState)[]
        {
            (() => { }, WindowState.Normal),
            (window.Close, WindowState.Normal),
            (() => window.WindowState = WindowState.Minimized, WindowState.Normal),
            (() => window.WindowState = WindowState.Maximized, WindowState.Maximized),
            (window.Close, WindowState.Maximized),
        })
        {
            how();
            Assert.IsNull(await Task.Run(() => Session.Open(data, patience: TimeSpan.FromSeconds(30))));
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual(state, window.WindowState);
        }

        window.MayClose = true; // the exit has begun: no window, no crash, and the second start is told
        window.Close();
        var late = await Task.Run(() => Assert.ThrowsExactly<RefusedException>(() => { _ = Session.Open(data, patience: TimeSpan.FromMilliseconds(300)); }));
        Assert.AreEqual(Session.AlreadyOpen, late.Message);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.IsFalse(window.IsVisible);
    });

    [TestMethod]
    public void Ui2_InHighContrastEveryTextIsOnItsOwnPair() => OnWindowThread(() =>
    {
        var window = Make(() => State(), Palette.Contrast);
        window.Show();
        window.UpdateLayout();
        // Only inside these pairs does Windows promise that the text is seen.
        var pairs = new[] { (SystemColors.WindowBrush, SystemColors.WindowTextBrush), (SystemColors.HighlightBrush, SystemColors.HighlightTextBrush) };
        foreach (var (on, what, _) in ThemeTests.Pairs())
        {
            var (back, text) = ((SolidColorBrush)window.FindResource(on), (SolidColorBrush)window.FindResource(what));
            Assert.IsTrue(pairs.Contains((back, text)) || pairs.Contains((text, back)), $"{what} on {on}");
        }

        var item = (ListBoxItem)window.Sections.ItemContainerGenerator.ContainerFromIndex(0);
        var hover = item.Template.Triggers.OfType<Trigger>().Single(t => t.Property == UIElement.IsMouseOverProperty).Setters.OfType<Setter>()
            .ToDictionary(s => s.Property.Name, s => ((DynamicResourceExtension)s.Value).ResourceKey);
        Assert.AreEqual(("Hover", "OnHover"), (hover["Background"], hover["Foreground"]));
        window.MayClose = true;
        window.Close();
        return Task.CompletedTask;
    });

    [TestMethod]
    public void Ui10_AnErrorAtTheStartIsInTheLogAndNotOnTheScreen()
    {
        using var folder = new TestFolder();
        var words = App.App.Words(new UnauthorizedAccessException("secret"), folder.Data.Root);
        Assert.StartsWith("ClipForge не открылся: ошибка программы.", words);
        Assert.DoesNotContain("UnauthorizedAccessException", words);
        var log = File.ReadAllText(Directory.GetFiles(folder.Data.Logs).Single());
        Assert.Contains("the start: UnauthorizedAccessException", log);
        Assert.DoesNotContain("secret", log); // LOG-2
        Assert.EndsWith("Подробности — в техническом журнале, папка logs.", words);
    }

    [TestMethod]
    public void Ui10_ALogThatCannotBeWrittenIsNotPromised()
    {
        using var folder = new TestFolder();
        File.WriteAllText(folder.Data.Logs, ""); // a file in place of the folder: no log can be made
        var words = App.App.Words(new UnauthorizedAccessException(), folder.Data.Root);
        Assert.EndsWith("возможно, она закрыта для записи или на диске нет места.", words);
    }

    [TestMethod]
    public void Ui7_NothingIsRedrawnWhileThePersonTypes() => OnWindowThread(async () =>
    {
        var channel = "first";
        var slow = new ManualResetEventSlim(true);
        var window = Make(() =>
        {
            var state = State(channel);
            slow.Wait();
            return state;
        });
        window.Show();
        await Until(() => Shows("first"));
        var field = new TextBox();
        var other = new Button();
        ((StackPanel)((UserControl)window.Place.Content).Content).Children.Add(field);
        ((StackPanel)((UserControl)window.Place.Content).Content).Children.Add(other);

        slow.Reset(); // began to type while the state was being read
        channel = "second";
        var reading = window.RefreshAsync();
        FocusManager.SetFocusedElement(window, field);
        slow.Set();
        await reading;
        Assert.IsTrue(Shows("first"));
        channel = "third";
        await window.RefreshAsync();
        Assert.IsTrue(Shows("first"));

        // Another screen is filled at once: the mouse button that chose it is still down, a field may still have the focus.
        window.Sections.SelectedIndex = -1;
        window.Sections.SelectedIndex = 0;
        Assert.IsTrue(Shows("second"));

        FocusManager.SetFocusedElement(window, other);
        await Until(() => Shows("third")); // the timer of the window itself
        window.MayClose = true;
        window.Close();

        bool Shows(string name)
        {
            window.UpdateLayout();
            return Texts(window).Any(t => t.Text == $"Обрабатывается стрим {name}");
        }
    });

    private static void NothingIsCut(MainWindow window)
    {
        foreach (var text in Texts(window).Where(t => t.Text != ""))
        {
            Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, text.TransformToAncestor(window.Shell).TransformBounds(new Rect(text.RenderSize)).Right, text.Text);
            Assert.IsNull(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(text), $"cut: {text.Text}");
        }
    }

    private static IEnumerable<TextBlock> Texts(DependencyObject of) => Below(of).OfType<TextBlock>().Where(t => t.IsVisible);

    private static IEnumerable<DependencyObject> Below(DependencyObject of)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(of); i++)
        {
            var child = VisualTreeHelper.GetChild(of, i);
            yield return child;
            foreach (var below in Below(child))
                yield return below;
        }
    }

    private static void Shoot(MainWindow window, string path)
    {
        var picture = new RenderTargetBitmap((int)window.Shell.ActualWidth, (int)window.Shell.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var back = new DrawingVisual();
        using (var canvas = back.RenderOpen())
            canvas.DrawRectangle(window.Background, null, new Rect(window.Shell.RenderSize));
        picture.Render(back);
        picture.Render(window.Shell);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(picture) } };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        png.Save(file);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.IsLessThan(600, i, "waited for 30 seconds");
            await Task.Delay(50);
        }
    }

    private static void OnWindowThread(Func<Task> test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await test();
                }
                catch (Exception e)
                {
                    error = e;
                }
                finally
                {
                    dispatcher.InvokeShutdown();
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }
}
