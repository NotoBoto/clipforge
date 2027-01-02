using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.App;
using ClipForge.App.Screens;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Twitch;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>Task 3.11 in the window: the list of the channels and the screen of one.</summary>
public partial class WindowTests
{
    private const string Marked = """, "camera": [[40, 700, 480, 340]], "banners": {"face": [[0, 0, 60, 40]]}""";

    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Chn2_Chn3_NothingIsCut(int width, int height) => OnWindowThread(async () =>
    {
        var state = State() with
        {
            ClipLength = new(60, []),
            Channels = new([new("primer_studio", true, true, false)]),
            Profiles =
            [
                ChannelPageTests.Of("primer_studio", Marked + """, "min_length": 50, "words": {"ладъя": "ладья", "прим ер": "пример"}, "selection_card": "Настольные игры\nи разговоры" """),
                ChannelPageTests.Of("severny_veter_i_dlinnoe", watched: false),
                ChannelPageTests.Of("propavshiy_kanal", """, "camera": "no_window" """, gone: true),
                ChannelPageTests.Of("noviy_kanal"),
            ],
        };
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                var window = Make(() => state, palette, textScale);
                (window.Width, window.Height) = (width, height);
                window.Show();
                window.Sections.SelectedIndex = 2;
                await Until(() => Buttons(window).Count(b => b.DataContext is ChannelRow) == 4);
                Look("list");
                foreach (var name in state.Profiles.Select(p => p.Channel.Name).ToList())
                {
                    window.OpenChannel(name);
                    await Until(() => window.Place.Content is ChannelScreen { Heading.Text: var shown } && shown == name);
                    Look(name);
                    window.Scroll.ScrollToVerticalOffset(window.Scroll.ScrollableHeight / 2);
                    Look($"{name}-middle");
                    window.Scroll.ScrollToEnd();
                    Look($"{name}-end");
                    Assert.AreEqual(2, window.Sections.SelectedIndex);
                }

                window.MayClose = true;
                window.Close();

                void Look(string name)
                {
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                        Shoot(window, Path.Combine(shots, $"channel-{name}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    NothingIsCut(window);
                    foreach (var one in Buttons(window).Cast<FrameworkElement>().Concat(Below(window.Place).OfType<TextBox>()))
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, one.TransformToAncestor(window.Shell).TransformBounds(new System.Windows.Rect(one.RenderSize)).Right, $"{name}: {one.Name}");
                }
            }
    });

    private static Session OpenWith(Bench bench, InventedTwitch twitch, Func<TimeSpan, CancellationToken, Task>? wait = null) =>
        Session.Open(bench.Folder.Data.Root, twitch.In(bench.Around, Path.Combine(bench.Folder.Data.Root, "keys")) with { Wait = wait ?? ((_, cancel) => Task.Delay(Timeout.Infinite, cancel)) })!;

