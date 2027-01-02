using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ClipForge.App;
using ClipForge.App.Screens;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Publishing;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>The screen «Клипы» in the window, with a drawn picture instead of the player of Windows.</summary>
public partial class WindowTests
{
    private sealed class DrawnPlayer : ClipPlayer
    {
        public DrawnPlayer()
        {
            Background = new SolidColorBrush(Color.FromRgb(0x4B, 0x64, 0x78));
            Children.Add(new Ellipse { Fill = Brushes.BurlyWood, Width = 110, Height = 110 });
        }

        public string? File { get; private set; }
        public string? Ready { get; private set; }
        public double Now { get; set; }
        public double Rate { get; private set; }
        public bool Fails { get; set; }

        /// <summary>The picture comes only with <see cref="Picture"/>.</summary>
        public bool IsSlow { get; set; }
        public override double At => Now;
        public override double Speed { set => Rate = value; }

        public override void Open(string file, double at, bool play)
        {
            (File, Now, IsPlaying, Ready) = (file, at, play && !Fails, null);
            if (!IsSlow)
                Dispatcher.BeginInvoke(() => (Fails ? Failed : Seen)());
        }

        public void Picture() => Seen();

        public override void Prepare(string file) => Ready = file;
        public override void Play() => IsPlaying = true;
        public override void Pause() => IsPlaying = false;
        public override void Seek(double at) => Now = at;
        public override void Close() => (File, Ready, IsPlaying) = (null, null, false);

        public void End(double at)
        {
            (Now, IsPlaying) = (at, false);
            Ended();
        }
    }

