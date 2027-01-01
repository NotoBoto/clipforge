using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ClipForge.App;
using ClipForge.App.Screens;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Processes;
using ClipForge.Engine.Tests.Twitch;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>Task 3.18: what no screen shows alone.</summary>
public partial class WindowTests
{
    /// <summary>
    /// The scenario "the first channel → the first clips" of section 10 of SCREENS_SPEC from an empty program, put together as App does it:
    /// Twitch and the steps are invented, the minutes are passed by hand. One pause and one exit on the way, then a stream of a second channel.
    /// </summary>
    [TestMethod]
    public void Acceptance_FromAnEmptyProgramToTheClips() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        PutFrames(bench);
        var twitch = new InventedTwitch { Users = { ["1"] = "channel_one", ["2"] = "channel_two" } };
        foreach (var step in new[] { StepName.Video, StepName.Speech })
            bench.Behaviors[step] = async (job, start, cancel) =>
            {
                if (start == 1 && job.Recording == Bench.First) // the first is closed by the pause, the second by the exit
                    await Task.Delay(Timeout.Infinite, cancel);
                if (step == StepName.Video) // the length comes from the file
                    job.Database.Write(_ => job.Database.Connection.Execute("UPDATE recordings SET length_s = $length WHERE id = $id", ("$length", CameraLength), ("$id", job.Recording)));
                return null;
            };
        var minute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var around = twitch.In(bench.Around, Path.Combine(bench.Folder.Data.Root, "keys")) with { Wait = (_, cancel) => Volatile.Read(ref minute).Task.WaitAsync(cancel) };
        var (sounds, pressed) = (0, 0);
        var (session, window, tray) = Start();

        try
        {
            await PathAsync();
        }
        finally
        {
            await StopAsync();
        }

        async Task PathAsync()
        {
            // Two channels, by the keyboard.
            await Shows("Добавьте первый канал");
            await AddAsync(((OverviewScreen)window.Place.Content).First, "https://www.twitch.tv/channel_one");
            Click(Named("Все каналы"));
            await AddAsync(((ChannelsScreen)window.Place.Content).New, "channel_two");
            pressed = 2; // the name and "Добавить" of the first
            window.Sections.SelectedIndex = 0;
            await Shows("2 канала под наблюдением");

            // The stream is over: it is in the queue by itself.
            twitch.Live["1"] = bench.Folder.Clock.Time;
            await Shows("Сейчас в эфире: channel_one");
            EndStream("1", Bench.First);
            await Shows("Обрабатывается стрим channel_one");
            await FakeStep.Until(() => bench.Count(StepName.Video) == 1, "nothing is downloaded");

            Click(Named("Пауза"));
            await Shows("Пауза: записи не обрабатываются");
            var before = bench.Started.Count;
            for (var i = 0; i < 5; i++)
                await PassAsync();
            Assert.AreEqual((before, StepState.Queued, 0), (bench.Started.Count, bench.Step(StepName.Video).State, bench.Step(StepName.Video).Attempts));
            Click(Named("Снять паузу"));
            await FakeStep.Until(() => bench.Count(StepName.Speech) == 1, "the work does not go on after the pause");

            // The exit in the middle of a step, and the next start.
            await StopAsync();
            (session, window, tray) = Start();
            window.Hide();
            await PassUntil(() => bench.Step(StepName.Selection).State == StepState.WaitsForCamera);

            // One sound; the click on the icon leads to the overview.
            window.Sections.SelectedIndex = 3;
            await window.RefreshAsync();
            await PassUntil(() => tray.Icon.Text == "ClipForge: Отметьте камеру: channel_one");
            for (var i = 0; i < 3; i++)
            {
                await PassAsync();
                await window.RefreshAsync();
            }

            Assert.AreEqual(1, sounds);
            tray.Click();
            Assert.IsTrue(window.IsVisible);
            Assert.IsInstanceOfType<OverviewScreen>(window.Place.Content);
            await PassUntil(() => Maybe("Отметить камеру") is not null);
            Press(Named("Отметить камеру"));

            var camera = (CameraScreen)window.Place.Content;
            await Until(() => camera.Work.IsVisible);
            Draw(camera, 45, 705, 515, 1035);
            pressed++;
            await ReplyAsync("Верно");
            for (var i = 0; i < 7; i++)
                await ReplyAsync("Здесь окошка нет");
            Assert.AreEqual(("Проверьте и сохраните", 12 + 1 - 1), (camera.Heading.Text, pressed)); // 12 + N actions with "Сохранить", the window is on one frame
            await ReplyAsync("Отметить баннеры");
            Draw(camera, 700, 100, 1500, 240);
            await ReplyAsync("Верно, размывать");
            await ReplyAsync("Закончить с баннерами");
            bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9);
            Press(camera.Foot.Keep);
            await Until(() => window.Place.Content is ChannelScreen { Heading.Text: "channel_one" });