    private static MainWindow Of(Session session) => new(session.Read, Palette.Light)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -5000,
        ShowActivated = false,
        ShowInTaskbar = false,
        Change = session.Change,
        Do = session.Actions.DoAsync,
        AskDeleteChannel = session.Actions.AskDeleteChannelAsync,
        DeleteChannel = session.Actions.DeleteChannelAsync,
        Hand = session.Hand,
        Cameras = session.Cameras,
    };

    /// <summary>
    /// <see cref="MainWindow.RefreshAsync"/> that cannot be skipped: it does nothing while the window is already reading, and that
    /// look may have begun before what the test has just changed.
    /// </summary>
    private static async Task ReadAnew(MainWindow window)
    {
        window.Timer.Stop(); // it would take the turn between the two
        await window.SaveAsync(null, _ => null!); // waits for the look that goes
        await window.RefreshAsync();
        window.Timer.Start();
    }

    /// <summary>The race itself: a look that began before the change is still going.</summary>
    [TestMethod]
    public void Ui7_ATestSeesWhatItHasChanged() => OnWindowThread(async () =>
    {
        var channel = "first";
        using var go = new ManualResetEventSlim(true);
        var reads = 0;
        var window = Make(() =>
        {
            var state = State(channel);
            Interlocked.Increment(ref reads);
            go.Wait();
            return state;
        });
        window.Show();
        await Until(() => Shows("first"));
        window.Timer.Stop();
        await window.SaveAsync(null, _ => null!);
        go.Reset();
        var before = reads;
        var old = window.RefreshAsync();
        await Until(() => Volatile.Read(ref reads) > before);
        channel = "second";
        await window.RefreshAsync(); // skipped
        Assert.IsTrue(Shows("first"));
        var anew = ReadAnew(window);
        go.Set();
        await anew;
        Assert.IsTrue(Shows("second"));
        await old;
        window.MayClose = true;
        window.Close();

        bool Shows(string name)
        {
            window.UpdateLayout();
            return Texts(window).Any(t => t.Text == $"Обрабатывается стрим {name}");
        }
    });

    private static async Task<ChannelScreen> OpenChannelAsync(MainWindow window, string name)
    {
        window.Sections.SelectedIndex = 2;
        await Until(() => Buttons(window).Any(b => b.DataContext is ChannelRow row && row.Name == name));
        Click(Buttons(window).Single(b => b.DataContext is ChannelRow row && row.Name == name));
        await Until(() => window.Place.Content is ChannelScreen { Heading.Text: var shown } && shown == name);
        window.UpdateLayout();
        return (ChannelScreen)window.Place.Content;
    }

    private static WatchedChannel One(Bench bench, string name = "channel_one") => bench.Look(d => WatchedChannel.Read(d.Connection)).Single(c => c.Name == name);

    /// <summary>CHN-5, UI-8 with a real session: every field, half of a word, "Отменить", leaving by the side button.</summary>
    [TestMethod]
    public void Chn5_TheFieldsAreSaved() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using (var database = bench.Folder.Open())
            Channel.Set(database, Profile.Parse("""{"name": "channel_one", "zoom": false, "selection_card": "прежний", "words": {"а": "б"}}"""));
        await using var session = OpenWith(bench, new());
        var window = Of(session);
        window.Show();
        var screen = await OpenChannelAsync(window, "channel_one");
        Assert.AreEqual(("20", "10", "прежний", ""), (screen.MinLength.Input.Text, screen.Clips.Input.Text, screen.SelectionCard.Input.Text, screen.CaptionCard.Input.Text));

        await Type(screen.MinLength, "5", "10", "Можно от 10 до 180. Сохранено: 10");
        Assert.AreEqual(10, Now().MinLength);
        Click(window.Undo);
        await Until(() => screen.MinLength.Input.Text == "20" && !screen.MinLength.Input.IsReadOnly);
        Assert.AreEqual(20, Now().MinLength);
        await Type(screen.Clips, "3", "3", "Сохранено");
        await Type(screen.SelectionCard, "новый", "новый", "Сохранено");
        Click(window.Undo);
        await Until(() => screen.SelectionCard.Input.Text == "прежний" && !screen.SelectionCard.Input.IsReadOnly);
        Assert.AreEqual("прежний", Now().SelectionCard);
        await Type(screen.SelectionCard, "", "", "Сохранено");
        Assert.AreEqual((null, false, 3), (Now().SelectionCard, Now().Zoom, Now().Clips));

        // Half of a word is on the screen and not in the profile, also after a return to the screen.
        Click(screen.AddWord);
        await Until(() => Words(screen).Count == 4);
        window.Say(null);
        Words(screen)[2].Input.Text = "в";
        Leave(Words(screen)[2].Input);
        await Until(() => Texts(screen).Any(t => t.Text == "Заработает, когда заполнены обе части"));
        Assert.AreEqual("а=б", Written());
        Assert.IsFalse(window.Said.IsVisible); // it is not true that it is saved
        window.Sections.SelectedIndex = 0;
        screen = await OpenChannelAsync(window, "channel_one");
        await Until(() => Words(screen) is [_, _, { Input.Text: "в" }, _]); // a field gets its text later than its place
        Assert.IsTrue(Texts(screen).Any(t => t.Text == "Заработает, когда заполнены обе части"));
        await Type(Words(screen)[3], "г", "г", "Сохранено");
        Assert.AreEqual("а=б в=г", Written());
        await Until(() => Texts(screen).All(t => t.Text != "Заработает, когда заполнены обе части"));
        Click(Buttons(window).First(b => b.Content is "Убрать"));
        await Until(() => window.Said.IsVisible);
        Assert.AreEqual("в=г", Written());
        Click(window.Undo);
        await Until(() => Written() is "а=б в=г" or "в=г а=б");
        await Until(() => Words(screen) is [{ Input.Text: "а" }, ..]); // the base may be ready before the window draws the line

        // "Отменить" from a screen that is no longer there: the line is on the new one too.
        Click(Buttons(window).First(b => b.Content is "Убрать"));
        await Until(() => window.Said.IsVisible && window.SaidWords.Text == "Сохранено" && Words(screen).Count == 2);
        window.Sections.SelectedIndex = 0;
        screen = await OpenChannelAsync(window, "channel_one");
        await Until(() => Words(screen).Count == 2);
        Click(window.Undo);
        await Until(() => Words(screen).Count == 4 && Written().Contains("а=б") && Written().Contains("в=г"));

        // The base refuses: a text is not lost, and it is saved the next time.
        Sql("CREATE TRIGGER broken BEFORE UPDATE OF profile ON channels BEGIN SELECT RAISE(ABORT, 'broken'); END");
        screen.CaptionCard.Input.Text = "длинный абзац";
        Leave(screen.CaptionCard.Input);
        await Until(() => window.SaidWords.Text == "Не сохранено: ошибка программы." && !screen.CaptionCard.Input.IsReadOnly);
        await ReadAnew(window);
        Assert.AreEqual("длинный абзац", screen.CaptionCard.Input.Text);
        Sql("DROP TRIGGER broken");
        Leave(screen.CaptionCard.Input);
        await Until(() => window.SaidWords.Text == "Сохранено" && Now().CaptionCard == "длинный абзац");

        // UI-12: a number and a link that are not finished.
        await ReadAnew(window);
        screen.Link.Text = "twitch.tv/vid";
        screen.Clips.Input.Focus();
        Assert.IsTrue(screen.Clips.Input.IsKeyboardFocused);
        screen.Clips.Input.Text = "99";
        Back(window);
        Assert.IsInstanceOfType<ChannelsScreen>(window.Place.Content);
        await Until(() => window.Said.IsVisible);
        Assert.AreEqual(("Можно от 1 до 50. Сохранено: 50", 50), (window.SaidWords.Text, Now().Clips));
        Forward(window);
        screen = (ChannelScreen)window.Place.Content;
        Assert.AreEqual(("twitch.tv/vid", 2), (screen.Link.Text, window.Sections.SelectedIndex));
        await Until(() => screen.Clips.Input.Text == "50");
        window.MayClose = true;
        window.Close();

        Profile Now() => bench.Look(d => ChannelProfile.Read(d.Connection)).Single().Profile;

        string Written() => string.Join(' ', Now().Words.Select(w => $"{w.Key}={w.Value}"));

        void Sql(string what)
        {
            using var database = bench.Folder.Open();
            database.Write(_ => database.Connection.Execute(what));
        }

        static List<NumberField> Words(ChannelScreen screen) => [.. Below(screen.WordRows).OfType<NumberField>()];

        async Task Type(NumberField field, string text, string shown, string words)
        {
            field.Input.Text = text;
            Leave(field.Input);
            await Until(() => window.Said.IsVisible);
            Assert.AreEqual((shown, words, true), (field.Input.Text, window.SaidWords.Text, window.Undo.IsVisible));
        }
    });

    /// <summary>CHN-6, CHN-8: a channel from before the update is watched only after the button; lost; switched off; nothing is asked.</summary>
    [TestMethod]
    public void Chn6_WatchingIsSwitched() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await bench.FillAsync();
        Sql("UPDATE channels SET watched = 0, search_from = NULL"); // as the update leaves it
        await using var session = OpenWith(bench, new());
        var window = Of(session);
        window.Show();
        var screen = await OpenChannelAsync(window, "channel_one");
        Assert.IsTrue(Texts(screen).Any(t => t.Text == "Программа не следит за этим каналом: новые стримы она не заметит."));
        Assert.IsFalse(screen.Unwatch.IsVisible);
        var watch = Buttons(window).Single(b => b.Content is "Следить");
        watch.Focus();
        Click(watch);
        await Until(() => screen.Unwatch.IsVisible);
        Assert.AreSame(screen.Heading, FocusManager.GetFocusedElement(window)); // UI-7
        Assert.IsTrue(One(bench) is { Watched: true, SearchFrom: not null });
        Assert.AreEqual("Записи, которые уже в очереди, обработаются до конца.", screen.WillFinish.Text);
        Click(screen.Unwatch);
        await Until(() => Buttons(window).Any(b => b.Content is "Следить"));
        Assert.IsFalse(One(bench).Watched);

        Sql("UPDATE channels SET watched = 1, gone = 1");
        await window.RefreshAsync();
        await Until(() => Texts(screen).Any(t => t.Text == "Twitch больше не находит этот канал"));
        Click(Buttons(window).First(b => b.Content is "Перестать следить за каналом"));
        await Until(() => Buttons(window).Any(b => b.Content is "Следить"));
        Assert.IsTrue(One(bench) is { Watched: false, Gone: true });
        window.MayClose = true;
        window.Close();

        void Sql(string what)
        {
            using var database = bench.Folder.Open();
            database.Write(_ => database.Connection.Execute(what));
        }
    });

    /// <summary>CHN-3, CHN-7 on a pause: the last recording and a link get into the queue, nothing is downloaded, and the screen says so.</summary>
    [TestMethod]
    public void Chn3_Chn7_RecordingsByHand() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using (var database = bench.Folder.Open())
        {
            Channel.Set(database, Profile.Parse("""{"name": "channel_one"}"""));
            database.Write(t => CommonSettings.Change(t, bench.Folder.Clock, s => s with { Paused = true }));
        }

        var at = bench.Folder.Clock.Time;
        InventedTwitch twitch = new() { Users = { ["1"] = "channel_one", ["2"] = "chuzhoy_primer" }, Closed = new RecordingGoneException("x", sure: false) };
        twitch.Recordings.Enqueue(new("2000000001", "1", at.AddDays(-2), 15000));
        twitch.Recordings.Enqueue(new("2000000002", "1", at.AddDays(-3), 7200));
        twitch.Recordings.Enqueue(new("2000000003", "2", at.AddDays(-3), 7200));
        await using var session = OpenWith(bench, twitch);
        var window = Of(session);
        window.Show();
        var screen = await OpenChannelAsync(window, "channel_one");

        // Not known which one is the last: no button, and no second question before a minute has passed.
        await Until(() => !twitch.Looked.IsEmpty);
        await ReadAnew(window);
        await ReadAnew(window);
        Assert.IsFalse(Buttons(window).Any(b => b.Content is "Обработать последнюю запись"));
        Assert.HasCount(1, twitch.Looked);
        twitch.Closed = null;
        bench.Folder.Clock.Time += TimeSpan.FromMinutes(1);
        await Until(() => Buttons(window).Any(b => b.Content is "Обработать последнюю запись"));
        Assert.IsTrue(Texts(screen).Any(t => t.Text.Contains("4 ч 10 мин, скачать нужно около 10,8 ГБ. Программа на паузе: запись встанет в очередь, а скачивание начнётся, когда вы снимете паузу.")));
        var put = Buttons(window).Single(b => b.Content is "Обработать последнюю запись");
        put.Focus();
        await session.Actions.DoAsync(ScreenAction.Resume); // the words of the message change, and the focus stays (UI-7)
        await ReadAnew(window);
        Assert.IsFalse(Texts(screen).Any(t => t.Text.Contains("Программа на паузе: запись встанет")));
        Assert.AreNotSame(screen.Heading, FocusManager.GetFocusedElement(window));
        await session.Actions.DoAsync(ScreenAction.Pause);
        await ReadAnew(window);
        Click(Buttons(window).Single(b => b.Content is "Обработать последнюю запись"));
        Click(Buttons(window).Single(b => b.Content is "Проверяем…")); // twice is once
        await Until(() => window.Said.IsVisible);
        Assert.AreEqual("Запись в очереди. Программа на паузе: скачивание начнётся, когда вы снимете паузу.", window.SaidWords.Text);
        await Until(() => screen.Records.Items.Count == 1 && !Buttons(window).Any(b => b.Content is "Обработать последнюю запись"));

        await Put("2000000003", "Это запись другого канала: chuzhoy_primer. Обработать её можно на экране того канала.", left: true);
        twitch.IsDown = true;
        await Put("2000000002", "Нет связи с Twitch. Ссылка осталась в поле, попробуйте ещё раз позже.", left: true);
        twitch.IsDown = false;
        screen.Link.Focus();
        screen.Link.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen.Link)!, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        await Until(() => screen.Records.Items.Count == 2); // the list is redrawn although the link was typed just now
        Assert.AreEqual(("", "Запись в очереди. Программа на паузе: скачивание начнётся, когда вы снимете паузу."), (screen.Link.Text, ((MarkedWords)screen.Answer.Content).Text));
        Assert.IsEmpty(bench.Started);
        Assert.HasCount(2, bench.Look(d => Queue.Read(d)).ToList());

        // The answer comes to the screen that is open now, and a new link is not erased by it.
        screen.Link.Text = "2000000001";
        Click(screen.Process);
        window.Sections.SelectedIndex = 0;
        screen = await OpenChannelAsync(window, "channel_one");
        screen.Link.Text = "2000000009";
        await window.RefreshAsync();
        await Until(() => screen.Answer.IsVisible && ((MarkedWords)screen.Answer.Content).Text == "Эта запись уже в списке.");
        Assert.AreEqual("2000000009", screen.Link.Text);

        // To a recording, by its channel back, and to the list.
        Click(Buttons(window).First(b => b.DataContext is OverviewRow));
        Assert.IsInstanceOfType<RecordingScreen>(window.Place.Content);
        window.UpdateLayout();
        var link = Buttons(window).First(b => b.Content is "channel_one");
        Assert.AreEqual("channel_one", System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(link).GetName()); // with its "_"
        Click(link);
        Assert.IsInstanceOfType<ChannelScreen>(window.Place.Content);
        window.UpdateLayout();
        Click(Buttons(window).Single(b => b.Content is "Все каналы"));
        Assert.IsInstanceOfType<ChannelsScreen>(window.Place.Content);
        window.MayClose = true;
        window.Close();

        async Task Put(string link, string words, bool left)
        {
            screen.Link.Text = link;
            Click(screen.Process);
            await Until(() => screen.Answer.IsVisible && ((MarkedWords)screen.Answer.Content).Text == words);
            Assert.AreEqual(left ? link : "", screen.Link.Text);
        }
    });

    /// <summary>CHN-4, CHN-5: from the screen of the channel to the camera and to the place of the donations, and back to it.</summary>
    [TestMethod]
    public void Chn4_TheCameraAndTheDonations() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        await using var session = OpenWith(bench, new());
        var window = Of(session);
        window.Show();
        var screen = await OpenChannelAsync(window, "channel_one");
        await Until(() => screen.CameraButton.Content is "Отметить камеру");
        Assert.IsFalse(screen.GiveUp.IsVisible);
        Click(screen.CameraButton);
        var camera = (CameraScreen)window.Place.Content;
        Assert.AreEqual(2, window.Sections.SelectedIndex);
        await Until(() => camera.Work.IsVisible);
        Draw(camera, 45, 705, 515, 1035);
        await Until(() => bench.Look(d => WatchedChannel.Read(d.Connection)).Single().Draft is not null);
        bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9); // CAM-8
        Click(camera.Foot.Later);
        screen = (ChannelScreen)window.Place.Content;
        await window.RefreshAsync();
        await Until(() => screen.CameraButton.Content is "Продолжить отметку");
        Click(screen.GiveUp);
        await Until(() => screen.CameraButton.Content is "Отметить камеру");
        Assert.AreEqual(("Отметка отменена", null), (window.SaidWords.Text, One(bench).Draft));
        Click(window.Undo);
        await Until(() => screen.CameraButton.Content is "Продолжить отметку");
        Assert.IsNotNull(One(bench).Draft);

        // "Отменить" comes when the camera is open again: the marking is seen there, and the next frame does not write over it.
        Click(screen.GiveUp);
        await Until(() => screen.CameraButton.Content is "Отметить камеру");
        camera = await OpenCamera();
        Assert.IsFalse(camera.GiveUp.IsVisible);
        await UndoUnderTheCamera("Верно", answered: 1);
        // The same after "Отменить изменения" of the camera itself.
        Click(camera.GiveUp);
        await Until(() => window.Undo.IsVisible && camera.Work.IsVisible && !camera.GiveUp.IsVisible);
        bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9);
        Click(camera.Foot.Later);
        await ReadAnew(window);
        camera = await OpenCamera();
        await UndoUnderTheCamera("Здесь окошка нет", answered: 2);
        // It would write over what is drawn after it was offered.
        Click(camera.GiveUp);
        await Until(() => window.Undo.IsVisible && camera.Work.IsVisible && !camera.GiveUp.IsVisible);
        Draw(camera, 45, 705, 515, 1035);
        Assert.IsFalse(window.Undo.IsVisible);
        await Until(() => One(bench).Draft is not null);
        window.Say("Сохранено", () => { }); // of something else
        Click(camera.Remove);
        Assert.IsTrue(window.Undo.IsVisible);
        bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9);
        Click(camera.Foot.Later);
        window.Say(null);

        // The place stays while the slider looks for a donation; it is not saved by itself.
        var donation = await OpenDonation();
        Assert.IsFalse(donation.Remove.IsVisible);
        Draw(donation.Frame, 700, 300, 1500, 540);
        Assert.IsTrue(donation.Remove.IsVisible);
        if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
        {
            window.UpdateLayout();
            Shoot(window, Path.Combine(shots, "donation.png"));
        }

        donation.Seek.Value = 900;
        donation.Seek.Value = 2700;
        await Until(() => donation.Where.Text == "Найдите в записи донат: 0:45:00 из 4:00:00" && !donation.IsTaking);
        Assert.IsTrue(donation.Remove.IsVisible);
        Back(window);
        await Until(() => window.SaidWords.Text == "Место доната не сохранено");
        Assert.IsNull(Area());

        donation = await OpenDonation();
        Draw(donation.Frame, 700, 300, 1500, 540);
        Click(donation.Keep);
        await Until(() => window.Place.Content is ChannelScreen { DonationButton.Content: "Изменить место" });
        Assert.AreEqual("Место доната сохранено", window.SaidWords.Text);
        Assert.IsTrue(Area() is { X: > 650 and < 750, Width: > 700 and < 900 }, $"{Area()}");
        Click(window.Undo);
        await Until(() => window.Place.Content is ChannelScreen { DonationButton.Content: "Отметить место" });
        Assert.IsNull(Area());

        // The same place opened again before "Отменить".
        donation = await OpenDonation();
        Draw(donation.Frame, 700, 300, 1500, 540);
        Click(donation.Keep);
        await Until(() => window.Place.Content is ChannelScreen { DonationButton.Content: "Изменить место" } && window.Undo.IsVisible);
        donation = await OpenDonation();
        Assert.IsTrue(donation.Remove.IsVisible);
        Click(window.Undo);
        await Until(() => !donation.Remove.IsVisible);
        Assert.IsNull(Area());
        Draw(donation.Frame, 700, 300, 1500, 540);
        Click(donation.Keep);
        await Until(() => window.Place.Content is ChannelScreen { DonationButton.Content: "Изменить место" } && window.Undo.IsVisible);
        donation = await OpenDonation();
        Assert.IsTrue(window.Undo.IsVisible);
        Click(donation.Remove);
        Assert.IsFalse(window.Undo.IsVisible);
        window.MayClose = true;
        window.Close();

        Engine.Channels.Rect? Area() => bench.Look(d => ChannelProfile.Read(d.Connection)).Single().Profile.DonationArea;

        async Task<CameraScreen> OpenCamera()
        {
            Click(((ChannelScreen)window.Place.Content).CameraButton);
            var opened = (CameraScreen)window.Place.Content;
            await Until(() => opened.Work.IsVisible);
            window.UpdateLayout();
            return opened;
        }

        async Task UndoUnderTheCamera(string answer, int answered)
        {
            Click(window.Undo);
            await Until(() => camera.Work.IsVisible && camera.GiveUp.IsVisible);
            window.UpdateLayout();
            var mine = CameraDraft.Parse(One(bench).Draft!).Scenes[0].Place;
            Assert.IsNotNull(mine);
            bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9);
            await System.Windows.Threading.Dispatcher.Yield();
            Click(Foot(camera, answer));
            await Until(() => CameraDraft.Parse(One(bench).Draft!).Scenes.Count(s => s.Answer is not null) == answered);
            Assert.AreEqual(mine, CameraDraft.Parse(One(bench).Draft!).Scenes[0].Place);
        }

        async Task<DonationScreen> OpenDonation()
        {
            Click(((ChannelScreen)window.Place.Content).DonationButton);
            var opened = (DonationScreen)window.Place.Content;
            await Until(() => opened.Keep.IsEnabled);
            window.UpdateLayout();
            EverythingHasAName(window, "donation"); // UI-7
            return opened;
        }
    });

    /// <summary>UI-12, WATCH-7: the channel got another name; "forward" to its camera and to the donations, and from them to the channel.</summary>
    [TestMethod]
    public void Ui12_TheCameraOfARenamedChannel() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        await using var session = OpenWith(bench, new());
        var window = Of(session);
        window.Show();
        var screen = await OpenChannelAsync(window, "channel_one");
        await Until(() => screen.CameraButton.Content is "Отметить камеру");
        Click(screen.CameraButton);
        await Until(() => window.Place.Content is CameraScreen { Work.IsVisible: true });
        Back(window);
        await RenameAsync("channel_two");
        NavigationCommands.BrowseForward.Execute(null, window);
        var camera = (CameraScreen)window.Place.Content;
        Assert.AreEqual("channel_two", camera.Channel.Content);
        await Until(() => camera.Work.IsVisible || camera.MessageText.Text == CameraMessage.Failed.Text);
        Assert.IsTrue(camera.Work.IsVisible, camera.MessageTitle.Text);
        await RenameAsync("channel_three"); // while it is open
        Assert.AreEqual("channel_three", camera.Channel.Content);
        bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9);
        Click(camera.Foot.Later);
        await Until(() => window.Place.Content is ChannelScreen { Heading.Text: "channel_three" });
        Click(((ChannelScreen)window.Place.Content).DonationButton);
        await RenameAsync("channel_four");
        Assert.AreEqual("channel_four", ((DonationScreen)window.Place.Content).Channel.Content);
        Click(((DonationScreen)window.Place.Content).Channel);
        await Until(() => window.Place.Content is ChannelScreen { Heading.Text: "channel_four" });
        window.MayClose = true;
        window.Close();

        async Task RenameAsync(string name)
        {
            Assert.IsNotNull(await window.SaveAsync(null, d => d.Write(t =>
            {
                Channel.Rename(t, d.Clock, bench.Channel, name);
                return new Saved(0, null, "");
            })));
        }
    });

    /// <summary>CAM-10, WIN-6, CHN-4 from the buttons of the channel: the banners keep the numbers of their windows when the marking is cleared meanwhile, and a late kind of a frame does not break "Сохранить".</summary>
    [TestMethod]
    public void Chn4_TheBannersAndALateKind() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        var root = bench.Folder.Data.Root;
        File.WriteAllText(Path.Combine(root, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { ffmpeg = Path.Combine(root, "copy.cmd"), python = Path.Combine(root, "python.cmd") }));
        File.WriteAllText(Path.Combine(root, "python.cmd"), $"""
            :wait
            @if not exist "{root}\go" (ping -n 2 127.0.0.1 >nul & goto wait)
            @<nul set /p=screen_cam1>"%~dpn4.kind"
            @exit 0
            """.ReplaceLineEndings("\r\n"));
        File.WriteAllText(Path.Combine(root, "go"), "");
        await bench.SetProfileAsync("""{"name": "channel_one", "camera": [[1400, 40, 480, 340], [40, 700, 480, 340]]}""");
        CameraDraft marked = new("1000000000", [new(900, DrawnWindow, null, CameraAnswer.Right, 3)], 3) { Windows = [new(1, new(1400, 40, 480, 340)), new(3, DrawnWindow)] };
        Sql("UPDATE channels SET scenes = $scenes", ("$scenes", marked.ToJson()));
        await using var session = OpenWith(bench, new());
        var window = Of(session);
        window.Show();
        var screen = await OpenChannelAsync(window, "channel_one");
        await Until(() => screen.BannerButton.Content is "Отметить баннеры");
        Click(screen.BannerButton);
        var camera = (CameraScreen)window.Place.Content;
        await Until(() => camera.Work.IsVisible);
        Draw(camera, 700, 100, 1500, 240);
        for (var i = 0; i < 8; i++)
            await Answer("Верно, размывать"); // all eight scenes have this window, and so these banners, but each one is shown
        Assert.AreEqual("Проверьте и сохраните", camera.Heading.Text);
        Sql("UPDATE channels SET scenes = NULL"); // as `channel set` does
        Held();
        Click(camera.Foot.Keep);
        await Until(() => window.Place.Content is ChannelScreen { BannerButton.Content: "Изменить баннеры" });
        var saved = CameraDraft.Parse(One(bench).Scenes!);
        Assert.AreEqual((3, "1 3", "w3"), (saved.LastWindow, string.Join(' ', saved.Windows.Select(w => w.Number)), saved.Lists.Single().Key));
        Assert.AreEqual("screen_cam1", bench.Look(d => ChannelProfile.Read(d.Connection)).Single().Profile.Banners!.Single().Key);

        File.Delete(Path.Combine(root, "go"));
        Click(((ChannelScreen)window.Place.Content).CameraButton);
        camera = (CameraScreen)window.Place.Content;
        await Until(() => camera.Work.IsVisible); // and the first frame is being looked at
        for (var i = 0; i < 8; i++)
            await Answer("Здесь окошка нет");
        Held();
        var desk = session.Cameras;
        await desk.One.WaitAsync(); // the last draft is written
        Click(camera.Foot.Keep);
        File.WriteAllText(Path.Combine(root, "go"), "");
        var start = desk.Read(bench.Channel)!;
        await desk.KindAsync(start.Recording!, 900, start.New!.Camera, CancellationToken.None); // they go in turn: the one that was asked about is told
        desk.One.Release();
        await Until(() => window.Place.Content is ChannelScreen);
        await desk.One.WaitAsync(); // whatever was still to be written
        desk.One.Release();
        Assert.IsNull(One(bench).Draft);
        Assert.AreEqual(8, CameraDraft.Parse(One(bench).Scenes!).Scenes.Count);
        window.MayClose = true;
        window.Close();

        void Held() => bench.Folder.Clock.Time += TimeSpan.FromSeconds(0.9); // CAM-8

        async Task Answer(string text)
        {
            Held();
            await System.Windows.Threading.Dispatcher.Yield();
            Click(Foot(camera, text));
            await System.Windows.Threading.Dispatcher.Yield();
        }

        void Sql(string what, params (string, object?)[] values)
        {
            using var database = bench.Folder.Open();
            database.Write(_ => database.Connection.Execute(what, values));
        }
    });

    /// <summary>OVR-4: the affair about a lost channel leads to it, and the menu says where we are.</summary>
    [TestMethod]
    public void Ovr4_OpenTheLostChannel() => OnWindowThread(async () =>
    {
        foreach (var count in new[] { 1, 3 })
        {
            var names = Enumerable.Range(1, count).Select(n => $"primer_{n}").ToList();
            var state = State() with { Channels = new([.. names.Select(n => new ChannelItem(n, true, false, true))]), Profiles = [.. names.Select(n => ChannelPageTests.Of(n, gone: true))] };
            var window = Make(() => state);
            window.Show();
            var words = count == 1 ? "Открыть канал" : "Открыть каналы";
            await Until(() => Buttons(window).Any(b => b.Content is string text && text == words));
            Click(Buttons(window).Single(b => b.Content is string text && text == words));
            Assert.AreEqual(count == 1 ? typeof(ChannelScreen) : typeof(ChannelsScreen), window.Place.Content.GetType());
            Assert.AreEqual(2, window.Sections.SelectedIndex);
            Back(window);
            Assert.AreEqual((typeof(OverviewScreen), 0), (window.Place.Content.GetType(), window.Sections.SelectedIndex));
            window.MayClose = true;
            window.Close();
        }
    });

    /// <summary>CHN-9: the question and the refusals at every size; the focus is on what changes nothing.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Chn9_TheQuestionIsNotCut(int width, int height) => OnWindowThread(async () =>
    {
        ChannelDeletionQuestion full = new("", "primer_studio", 3, 12, 4, 33_715_000_000, true, null) { Unknown = 3, UnknownClips = 2 };
        var state = State() with { Profiles = [ChannelPageTests.Of("primer_studio", Marked), ChannelPageTests.Of("noviy_kanal", watched: false)] };
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
                foreach (var (look, name, question) in new[]
                {
                    ("full", "primer_studio", full),
                    ("empty", "noviy_kanal", full with { Name = "noviy_kanal", Recordings = 0, Clips = 0, Accepted = 0, IsGoing = false }),
                    ("refused", "primer_studio", full with { Refusal = ChannelDeletion.Unclear }),
                })
                {
                    var window = new MainWindow(() => state, palette, textScale)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -5000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                        AskDeleteChannel = _ => Task.FromResult<ChannelDeletionQuestion?>(question),
                    };
                    (window.Width, window.Height) = (width, height);
                    window.Show();
                    var screen = await OpenChannelAsync(window, name);
                    Click(screen.Ask);
                    await Until(() => screen.IsAsking);
                    window.UpdateLayout();
                    Assert.AreSame(screen.Keep, FocusManager.GetFocusedElement(window));
                    Assert.AreEqual((question.MayDelete ? "Оставить" : "Понятно", question.MayDelete), ((string)screen.Keep.Content, screen.Delete.IsVisible));
                    NothingIsCut(window);
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                    {
                        await Until(() => screen.Delete.IsEnabled || !question.MayDelete);
                        Shoot(window, Path.Combine(shots, $"delete-{look}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    }

                    Click(screen.Keep);
                    Assert.IsTrue(!screen.IsAsking && screen.Ask.IsVisible && !screen.Question.IsVisible);
                    window.MayClose = true;
                    window.Close();
                }
    });

    /// <summary>CHN-9, DEL-6 with a real session: the channel goes, its places leave the history, the words say so.</summary>
    [TestMethod]
    public void Chn9_TheChannelIsDeletedFromItsScreen() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await bench.FillAsync();
        await bench.DoAsync("run");
        using (var database = bench.Folder.Open())
            Channel.Set(database, Profile.Parse("""{"name": "channel_two"}"""));
        await using var session = OpenWith(bench, new());
        var window = Of(session);
        window.Show();
        var screen = await OpenChannelAsync(window, "channel_one");
        window.OpenCamera(session.Cameras, One(bench).Id);
        screen = await OpenChannelAsync(window, "channel_one");

        Click(screen.Ask);
        await Until(() => screen.IsAsking);
        NavigationCommands.BrowseBack.Execute(null, window); // UI-12: not away from a question
        Assert.AreSame(screen, window.Place.Content);
        screen.Keep.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Escape) { RoutedEvent = UIElement.KeyDownEvent });
        Assert.IsFalse(screen.IsAsking);
        Assert.HasCount(2, bench.Look(d => WatchedChannel.Read(d.Connection)));

        // UI-9: the second press of a double click may fall on the red button. A question opened anew has a second of its own.
        Click(screen.Ask);
        await Until(() => screen.IsAsking);
        await Task.Delay(600);
        Click(screen.Keep);
        var since = System.Diagnostics.Stopwatch.StartNew();
        Click(screen.Ask);
        await Until(() => screen.IsAsking && screen.Delete.IsEnabled);
        Assert.IsGreaterThan(900, since.ElapsedMilliseconds);
        Click(screen.Delete);
        await Until(() => window.Place.Content is not ChannelScreen && window.Said.IsVisible);
        Assert.AreEqual("channel_two", bench.Look(d => WatchedChannel.Read(d.Connection)).Single().Name);
        Assert.IsTrue(Texts(window).Any(t => t.Text == "Канал «channel_one» удалён вместе с записями и клипами."));
        Assert.AreEqual("channel_two", Buttons(window).Select(b => b.DataContext).OfType<ChannelRow>().Single().Name);
        Assert.AreEqual(2, window.Sections.SelectedIndex);
        for (var i = 0; i < 5; i++)
        {
            NavigationCommands.BrowseBack.Execute(null, window);
            Assert.IsFalse(window.Place.Content is ChannelScreen or CameraScreen or RecordingScreen);
        }

        window.MayClose = true;
        window.Close();
    });
}