    private static MainWindow MakeClips(Func<ScreenState> read, ManualTime clock, DrawnPlayer player, Palette palette = Palette.Light, double textScale = 1,
        Func<Func<Database, Saved>, Saved?>? change = null, Action<string>? explorer = null, PublishDesk? publishing = null) => new(read, palette, textScale)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Clock = clock,
            Player = () => player,
            Change = change ?? (_ => null),
            Explorer = explorer ?? (_ => { }),
            Publishing = publishing,
        };

    /// <summary>UI-3, UI-7; with CLIPFORGE_SHOTS these are the pictures for the comparison with the design.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Inb_TheScreenOfClipsAtAnySize(int width, int height) => OnWindowThread(async () =>
    {
        var (full, jammed) = (ClipsPageTests.Full(), ClipsPageTests.Full(isJammed: true));
        var tiktok = ClipsPageTests.Published(full);
        var hint = ClipsPageTests.Change(full, 1, c => c with { Verdict = c.Verdict! with { Notes = [new(CheckPart.Speech, FindingCategory.Threat, FindingKind.Note, 12, Phrase: "ну ты у меня ещё дождёшься")] } });
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                var state = full;
                var (clock, player) = (new ManualTime(), new DrawnPlayer());
                var window = MakeClips(() => state, clock, player, palette, textScale);
                (window.Width, window.Height) = (width, height);
                window.Show();
                await window.RefreshAsync();
                await Until(() => window.Last is not null);
                foreach (var (name, now, list, clip, opened) in new (string, ScreenState, ClipList, int?, bool)[]
                {
                    ("good", full, ClipList.Waiting, 1, false), ("hint", hint, ClipList.Waiting, 1, false), ("music-donations", full, ClipList.Waiting, 5, false), ("doubt-speech", full, ClipList.Waiting, 7, false),
                    ("refused-danger", full, ClipList.Waiting, 8, false), ("no-file", full, ClipList.Waiting, 9, false), ("not-ready", full, ClipList.NotReady, null, false),
                    ("not-ready-errors", jammed, ClipList.NotReady, null, false), ("accepted", full, ClipList.Accepted, null, false), ("declined", full, ClipList.Declined, null, false),
                    ("tiktok-goes", tiktok, ClipList.Waiting, 1, false), ("tiktok-goes-doubt", tiktok, ClipList.Waiting, 3, false), ("tiktok-nowhere", tiktok, ClipList.Waiting, 5, false),
                    ("tiktok-queue", tiktok, ClipList.Accepted, 15, true), ("tiktok-unclear", tiktok, ClipList.Accepted, 21, true), ("tiktok-out", tiktok, ClipList.Accepted, 22, true),
                    ("tiktok-not-out", tiktok, ClipList.Accepted, 23, true), ("tiktok-accepted", tiktok, ClipList.Accepted, null, false),
                    ("opened-from-list", full, ClipList.Accepted, 15, true), ("empty-first", ClipsPageTests.State(), ClipList.Waiting, null, false),
                })
                {
                    state = now;
                    await window.RefreshAsync();
                    window.OpenClips(list, opened ? ClipsPageTests.Id(clip!.Value) : null);
                    var screen = (ClipsScreen)window.Place.Content;
                    for (var i = 0; !opened && clip is { } n && i < 9 && !Texts(window).Any(t => t.Text == now.Recordings.Items.SelectMany(r => r.Clips).Single(c => c.Id == ClipsPageTests.Id(n)).Caption); i++)
                    {
                        Click(screen.Following);
                        window.UpdateLayout();
                    }

                    await Until(() => player.File is not null || clip is null or 9);
                    player.Now = 12;
                    for (var i = 0; clip is not null && i < 3; i++) // the picture, then the time to read, as the timer of the screen sees it
                    {
                        await Task.Delay(100);
                        clock.Add(TimeSpan.FromSeconds(2));
                    }

                    await Task.Delay(clip is null ? 1 : 100);
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } folder)
                        Shoot(window, System.IO.Path.Combine(folder, $"clips-{name}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    NothingIsCut(window);
                    if (palette == Palette.Light && textScale == 1)
                        EverythingHasAName(window, name);
                    foreach (var button in Buttons(window))
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, button.TransformToAncestor(window.Shell).TransformBounds(new Rect(button.RenderSize)).Right, $"{name}: {button.Content}");
                    if (name == "refused-danger" && width > 560)
                        Assert.IsTrue(screen.Force.IsEnabled, $"{name} {textScale}");
                }

                Assert.AreEqual("", window.Sections.Items.Cast<App.MenuItem>().ElementAt(1).Count);
                window.MayClose = true;
                window.Close();
            }
    });

    /// <summary>INB-2…INB-7 with a real base: the keys, the buttons, the swipe, the speed.</summary>
    [TestMethod]
    public void Inb5_TheKeysDecide() => OnWindowThread(async () =>
    {
        using var folder = new TestFolder();
        var ids = FillClips(folder);
        ScreenState Read()
        {
            using var database = Database.OpenToRead(folder.Data, folder.Clock)!;
            return new ScreenState(RecordingsState.Read(database)) { ClipSpeed = CommonSettings.Read(database.Connection).ClipSpeed };
        }

        ClipState Of(int n) => Read().Recordings.Items.Single().Clips.Single(c => c.Id == ids[n]).Stored!.State;
        var (clock, player) = (new ManualTime(), new DrawnPlayer());
        List<string> explorer = [];
        var window = MakeClips(Read, clock, player, explorer: explorer.Add, change: what =>
        {
            using var database = Database.Open(folder.Data, folder.Clock);
            return what(database);
        });
        window.Show();
        await window.RefreshAsync();
        await Until(() => window.Last is not null);
        window.Sections.SelectedIndex = 1;
        var screen = (ClipsScreen)window.Place.Content;
        await Until(() => player.File == folder.Data.Clip(ids[0]) && player.Ready == folder.Data.Clip(ids[1])); // the next one is ready
        Assert.AreEqual(("3", "Клипы, ждут вас: 3"), window.Sections.SelectedItem is App.MenuItem item ? (item.Count, item.Aloud) : default);
        Assert.IsTrue(player.IsPlaying && screen.Card.IsFocused | FocusManager.GetFocusedElement(window) == screen.Card);

        Press(Key.Right); // 0.9 s have not passed
        await Task.Delay(100);
        Assert.AreEqual(ClipState.Waiting, Of(0));
        clock.Add(ClipsPage.Hold);
        Press(Key.D5);
        Press(Key.NumPad1);
        Assert.IsTrue(((ToggleButton)screen.Marks.Children[0]).IsChecked == true && ((ToggleButton)screen.Marks.Children[4]).IsChecked == true);
        screen.Marks.Children[0].Focus();
        Press(Key.Space); // the pause even on a mark
        Assert.IsTrue(!player.IsPlaying && ((ToggleButton)screen.Marks.Children[0]).IsChecked == true);
        Press(Key.Space);

        // The speed: by the place of the key, in the Russian layout too.
        Hold(0xA0, () =>
        {
            Press(Key.OemPeriod);
            Press(Key.OemPeriod);
            Press(Key.OemComma);
        });
        Assert.AreEqual((1.25, "×1,25", "Changed"), (player.Rate, screen.RateWords.Text, screen.SpeedList.Tag));
        var layout = GetKeyboardLayout(0);
        if (LoadKeyboardLayout("00000419", 1) != 0)
        {
            Assert.AreEqual((0x2Cu, 0x33u, 0x34u, 2u), (ClipsScreen.PlaceOf(Key.Z), ClipsScreen.PlaceOf(Key.OemComma), ClipsScreen.PlaceOf(Key.OemPeriod), ClipsScreen.PlaceOf(Key.D1)));
            _ = ActivateKeyboardLayout(layout, 0);
        }

        screen.SpeedList.Focus();
        if (screen.SpeedList.IsKeyboardFocusWithin) // a window of a test may not get the keyboard
        {
            Press(Key.Right);
            await Task.Delay(50);
            Assert.AreEqual(ClipState.Waiting, Of(0));
        }

        screen.Card.Focus();
        Press(Key.Left, isRepeat: true);
        await Task.Delay(50);
        Assert.AreEqual(ClipState.Waiting, Of(0));
        Press(Key.Left);
        Press(Key.Left);
        await Until(() => player.File == folder.Data.Clip(ids[1]));
        Assert.AreEqual((ClipState.Declined, ClipState.Waiting), (Of(0), Of(1)));
        Assert.AreEqual(("Отклонён: клип 0", "Отметить камеру можно будет на следующей записи.", 1.25), (screen.Foot.Decided.Text, screen.Foot.NoCamera.Text, player.Rate));
        Hold(0xA2, () => Press(Key.Z)); // at once
        await Until(() => player.File == folder.Data.Clip(ids[0]) && Of(0) == ClipState.Waiting);
        Assert.IsTrue(((ToggleButton)screen.Marks.Children[4]).IsChecked == true);

        // The button; then the arrow down.
        await Task.Delay(50);
        clock.Add(ClipsPage.Hold);
        await Task.Delay(100);
        Assert.AreEqual(1, screen.Foot.Yes.Opacity);
        Click(screen.Foot.Yes);
        await Until(() => Of(0) == ClipState.Accepted && player.File == folder.Data.Clip(ids[1]));
        Press(Key.Down);
        await Until(() => player.File == folder.Data.Clip(ids[2]));
        Assert.IsTrue(screen.Reasons.IsVisible);
        clock.Add(ClipsPage.Hold);
        await Task.Delay(100);
        Press(Key.Right);
        await Until(() => screen.Hint.Text == "Стрелка вправо этот клип не принимает. Принять можно кнопкой ниже.");
        Assert.IsFalse(screen.Force.IsEnabled);
        clock.Add(ClipsPage.Reading);
        await Until(() => screen.Force.IsEnabled);

        // Another screen and back: the same place. The tray: the pause stays.
        player.Now = 7;
        window.Sections.SelectedIndex = 0;
        Assert.IsNull(player.File);
        Back(window);
        await Until(() => player.File == folder.Data.Clip(ids[2]) && player.Now == 7);
        screen = (ClipsScreen)window.Place.Content;
        Assert.IsTrue(player.IsPlaying && !screen.Force.IsEnabled);
        window.Hide();
        Assert.IsNull(player.File); // and another program may replace it
        window.Show();
        await Until(() => player.File == folder.Data.Clip(ids[2]));
        Assert.AreEqual((false, 7.0), (player.IsPlaying, player.Now));
        await Task.Delay(50);
        player.End(30);
        Assert.IsTrue(screen.Over.IsVisible && !screen.NotPlayed.IsVisible);
        Click(screen.Again);
        Assert.IsTrue(player.IsPlaying && player.Now == 0);

        // It does not play: nothing to accept; "once more" helps.
        player.Fails = true;
        Press(Key.Up);
        await Until(() => screen.NotPlayed.IsVisible);
        clock.Add(ClipsPage.Hold);
        Press(Key.Right);
        await Task.Delay(100);
        Assert.AreEqual(ClipState.Waiting, Of(1));
        player.Fails = false;
        Click(screen.Again);
        await Task.Delay(100);
        Assert.IsFalse(screen.Over.IsVisible);

        // Another file under the same name.
        File.WriteAllText(folder.Data.Clip(ids[1]), "другой");
        Press(Key.Right);
        await Until(() => screen.Foot.Said.Text.StartsWith("Файл клипа изменился") && player.File == folder.Data.Clip(ids[2]));
        Assert.AreEqual(ClipState.Checking, Of(1));

        // The list of the accepted: the folder, the clip, «Вернуть» and the focus.
        window.OpenClips(ClipList.Accepted);
        window.UpdateLayout();
        Click(Buttons(window).Single(b => b.Content is "Показать в папке"));
        Assert.AreEqual($"/select,\"{folder.Data.Clip(ids[0])}\"", explorer.Single());
        clock.Add(ClipsPage.Hold);
        Click(Buttons(window).Single(b => b.Content is "Вернуть"));
        await Until(() => Of(0) == ClipState.Checking && Texts(window).Any(t => t.Text == "Вы ещё не приняли ни одного клипа."));
        Assert.AreEqual(1.25, Read().ClipSpeed); // for the next start
        window.MayClose = true;
        window.Close();

        void Press(Key key, bool isRepeat = false) => PressIn(window, key, isRepeat);

        static void Hold(byte key, Action act)
        {
            var keys = new byte[256];
            keys[key] = 0x80;
            Assert.IsTrue(SetKeyboardState(keys));
            act();
            Assert.IsTrue(SetKeyboardState(new byte[256]));
        }
    });

    /// <summary>UPD-1, INB-4 with a real base: «Проверить клипы» after the 0.9 s, once. INB-2: «Показать с…» of a note.</summary>
    [TestMethod]
    public void Upd1_TheOldClipsAreChecked() => OnWindowThread(async () =>
    {
        using var folder = new TestFolder();
        var ids = FillClips(folder);
        void Base(Action<Database> act)
        {
            using var database = Database.Open(folder.Data, folder.Clock);
            act(database);
        }

        ScreenState Read()
        {
            using var database = Database.OpenToRead(folder.Data, folder.Clock)!;
            return new ScreenState(RecordingsState.Read(database));
        }

        string Of() => string.Join(' ', Read().Recordings.Items.SelectMany(i => i.Clips).Select(c => c.Stored!.State));
        Base(d =>
        {
            Engine.Channels.Channel.AddRecording(d, "channel_one", "1000000002");
            d.Connection.Execute(
                """
                CREATE TEMP TABLE one AS SELECT * FROM candidates LIMIT 1;
                UPDATE one SET id = NULL, recording_id = '1000000002';
                INSERT INTO candidates SELECT * FROM one;
                DROP TABLE one;
                CREATE TEMP TABLE one AS SELECT * FROM clips WHERE id = $first;
                UPDATE one SET candidate_id = (SELECT max(id) FROM candidates), id = $id, recording_id = '1000000002';
                INSERT INTO clips SELECT * FROM one;
                DROP TABLE one;
                UPDATE clips SET state = 'Unchecked', safety = 'not_checked';
                """, ("$first", ids[0].ToString()), ("$id", Guid.NewGuid().ToString()));
        });
        var (clock, player, asked) = (new ManualTime(), new DrawnPlayer(), 0);
        var window = MakeClips(Read, clock, player, change: what =>
        {
            asked++;
            using var database = Database.Open(folder.Data, folder.Clock);
            return what(database);
        });
        window.Show();
        await window.RefreshAsync();
        await Until(() => window.Last is not null);
        window.Sections.SelectedIndex = 1; // nobody waits: «Не готовы» at once
        window.UpdateLayout();
        var screen = (ClipsScreen)window.Place.Content;
        var check = Buttons(window).Single(b => b.Content is "Проверить клипы: 3");
        await Until(() => check.Opacity < 1);
        Click(check);
        await Task.Delay(100);
        Assert.AreEqual(("Unchecked Unchecked Unchecked Unchecked", 0), (Of(), asked));
        clock.Add(ClipsPage.Hold);
        await Until(() => check.Opacity == 1);
        Click(check);
        Click(check);
        await Until(() => Of() == "Checking Checking Checking Unchecked" && Texts(window).Any(t => t.Text == "Программа доделает сама"));
        Assert.AreEqual(1, asked);
        var other = Buttons(window).Single(b => b.Content is string words && words.StartsWith("Проверить")); // the other recording is not asked about
        Assert.AreEqual("Проверить клипы: 1", other.Content);
        Assert.StartsWith("Проверить клипы: channel_one · ", System.Windows.Automation.AutomationProperties.GetName(other));
        await Until(() => FocusManager.GetFocusedElement(window) == other);
        clock.Add(ClipsPage.Hold);
        await Until(() => other.Opacity == 1);
        Click(other);
        await Until(() => Of() == "Checking Checking Checking Checking" && FocusManager.GetFocusedElement(window) == screen.Heading);

        Base(d => d.Write(t =>
        {
            foreach (var answer in VerdictTests.Answers(ClipStates.Sha256(folder.Data.Clip(ids[0]))!, new Finding(CheckPart.Speech, FindingCategory.Threat, FindingKind.Note, 12, Phrase: "слова")))
                ClipChecks.Save(t, ids[0], answer);
            ClipStates.Conclude(t, folder.Clock, ids[0], VerdictTests.Versions);
        }));
        await window.RefreshAsync();
        window.OpenClips(ClipList.Waiting);
        await Until(() => player.File == folder.Data.Clip(ids[0]) && Buttons(window).Any(b => b.Content is "Показать с 0:10"));
        player.Pause();
        await Task.Delay(50);
        Click(Buttons(window).Single(b => b.Content is "Показать с 0:10"));
        Assert.AreEqual((10.0, true), (player.Now, player.IsPlaying));
        window.MayClose = true;
        window.Close();
    });

    /// <returns>True: the button or the clip under the focus does not get it.</returns>
    private static bool PressIn(MainWindow window, Key key, bool isRepeat = false)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        if (isRepeat)
            typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(e, [true]);
        ((UIElement)FocusManager.GetFocusedElement(window)).RaiseEvent(e);
        return e.Handled;
    }

    /// <summary>INB-2, INB-4: a late picture of the former clip, the swipe, a held "Enter", the separate button.</summary>
    [TestMethod]
    public void Inb4_OnlyWhatWasSeenIsDecided() => OnWindowThread(async () =>
    {
        using var folder = new TestFolder();
        var ids = FillClips(folder);
        using var gate = new ManualResetEventSlim(true);
        ScreenState Read()
        {
            using var database = Database.OpenToRead(folder.Data, folder.Clock)!;
            return new ScreenState(RecordingsState.Read(database));
        }

        ClipState Of(int n) => Read().Recordings.Items.Single().Clips.Single(c => c.Id == ids[n]).Stored!.State;
        var (clock, player) = (new ManualTime(), new DrawnPlayer { IsSlow = true });
        var window = MakeClips(Read, clock, player, change: what =>
        {
            gate.Wait();
            using var database = Database.Open(folder.Data, folder.Clock);
            return what(database);
        });
        window.Show();
        await window.RefreshAsync();
        await Until(() => window.Last is not null);
        window.Sections.SelectedIndex = 1;
        var screen = (ClipsScreen)window.Place.Content;
        await Until(() => player.File == folder.Data.Clip(ids[0]));
        Assert.AreEqual("Ждут вас 3, открыт", System.Windows.Automation.AutomationProperties.GetName(screen.Tabs.Children[0]));

        gate.Reset(); // the second clip is still compared with the checked file
        PressIn(window, Key.Down);
        player.Picture(); // of the first one
        await After();
        Assert.IsLessThan(1, screen.Foot.Yes.Opacity);
        PressIn(window, Key.Right);
        PressIn(window, Key.Space);
        Assert.IsFalse(player.IsPlaying);
        gate.Set();
        await Until(() => player.File == folder.Data.Clip(ids[1]));
        await After();
        PressIn(window, Key.Right); // no picture yet
        await Task.Delay(100);
        Assert.AreEqual((ClipState.Waiting, ClipState.Waiting), (Of(0), Of(1)));
        player.Picture();
        player.IsSlow = false;

        // The swipe: too short, the clip has changed under the hand, a click, to the right, to the left.
        Swipe(80);
        screen.Grab(100);
        screen.Pull(250);
        Assert.AreEqual(1, screen.ToRight.Opacity);
        PressIn(window, Key.Up);
        await Until(() => player.File == folder.Data.Clip(ids[0]));
        await After();
        screen.LetGo(250);
        await Task.Delay(100);
        Assert.AreEqual((ClipState.Waiting, ClipState.Waiting, 0), (Of(0), Of(1), screen.ToRight.Opacity));
        Assert.IsTrue(player.IsPlaying);
        Swipe(3);
        Assert.IsFalse(player.IsPlaying);
        Swipe(120);
        await Until(() => Of(0) == ClipState.Accepted && player.File == folder.Data.Clip(ids[1]));
        Swipe(-120); // 0.9 s have not passed
        await Task.Delay(100);
        Assert.AreEqual(ClipState.Waiting, Of(1));
        await After();
        Swipe(-120);
        await Until(() => Of(1) == ClipState.Declined && player.File == folder.Data.Clip(ids[2]));

        // A doubt: not by the swipe, and its button is the next stop of "Tab" after the clip.
        await After();
        Swipe(300);
        await Until(() => screen.Hint.Text != "");
        clock.Add(ClipsPage.Reading);
        await Until(() => screen.Force.IsEnabled);
        Assert.IsTrue(screen.Card.MoveFocus(new(FocusNavigationDirection.Next)));
        Assert.AreSame(screen.Force, FocusManager.GetFocusedElement(window));
        Assert.IsTrue(PressIn(window, Key.Enter, isRepeat: true));
        Assert.IsFalse(PressIn(window, Key.Enter));
        Click(screen.Force);
        await Until(() => Of(2) == ClipState.Accepted);
        window.MayClose = true;
        window.Close();

        async Task After()
        {
            await Task.Delay(50);
            clock.Add(ClipsPage.Hold);
            await Task.Delay(100);
        }

        void Swipe(double by)
        {
            screen.Grab(100);
            screen.Pull(100 + by);
            screen.LetGo(100 + by);
        }
    });

    /// <summary>docs/PUBLISH_SPEC.md, section 8, in the window: accept and publish, out of the queue, ask again, answer about the unclear.</summary>
    [TestMethod]
    public void Pub8_TheButtonsOfPublishing() => OnWindowThread(async () =>
    {
        using var bench = new PublishBench();
        var publisher = bench.Start();
        using var log = TechLog.ForStep(bench.Folder.Data.Logs, "desk");
        PublishDesk desk = new(publisher, bench.Service.At, log, work => Task.Run(work), CancellationToken.None);
        ScreenState Read()
        {
            using var database = Database.OpenToRead(bench.Folder.Data, bench.Folder.Clock)!;
            return new(RecordingsState.Read(database)) { Publish = PublishState.Read(database, publisher, desk.Accounts), Accounts = desk.Accounts };
        }

        var (clock, player) = (new ManualTime(), new DrawnPlayer());
        List<string> explorer = [];
        var window = MakeClips(Read, clock, player, explorer: explorer.Add, publishing: desk, change: what =>
        {
            using var database = bench.Folder.Open();
            return what(database);
        });
        window.Show();
        window.OpenClips(ClipList.Waiting, bench.Clips[0]);
        await Until(() => window.Place.Content is ClipsScreen);
        var screen = (ClipsScreen)window.Place.Content;
        string Account() => (screen.Publication.DataContext as ClipPublication)?.Account ?? "";

        // The name is asked for once, when the screen is opened.
        await Until(() => desk.Accounts is not null);
        await ReadAnew();
        Assert.AreEqual(("@invented", "Принять и опубликовать в @invented", "Принять и опубликовать в @invented"), (Account(), screen.Foot.YesWords.Text, System.Windows.Automation.AutomationProperties.GetName(screen.Foot.Yes)));
        var calls = bench.Service.Calls.Count;
        await Ready();
        Click(screen.Foot.Yes);
        await Until(() => bench.Of(0) is { State: ReleaseState.Queued });

        window.OpenClips(ClipList.Accepted, bench.Clips[0]);
        screen = (ClipsScreen)window.Place.Content;
        await Until(() => screen.Withdraw.IsVisible);
        Click(screen.Withdraw); // 0.9 s have not passed
        await Task.Delay(100);
        Assert.IsNotNull(bench.Of(0));
        await Ready();
        Click(screen.Withdraw);
        await Until(() => bench.Of(0) is null && screen.Publish.IsVisible);
        Assert.IsFalse(screen.Publish.IsEnabled);
        await Ready();
        await Until(() => screen.Publish.IsEnabled);
        Click(screen.Publish);
        await Until(() => bench.Of(0) is { State: ReleaseState.Queued } && screen.Withdraw.IsVisible);

        bench.Base.Connection.Execute("UPDATE releases SET state = 'Unknown', step = 1, sent_at = changed_at");
        await ReadAnew();
        Assert.AreEqual((true, true, false, false, false), (screen.CameOut.IsVisible, screen.DidNot.IsVisible, screen.Publish.IsVisible, screen.Withdraw.IsVisible, screen.Foot.Return.IsVisible));
        await Ready();
        bench.Base.Connection.Execute("UPDATE releases SET state = 'Out'"); // somebody was quicker: the words of the publisher, and the newest state
        Click(screen.DidNot);
        await Until(() => screen.Foot.Said.Text == "Исход этого клипа уже известен." && !screen.DidNot.IsVisible);
        bench.Base.Connection.Execute("UPDATE releases SET state = 'Unknown'");
        await ReadAnew();
        await Ready();
        Click(screen.CameOut);
        await Until(() => bench.Of(0) is { State: ReleaseState.Out } && !screen.CameOut.IsVisible);
        bench.Base.Connection.Execute("UPDATE releases SET url = 'https://www.tiktok.com/@invented/video/1'");
        await ReadAnew();
        Click(screen.InTikTok);
        CollectionAssert.AreEqual(new[] { "\"https://www.tiktok.com/@invented/video/1\"" }, explorer);
        Assert.HasCount(calls, bench.Service.Calls); // nothing but the names was ever asked
        window.MayClose = true;
        window.Close();

        // Not RefreshAsync: it does nothing while the timer reads, and that may have begun before the change.
        Task ReadAnew() => window.SaveAsync(null, _ => null!);

        async Task Ready()
        {
            await Until(() => player.File is not null);
            player.Now = 1;
            await Task.Delay(100);
            clock.Add(ClipsPage.Hold);
            await Task.Delay(100);
        }
    });

    /// <summary>Three made clips: two wait, about the third there is a doubt.</summary>
    private static List<Guid> FillClips(TestFolder folder)
    {
        using var database = folder.OpenFilled();
        foreach (var step in Enum.GetValues<StepName>().Where(s => s <= StepName.AlertTexts))
            TestFolder.Complete(database, step);
        SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection),
            [.. Enumerable.Range(0, 3).Select(n => TestFolder.Clip(n + 1, 100 * (n + 1)) with { Caption = $"клип {n}", Score = 90 - n })], TestFolder.Settings);
        var ids = database.Connection.Query("SELECT id FROM clips ORDER BY score DESC, rowid", r => r.GetGuid(0));
        foreach (var step in database.Connection.Query("SELECT id FROM steps WHERE name = 'Render'", r => r.GetInt64(0)))
            database.Write(t => Steps.Complete(t, folder.Clock, step));
        Directory.CreateDirectory(folder.Data.Clips);
        foreach (var (clip, n) in ids.Select((c, n) => (c, n)))
        {
            File.WriteAllText(folder.Data.Clip(clip), $"клип {n}");
            var sha = ClipStates.Sha256(folder.Data.Clip(clip))!;
            database.Write(t =>
            {
                ClipStates.Rendered(t, folder.Clock, clip, sha);
                foreach (var answer in VerdictTests.Answers(sha, n == 2 ? [new(CheckPart.Donations, FindingCategory.DonationNotRead, FindingKind.Doubt, 5)] : []))
                    ClipChecks.Save(t, clip, answer);
                ClipStates.Conclude(t, folder.Clock, clip, VerdictTests.Versions);
            });
        }

        return ids;
    }

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", EntryPoint = "LoadKeyboardLayoutW", CharSet = CharSet.Unicode)]
    private static extern nint LoadKeyboardLayout(string name, uint flags);

    [DllImport("user32.dll")]
    private static extern nint ActivateKeyboardLayout(nint layout, uint flags);
}