            await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "no clips");
            window.Sections.SelectedIndex = 0;
            await PassUntil(() => Row() is { DataContext: OverviewRow { State: "Готово: 2 клипа" } });
            Click(Row()!);
            await Shows("2 клипа");

            // The second channel has a camera of its own to mark: a new affair.
            twitch.Live["2"] = bench.Folder.Clock.Time;
            window.OpenOverview();
            await Shows("Сейчас в эфире: channel_two");
            EndStream("2", Bench.Second);
            await Shows("Отметьте камеру: channel_two");
            Assert.AreEqual(2, sounds);

            // Every stream is one recording, every step was done once: nothing twice after the pause and the exit.
            CollectionAssert.AreEquivalent(new[] { Bench.First, Bench.Second }, bench.Look(d => Queue.Read(d).ConvertAll(r => r.Id)));
            Assert.AreEqual(2L, bench.Look(d => d.Connection.Scalar<long>("SELECT count(*) FROM clips")));
            foreach (var step in bench.Row().Steps)
                Assert.AreEqual((StepState.Done, 1), (step.State, step.Attempts), $"{step.Name}");
            Assert.AreEqual((2, 2, 1), (bench.Count(StepName.Video), bench.Count(StepName.Speech), bench.Count(StepName.Selection)));
        }

        (Session, MainWindow, Tray) Start()
        {
            var open = Session.Open(bench.Folder.Data.Root, around)!;
            Tray? icon = null;
            MainWindow shown = new(new Attention(open.Read, open.Change, () => sounds++, bench.Folder.Clock).Look, Palette.Light)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -5000,
                ShowActivated = false,
                ShowInTaskbar = false,
                CheckKey = open.Twitch.LookAsync,
                Change = open.Change,
                AddChannel = open.AddChannelAsync,
                Do = open.Actions.DoAsync,
                Hand = open.Hand,
                Cameras = open.Cameras,
                Seen = state => icon?.Show(state),
            };
            icon = new Tray(shown.Open, shown.OpenOverview, () => { }, () => open.Paused, action => shown.Press(action));
            shown.Show();
            return (open, shown, icon);
        }

        async Task StopAsync()
        {
            window.MayClose = true;
            window.Close();
            tray.Dispose();
            await session.DisposeAsync();
        }

        async Task AddAsync(AddChannelBlock block, string typed)
        {
            block.Input.Text = typed;
            block.Input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter) { RoutedEvent = UIElement.KeyDownEvent });
            var name = typed.Split('/')[^1];
            await Until(() => window.Place.Content is ChannelScreen { Heading.Text: var heading } && heading == name);
        }

        void EndStream(string user, string recording)
        {
            twitch.Live.TryRemove(user, out var since);
            twitch.Recordings.Enqueue(new(recording, user, since, CameraLength, Stream: $"9{user}"));
        }

        async Task PassAsync()
        {
            bench.Folder.Clock.Time += TimeSpan.FromMinutes(1);
            Interlocked.Exchange(ref minute, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
            await Task.Delay(50);
        }

        async Task PassUntil(Func<bool> condition)
        {
            for (var i = 0; !condition(); i++)
            {
                Assert.IsLessThan(300, i, $"nothing for hours, on the screen: {string.Join("; ", Texts(window.Place).Select(WordsOf))}");
                await PassAsync();
                await window.RefreshAsync();
            }
        }

        Task Shows(string text) => PassUntil(() => Texts(window.Place).Any(t => WordsOf(t) == text));

        Button? Row() => Below(window.Place).OfType<Button>().FirstOrDefault(b => b is { IsVisible: true, DataContext: OverviewRow });

        Button? Maybe(string name)
        {
            window.UpdateLayout();
            return Below(window.Place).OfType<Button>().FirstOrDefault(b => b.IsVisible && (b.DataContext as ActionButton)?.Text == name || b.IsVisible && Equals((b.Content as TextBlock)?.Text ?? b.Content, name));
        }

        Button Named(string name) => Maybe(name) ?? throw new InvalidOperationException(name);

        void Press(Button button)
        {
            pressed++;
            Click(button);
        }

        async Task ReplyAsync(string text)
        {
            bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9);
            await System.Windows.Threading.Dispatcher.Yield();
            Press(Foot((CameraScreen)window.Place.Content, text));
            await System.Windows.Threading.Dispatcher.Yield();
        }
    });

    /// <summary>UI-7: on every one of the six screens Tab comes to everything that can be pressed or typed in, and the focus is seen there.</summary>
    [TestMethod]
    public void Ui7_TabComesToEverything() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
        var state = State() with { Key = OverviewTests.NoKey, Profiles = [ChannelPageTests.Of("primer_studio", Marked + """, "words": {"ладъя": "ладья"}"""), ChannelPageTests.Of("channel_one", id: bench.Channel)] };
        var window = Make(() => state, Palette.Dark, desk: desk);
        window.Show();
        await Until(() => Buttons(window).Any(b => b.DataContext is OverviewRow));
        Walk<OverviewScreen>("overview");
        var row = Buttons(window).First(b => b.DataContext is OverviewRow { State: "Готово: 10 клипов" });
        row.Focus();
        Click(row);
        window.UpdateLayout();
        await Until(() => Keyboard.FocusedElement != row); // WPF looks for a new owner of the focus later
        (Keyboard.FocusedElement as UIElement)?.MoveFocus(new(FocusNavigationDirection.Next));
        Assert.IsTrue(Keyboard.FocusedElement is FrameworkElement { IsVisible: true } next && Below(window).Contains(next));
        Walk<RecordingScreen>("recording");
        window.Sections.SelectedIndex = 2;
        await Until(() => Buttons(window).Any(b => b.DataContext is ChannelRow));
        Walk<ChannelsScreen>("channels");
        window.OpenChannel("primer_studio");
        window.UpdateLayout();
        Walk<ChannelScreen>("channel");
        window.Sections.SelectedIndex = 3;
        await window.RefreshAsync();
        window.UpdateLayout();
        Walk<SettingsScreen>("settings");

        var camera = await OpenCameraAsync(bench, window, desk);
        Draw(camera, 45, 705, 515, 1035);
        window.UpdateLayout();
        Walk<CameraScreen>("camera");
        await AnswerAsync(desk, camera, "Верно");
        for (var i = 0; i < 7; i++)
            await AnswerAsync(desk, camera, "Здесь окошка нет");
        window.UpdateLayout();
        Walk<CameraScreen>("the sum");
        await AnswerAsync(desk, camera, "Отметить баннеры");
        Draw(camera, 700, 100, 1500, 240);
        await Until(() => camera.Banners.Items.Count == 1);
        window.UpdateLayout();
        Walk<CameraScreen>("banners");
        window.MayClose = true;
        window.Close();

        void Walk<T>(string name)
        {
            Assert.IsInstanceOfType<T>(window.Place.Content, name);
            var wanted = Below(window).OfType<FrameworkElement>().Where(e => e is ButtonBase and not RepeatButton or TextBox or Slider or FrameView && e is { IsVisible: true, IsEnabled: true }).ToList();
            HashSet<object> reached = [];
            ((UIElement)window.Sections.ItemContainerGenerator.ContainerFromIndex(window.Sections.SelectedIndex)).Focus();
            while (Keyboard.FocusedElement is FrameworkElement now && reached.Add(now))
            {
                if (now is not ListBoxItem)
                    Assert.AreSame(window.FindResource("Focus"), now.FocusVisualStyle, $"{name}: the focus is not seen on {Said(now)}");
                now.MoveFocus(new(FocusNavigationDirection.Next));
            }

            Assert.AreEqual("", string.Join("; ", wanted.Where(w => !reached.Contains(w)).Select(Said)), $"{name}: Tab does not come there");
            Assert.IsNotEmpty(wanted);
            EverythingHasAName(window, name);
        }

        static string Said(FrameworkElement one) => $"{one.GetType().Name} {one.Name} {(one as ContentControl)?.Content}";
    });

    /// <summary>CAM-7: the tag of one frame does not hide the tag of another one.</summary>
    [TestMethod]
    public void Cam7_TheTagsOfTheFramesAreApart()
    {
        Size tag = new(80, 28), room = new(460, 259);
        var first = FrameView.TagOf(new(167, 24, 192, 34), tag, room, []); // no room above
        Assert.AreEqual(new Rect(new(167, 66), tag), first);
        var second = FrameView.TagOf(new(167, 120, 144, 24), tag, room, [first]); // above there is the first one
        Assert.AreEqual(new Rect(new(167, 152), tag), second);
        Assert.AreEqual(new Rect(new(167, 84), tag), FrameView.TagOf(new(167, 120, 144, 24), tag, room, []));
        Assert.AreEqual(new Rect(new(177, 128), tag), FrameView.TagOf(new(167, 120, 144, 24), tag, room, [new(0, 0, 460, 110), new(0, 160, 460, 50)]));
        Assert.AreEqual(new Rect(new(167, 84), tag), FrameView.TagOf(new(167, 120, 144, 24), tag, room, [new(room)])); // nowhere: as if it were alone

        // Two small banners side by side at the bottom, in the middle and in the corner; a narrow and a wide window.
        foreach (var scale in new[] { 460 / 1920.0, 900 / 1920.0 })
            foreach (var x in new[] { 100, 1780 })
            {
                room = new(1920 * scale, 1080 * scale);
                first = FrameView.TagOf(new(x * scale, 1000 * scale, 60 * scale, 40 * scale), tag, room, []);
                second = FrameView.TagOf(new((x + 60) * scale, 1010 * scale, 60 * scale, 40 * scale), tag, room, [first]);
                Assert.IsTrue(new Rect(room).Contains(second), $"{scale}, {x}: {second} is out of the picture");
                Assert.IsFalse(first.IntersectsWith(second), $"{scale}, {x}: {first} and {second}");
            }
    }
}
