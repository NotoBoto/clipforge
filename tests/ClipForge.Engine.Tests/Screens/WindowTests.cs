using System.Windows;
using System.Windows.Automation.Peers;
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
using ClipForge.Engine.Tests.Publishing;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>
/// The frame of the window with made-up data, beyond the edge of the screen. Pictures for the comparison with the design:
/// set CLIPFORGE_SHOTS to a folder and run Ui3_….
/// </summary>
[TestClass]
[DoNotParallelize] // the focus and the resources of WPF are one for the process
public partial class WindowTests
{
    private static ScreenState State(string channel = "primer_studio") => OverviewTests.State([.. Items(channel)]);

    private static IEnumerable<RecordingItem> Items(string channel) => new[]
    {
        RecordingPageTests.With(RecordingPageTests.Item(StepName.Render, StepState.Done), r => r with { Chat = "none" }) with { Title = "Обзор настольных игр", LengthS = 8280, Clips = [] },
        RecordingPageTests.Item(StepName.Selection, StepState.WaitsForCamera) with { Title = "Рисуем карту выдуманного города и спорим о дорогах", LengthS = 21900, Channel = "severny_veter_i_ochen_dlinnoe" },
        RecordingPageTests.Item(StepName.Video, StepState.Queued) with { Title = null, LengthS = 8280 },
        RecordingPageTests.Item(StepName.Speech, StepState.Running),
        RecordingPageTests.Item(StepName.Render, StepState.Done) with { Title = "Собираем бота с нуля" },
        RecordingPageTests.Item(StepName.Video, StepState.Unavailable, "запись удалена") with { Title = "Разбор писем зрителей" },
    }.Select((item, n) => OverviewTests.Numbered(n + 1, item, item.Channel == "primer_studio" ? channel : item.Channel));

    /// <summary>For the pictures.</summary>
    private static IEnumerable<(string Name, ScreenState State, string Heading)> Overviews()
    {
        var state = State();
        ScreenState Only(params RecordingItem[] items) => state with { Recordings = state.Recordings with { Items = [.. items.Select((item, n) => OverviewTests.Numbered(n + 1, item))] } };
        RecordingItem Broken(StepName step, string reason = "программа закончилась с кодом 1") => RecordingPageTests.Item(step, StepState.Failed, reason, 3);
        ChannelsState channels = new([new("primer_studio", true, false, true), new("kofe_i_kod", true, true, false), new("lampovo_live", true, false, false)]);
        yield return ("work", state with { Channels = channels }, "Обрабатывается стрим primer_studio");
        yield return ("affairs", Only(Broken(StepName.Video, "TwitchDownloader (info): нет сети"), Broken(StepName.Video, "TwitchDownloader (info): нет сети"), Broken(StepName.Render),
            RecordingPageTests.Item(StepName.Speech, StepState.WaitsForSpace, "свободно 3 ГиБ, нужно 5 ГиБ"), RecordingPageTests.Item(StepName.Selection, StepState.WaitsForSwearWords)) with
        { Key = OverviewTests.NoKey, Channels = channels }, "Новые стримы не видны: нет ключа Twitch");
        var restored = RecordingPageTests.Item(StepName.Speech, StepState.WaitsAfterRestore);
        yield return ("restored-one", Only(restored with { VideoBytes = null }), "Работа ждёт вас");
        yield return ("restored", Only(restored, restored with { VideoBytes = null }, restored with { VideoBytes = null }, restored with { VideoBytes = null, LengthS = null }), "Работа ждёт вас");
        yield return ("card", Only(RecordingPageTests.Item(StepName.Selection, StepState.WaitsForGpu, RecordingPageTests.Card)), "Ждём свободную видеокарту");
        yield return ("pause", Only(RecordingPageTests.Item(StepName.Speech, StepState.Queued)) with { Paused = true }, "Пауза: записи не обрабатываются");
        yield return ("stopping", Only(RecordingPageTests.Item(StepName.Speech, StepState.Running)) with { Paused = true }, "Останавливаем: идущий шаг ещё не закрылся");
        yield return ("quiet", Only([.. Enumerable.Range(1, 10).Select(n => RecordingPageTests.Item(StepName.Render, StepState.Done) with { LengthS = n * 2500 })]) with { Channels = channels with { Items = [.. channels.Items.Skip(1)] } }, "Ждём новых стримов");
        yield return ("chat", OverviewTests.Chats("none", "none", "none"), "Ждём новых стримов");
        yield return ("delete-key", Only() with { Key = OverviewTests.Works with { File = KeyFile.Accepted } }, "Ждём новых стримов");
        var late = Only() with { Channels = channels with { Items = [.. channels.Items.Skip(1)] } };
        StreamItem Late(int id) => new(RecordingPageTests.Stream(Engine.Channels.StreamState.NotReady, id), "kofe_i_kod");
        yield return ("not-ready", late with { Recordings = late.Recordings with { Streams = [Late(7)] } }, "Работа ждёт вас");
        yield return ("not-ready-several", late with { Recordings = late.Recordings with { Streams = [Late(7), Late(8)] } }, "Работа ждёт вас");
        yield return ("no-connection", late with { Channels = late.Channels with { Check = CheckResult.NoConnection } }, "Нет связи с Twitch");
        yield return ("check-failed", late with { Channels = late.Channels with { Check = CheckResult.Failed } }, "Проверить каналы не получилось");
        foreach (var (name, title) in new[] { ("stopped", "Публикация в TikTok остановлена и ждёт вас"), ("day", "Клипы больше суток не уходят в TikTok"), ("day-account", "Клипы больше суток не уходят в аккаунт TikTok"), ("no-answer", "Zernio отказывает в доступе к аккаунту TikTok"), ("no-folder", "Клипы не уходят в TikTok: не найдена папка ключей"), ("denied", "Клипы не уходят в аккаунт TikTok: Zernio отказывает"), ("account-stopped", "Публикация в аккаунт TikTok остановлена и ждёт вас"), ("unclear", "Неясно, вышел ли клип в TikTok"), ("expired", "Доступ к аккаунту TikTok истёк"),
            ("key", "Клипы не уходят в TikTok: Zernio не принял ключ"), ("plan", "Клипы не уходят в TikTok: не хватает тарифа Zernio") })
            yield return ($"publish-{name}", OverviewTests.Cases().Single(c => c.Title == title).State, "Ждём новых стримов");
        yield return ("clips", ClipsPageTests.Full(), Overview.From(ClipsPageTests.Full()).Heading);
        yield return ("clips-paused", ClipsPageTests.Full() with { Paused = true }, "Пауза: записи не обрабатываются");
        foreach (var last in OverviewTests.LastOnes())
            yield return ($"last-{last.Name}", last.State, Overview.From(last.State).Heading);
        yield return ("today", Only(RecordingPageTests.Item(StepName.Render, StepState.Done)) with { Channels = null }, "Проверяем связь с Twitch…");
    }

    private static MainWindow Make(Func<ScreenState> read, Palette palette = Palette.Light, double textScale = 1, Engine.Cameras.CameraDesk? desk = null) => new(read, palette, textScale)
    {
        Cameras = desk,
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
                var state = State();
                var window = Make(() => state, palette, textScale);
                (window.Width, window.Height) = (width, height);
                window.Show();
                foreach (var (name, now, heading) in Overviews())
                {
                    state = now;
                    await window.RefreshAsync();
                    await Until(() => Texts(window).Any(t => t.Text == heading));
                    window.UpdateLayout();
                    foreach (var button in Buttons(window).Where(b => name == "affairs" && b.Content is "Показать ещё 3" or "Показать").ToList())
                        Click(button);
                    window.UpdateLayout();
                    window.Scroll.ScrollToVerticalOffset(name.StartsWith("last-") ? Below(window.Place).OfType<Columns>().Single().TranslatePoint(default, (UIElement)window.Place.Content).Y : 0);
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } folder)
                        Shoot(window, Path.Combine(folder, $"overview-{name}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    var side = Texts(window).Single(t => t.Text == "Место на диске");
                    var main = (FrameworkElement)Below(window.Place).OfType<Columns>().Single().Children[0];
                    Assert.AreEqual(width < 58 * 14 * textScale, Place(side).Top >= Place(main).Bottom && Place(side).Left == Place(main).Left, "the right column goes down");
                    Assert.AreEqual(now.Recordings.Items.Count == 0 || Overview.From(now).Past.Count > 0, Texts(window).Any(t => t.Text == "Последние записи"), name);
                    if (Overview.From(now).Now is { } going) // one text: the step goes on where the words end
                        Assert.IsTrue(Below(window.Place).OfType<TextBlock>().Any(t => WordsOf(t) == $"{going.Row.State} · {going.Step}"), name);
                    NothingIsCut(window);
                    if (palette == Palette.Light && textScale == 1)
                        EverythingHasAName(window, name);
                    foreach (var button in Buttons(window))
                    {
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, Place(button).Right, $"{name}: {button.Content}");
                        Assert.AreNotEqual(0, button.MinHeight + ((FrameworkElement)VisualTreeHelper.GetChild(button, 0)).MinHeight, $"{name}: the look of Windows: {button.Content}");
                    }
                }

                Assert.AreEqual(width < 58 * 14 * textScale ? Dock.Top : Dock.Left, DockPanel.GetDock(window.MenuPlace));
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
                window.Sections.SelectedIndex = 3;
                await Until(() => asked.Count == 1);
                foreach (var (name, now) in new (string, KeyState?)[]
                {
                    ("asking", null),
                    ("works", new(KeyFile.None, KeyCopy.Works, SecretsFolder.There, folder)),
                    ("offline", new(KeyFile.None, KeyCopy.Works, SecretsFolder.There, folder, Check: CheckResult.NoConnection)),
                    ("failed", new(KeyFile.None, KeyCopy.Works, SecretsFolder.There, folder, Check: CheckResult.Failed)),
                    ("delete", new(KeyFile.Accepted, KeyCopy.Works, SecretsFolder.There, folder)),
                    ("new-offline", new(KeyFile.NotChecked, KeyCopy.None, SecretsFolder.There, folder, Check: CheckResult.NoConnection)),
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

    /// <summary>SET-5, UI-8 with the real session and base: every state of the field; nothing is cut.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(560, 480)]
    public void Set5_Ui8_TheFieldOfTheLongestClip(int width, int height) => OnWindowThread(async () =>
    {
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                using var bench = new Bench();
                using (var database = bench.Folder.Open())
                    foreach (var (name, shortest) in new[] { ("primer_studio", 20), ("severny_veter_i_dlinnoe", 30) })
                        Engine.Channels.Channel.Set(database, Engine.Channels.Profile.Parse($$"""{"name": "{{name}}", "selection_card": "x", "min_length": {{shortest}}}"""));
                await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
                var fails = false;
                var window = new MainWindow(session.Read, palette, textScale)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -5000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Width = width,
                    Height = height,
                    Change = change => session.Change(d => fails ? throw new IOException() : change(d)),
                };
                window.Show();
                window.Sections.SelectedIndex = 3;
                var block = ((App.Screens.SettingsScreen)window.Place.Content).ClipLength;
                var input = block.Field.Input;
                await Until(() => input.Text == "180");
                Look("rest");
                Assert.IsFalse(window.Said.IsVisible);
                Leave(input); // nothing was typed
                Assert.IsFalse(input.IsReadOnly);

                input.Text = "60"; // "Insert" from the menu: not left yet
                Leave(input, to: new ContextMenu());
                Assert.IsFalse(input.IsReadOnly);

                await Type("60", "60", "Сохранено", undo: true);
                Look("saved");
                await Type("90", "90", "Сохранено", undo: true); // two in a row: back to the last one
                await Undo("60");
                await Type("181", "180", "Можно от 30 до 180. Сохранено: 180", undo: true);
                await Undo("60");
                await Type("", "60", "Можно от 30 до 180. Сохранено: 60", undo: false);
                Look("empty");
                await Type("49", "49", "Сохранено", undo: true, enter: true);
                Look("close");
                Assert.EndsWith("Каналы: severny_veter_i_dlinnoe.", block.WarningWords.Text);
                await Type("5", "30", "Можно от 30 до 180. Сохранено: 30. Меньше не даёт самый короткий клип. Каналы: severny_veter_i_dlinnoe.", undo: true);
                Look("held");
                fails = true;
                await Type("70", "30", "Не сохранено: ошибка программы.", undo: false);
                Look("failed");
                fails = false;

                // "Отменить" from another screen: the field is no longer in the window.
                await Type("180", "180", "Сохранено", undo: true);
                window.Sections.SelectedIndex = 0;
                window.Undo.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Until(() => bench.Look(d => CommonSettings.Read(d.Connection)).MaxLength == 30);
                window.Sections.SelectedIndex = 3;
                await Until(() => ((App.Screens.SettingsScreen)window.Place.Content).ClipLength.Field.Input.Text == "30");
                Assert.AreEqual(0, bench.Look(d => d.Connection.Query("SELECT count(*) FROM journal WHERE event = 'MaxLengthChanged' AND details LIKE '%:70%'", r => r.GetInt32(0))).Single());
                window.MayClose = true;
                window.Close();

                async Task Type(string text, string shown, string words, bool undo, bool enter = false)
                {
                    input.Text = text;
                    if (enter)
                        input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input), 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                    else
                        Leave(input);
                    Assert.IsFalse(window.Said.IsVisible); // while it is being saved there is nothing older to take back
                    await Until(() => window.Said.IsVisible);
                    Assert.AreEqual((shown, words, undo, false), (input.Text, window.SaidWords.Text, window.Undo.IsVisible, input.IsReadOnly));
                    Shown(shown);
                }

                async Task Undo(string shown)
                {
                    window.Undo.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    await Until(() => input.Text == shown && !input.IsReadOnly);
                    Assert.IsFalse(window.Said.IsVisible);
                    Shown(shown);
                }

                void Shown(string value) // in the base, and the warning is of this value
                {
                    Assert.AreEqual(value, $"{bench.Look(d => CommonSettings.Read(d.Connection)).MaxLength}");
                    Assert.AreEqual(int.Parse(value) < 50, block.Warning.IsVisible);
                }

                void Look(string name)
                {
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                        Shoot(window, Path.Combine(shots, $"length-{name}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    foreach (var text in Texts(window).Where(t => t.Text != ""))
                    {
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, text.TransformToAncestor(window.Shell).TransformBounds(new Rect(text.RenderSize)).Right, text.Text);
                        Assert.IsNull(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(text), $"cut: {text.Text}");
                    }
                }
            }

    });

    private static void Leave(TextBox field, IInputElement? to = null) => field.RaiseEvent(
        new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, field, to) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });

    /// <summary>UI-8: a save waits for the reading that has begun, and nothing is read while it is saved.</summary>
    [TestMethod]
    public void Ui8_ReadingAndSavingTakeTurns() => OnWindowThread(async () =>
    {
        using var mayRead = new ManualResetEventSlim(true);
        using var maySave = new ManualResetEventSlim();
        var (longest, reads, changes) = (180, 0, 0);
        var window = new MainWindow(() =>
        {
            var state = State() with { ClipLength = new(longest, []) };
            Interlocked.Increment(ref reads);
            mayRead.Wait();
            return state;
        })
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Change = _ =>
            {
                Interlocked.Increment(ref changes);
                maySave.Wait();
                longest = 60;
                return new(60, 180, "Сохранено");
            },
        };
        window.Show();
        window.Sections.SelectedIndex = 3;
        var input = ((App.Screens.SettingsScreen)window.Place.Content).ClipLength.Field.Input;
        await Until(() => input.Text == "180");

        mayRead.Reset();
        var before = reads;
        await Until(() => reads > before); // the timer of the window itself
        input.Text = "60";
        Leave(input);
        await Task.Delay(300);
        Assert.AreEqual(0, changes);

        mayRead.Set();
        await Until(() => changes == 1);
        before = reads;
        await Task.Delay(1500); // the timer has fired
        Assert.AreEqual(before, reads);

        maySave.Set();
        await Until(() => window.Said.IsVisible);
        Assert.AreEqual("60", input.Text);
        window.MayClose = true;
        window.Close();
    });

    [TestMethod]
    public void Ui8_TheMessageGoesAwayAfter8Seconds() => OnWindowThread(async () =>
    {
        var window = Make(() => State());
        window.Show();
        var since = System.Diagnostics.Stopwatch.StartNew();
        window.Say("Сохранено", () => { });
        Assert.IsTrue(window.Said.IsVisible);
        await Until(() => !window.Said.IsVisible);
        Assert.IsGreaterThan(7.9, since.Elapsed.TotalSeconds);
        window.MayClose = true;
        window.Close();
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
                    if (palette == Palette.Light && textScale == 1)
                        EverythingHasAName(window, name);
                    foreach (var box in look(state)!.Boxes)
                        Assert.IsTrue(Texts(screen).Any(t => t.Text == box.Text), name);
                    Assert.IsFalse(Texts(screen).Any(t => t.Text.Contains("ClipForge.Cli")), $"{name}: status has no command for some of them");
                    var numbers = Texts(screen.TapeMarks).Where(t => t.Text != "").OrderBy(Left).ToList();
                    Assert.AreEqual(look(state)!.Tape.Marks.Count > 0, numbers.Exists(t => t.Text == "1"), name);
                    if (name == "done")
                        Assert.HasCount(10, numbers);
                    foreach (var (one, next) in numbers.Zip(numbers.Skip(1)))
                        Assert.IsLessThanOrEqualTo(Left(next), Left(one) + one.ActualWidth, $"{name}: the numbers {one.Text} and {next.Text}");
                    if (state.Recordings.Items.Any(i => i.VideoBytes is not null) && screen.VideoPlace.IsVisible && name is "done" or "done-left" or "off" or "running")
                    {
                        Click(screen.Ask);
                        window.UpdateLayout();
                        if (palette == Palette.Light && textScale == 1)
                            EverythingHasAName(window, $"{name}, the question");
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
        Click(Buttons().First(b => b.DataContext is OverviewRow));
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

        IEnumerable<System.Windows.Controls.Primitives.ButtonBase> Buttons() => WindowTests.Buttons(window).Where(b => b.Content is not "channel_one");
    });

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
        Assert.AreEqual("Удалить видео, 10,9 ГБ", System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(screen.Delete).GetName()); // UI-7: not the size alone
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

        // REC-5: the button in the box asks as well.
        Click(screen.Keep);
        Show(RecordingPageTests.With(RecordingPageTests.Item(StepName.Selection, StepState.Cancelled), r => r with { VideoDeleted = true }));
        Click(Button(ScreenAction.DeleteAgain));
        Assert.IsTrue(screen.Question.IsVisible && Texts(screen).Any(t => t.Text.Contains("Если вы положили его сюда сами")));
        Assert.AreSame(screen.Keep, Focused());
        Assert.IsTrue(deleted.Count == 0 && pressed.Count == 0);
        Click(screen.Keep);
        Show(RecordingPageTests.Item(StepName.Selection, StepState.Failed));
        Click(screen.Ask);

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

    /// <summary>REC-3: the log is opened from an error, by the keyboard too, as from the settings (SET-7); there is no such button without an error.</summary>
    [TestMethod]
    public void Rec3_TheLogIsOpenedFromAnError() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        var data = bench.Folder.Data;
        Directory.CreateDirectory(data.Logs);
        List<string> opened = [];
        var state = new ScreenState(RecordingPageTests.Going(RecordingPageTests.Item(StepName.Speech, StepState.Failed, "программа закончилась с кодом 1", 3)));
        var window = new MainWindow(() => state, Palette.Light) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, ShowActivated = false, ShowInTaskbar = false, Explorer = opened.Add, Data = data.Root };
        window.Show();
        await Until(() => Buttons(window).Any(b => b.Content is "Подробнее"));
        Assert.IsFalse(Buttons(window).Any(IsLog), "only on the screen of the recording");
        Click(Buttons(window).Single(b => b.Content is "Подробнее"));
        await Until(() => window.Place.Content is App.Screens.RecordingScreen);
        CollectionAssert.AreEqual(new[] { "Повторить", "Открыть технический журнал", "Не обрабатывать эту запись" },
            Buttons(window).Where(b => b.DataContext is ActionButton).Select(b => b.Content).ToList());

        var log = Buttons(window).Single(IsLog);
        Assert.IsTrue(log.Focus());
        log.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter) { RoutedEvent = UIElement.KeyDownEvent });
        Directory.Delete(data.Logs, recursive: true);
        Click(log);
        CollectionAssert.AreEqual(new[] { $"\"{data.Logs}\"", $"\"{data.Root}\"" }, opened);

        state = new(RecordingPageTests.Going(RecordingPageTests.Item(StepName.Speech, StepState.Running)));
        await Until(() => !Buttons(window).Any(IsLog)); // the refresh of every second
        Assert.IsInstanceOfType<App.Screens.RecordingScreen>(window.Place.Content);
        window.Sections.SelectedIndex = 3;
        Click(((App.Screens.SettingsScreen)window.Place.Content).Folders.OpenLogs);
        Assert.AreEqual((3, $"\"{data.Root}\""), (opened.Count, opened[^1]));
        window.MayClose = true;
        window.Close();

        static bool IsLog(System.Windows.Controls.Primitives.ButtonBase button) => button.Content is "Открыть технический журнал";
    });

    /// <summary>UI-10: Windows could not start Explorer; every button that needs it says so, and the program stays.</summary>
    [TestMethod]
    public void Ui10_ExplorerDoesNotStart() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await bench.FillAsync();
        await bench.DoAsync("run");
        var secrets = Directory.CreateDirectory(Path.Combine(bench.Folder.Data.Root, "keys")).FullName;
        var (state, tries, checks) = (new ScreenState(bench.Look(RecordingsState.Read)) { Key = OverviewTests.NoKey with { Path = secrets } }, 0, 0);
        var window = new MainWindow(() => state, Palette.Light)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Data = bench.Folder.Data.Root,
            CheckKey = pressed =>
            {
                checks += pressed ? 1 : 0;
                return Task.CompletedTask;
            },
            Explorer = _ =>
            {
                tries++;
                throw new System.ComponentModel.Win32Exception(2);
            },
        };
        window.Show();
        await Until(() => Buttons(window).Any(b => b.DataContext is OverviewRow));
        Click(Buttons(window).First(b => b.DataContext is OverviewRow));
        await Until(() => Buttons(window).Any(b => b.Content is "Смотреть"));
        Fails(() => Click(Buttons(window).First(b => b.Content is "Смотреть")));
        Fails(() => Click(Buttons(window).First(b => b.Content is "Показать в папке")));
        Fails(() => window.Press(ScreenAction.OpenData));
        Fails(() => window.Press(ScreenAction.OpenLogs));
        window.Sections.SelectedIndex = 3;
        var settings = (App.Screens.SettingsScreen)window.Place.Content;
        Fails(() => Click(settings.Folders.OpenFolder));
        Fails(() => Click(settings.Folders.OpenLogs));
        Fails(() => Click(settings.Twitch.OpenFolder));
        Assert.AreEqual(0, checks);
        Directory.Delete(secrets);
        var before = tries;
        Click(settings.Twitch.OpenFolder); // SET-6: the folder has gone, the block looks again
        await Until(() => checks == 1);
        Assert.AreEqual(before, tries);
        state = Overviews().Single(o => o.Name == "delete-key").State;
        window.Sections.SelectedIndex = 0;
        await Until(() => Buttons(window).Any(b => b.Content is "Открыть папку"));
        Fails(() => Click(Buttons(window).Single(b => b.Content is "Открыть папку")));
        window.MayClose = true;
        window.Close();

        void Fails(Action press)
        {
            window.Say(null);
            var was = tries;
            press();
            Assert.AreEqual((was + 1, true, "Не открыто: Windows не смогла запустить Проводник."), (tries, window.Said.IsVisible, window.SaidWords.Text));
        }
    });

    /// <summary>The same button twice is one press; another one is not lost, and does not hide what the first has said.</summary>
    [TestMethod]
    public void Win2_APauseDuringACancelIsNotLost() => OnWindowThread(async () =>
    {
        List<ScreenAction> done = [];
        var (cancel, pause) = (new TaskCompletionSource<string?>(), new TaskCompletionSource<string?>());
        var window = new MainWindow(() => State(), Palette.Light)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Do = (action, _) =>
            {
                done.Add(action);
                return action == ScreenAction.Pause ? pause.Task : cancel.Task;
            },
        };
        window.Show();
        foreach (var action in new[] { ScreenAction.DoNotProcess, ScreenAction.DoNotProcess, ScreenAction.Pause, ScreenAction.Pause })
            window.Press(action, action == ScreenAction.Pause ? "" : RecordingPageTests.Id);
        CollectionAssert.AreEqual(new[] { ScreenAction.DoNotProcess, ScreenAction.Pause }, done);
        cancel.SetResult("не вышло");
        await Until(() => window.Said.IsVisible);
        pause.SetResult(null);
        await window.RefreshAsync();
        await Task.Delay(50);
        Assert.AreEqual((true, "не вышло"), (window.Said.IsVisible, window.SaidWords.Text));
        window.Press(ScreenAction.Pause); // at work no more: pressed anew
        Assert.HasCount(3, done);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>OVR-3, OVR-4: a button leads where it says, and there is none that leads nowhere.</summary>
    [TestMethod]
    public void Ovr4_TheButtonsWork() => OnWindowThread(async () =>
    {
        List<string> asked = [];
        List<(ScreenAction, string)> done = [];
        var state = Overviews().Single(o => o.Name == "delete-key").State;
        state = state with { Recordings = state.Recordings with { Streams = [new(RecordingPageTests.Stream(Engine.Channels.StreamState.NotReady, 7), "kofe_i_kod")] } };
        var window = new MainWindow(() => state, Palette.Light) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, ShowActivated = false, ShowInTaskbar = false, Explorer = asked.Add, Data = @"D:\Primer\data", Do = Do };
        window.Show();
        await Until(() => Buttons(window).Any());
        window.UpdateLayout();
        CollectionAssert.AreEqual(new[] { "Пауза", "Проверить ещё раз", "Не обрабатывать эту запись", "Подробнее", "Открыть папку", "Что занимает место" }, Buttons(window).Select(b => b.Content).OfType<string>().ToList());
        Click(Buttons(window).Single(b => b.Content is "Открыть папку"));
        CollectionAssert.AreEqual(new[] { "\"D:\\Primer\\secrets\"" }, asked);
        Click(Buttons(window).Single(b => b.Content is "Проверить ещё раз"));
        Click(Buttons(window).Single(b => b.Content is "Не обрабатывать эту запись"));
        Click(Buttons(window).Single(b => b.Content is "Подробнее"));
        await Until(() => Texts(window).Any(t => t.Text == "Запись не готова")); // the screen of a stream
        window.UpdateLayout();
        foreach (var action in new[] { ScreenAction.CheckAgain, ScreenAction.DoNotProcess })
            Click(Below(window.Place).OfType<Button>().Single(b => b.DataContext is ActionButton one && one.Action == action));
        CollectionAssert.AreEqual(new[] { ScreenAction.CheckAgain, ScreenAction.DoNotProcess, ScreenAction.CheckAgain, ScreenAction.DoNotProcess }.Select(a => (a, "stream 7")).ToList(), done);
        done.Clear();

        state = Overviews().Single(o => o.Name == "affairs").State;
        window.Sections.SelectedIndex = -1;
        window.Sections.SelectedIndex = 0;
        await Until(() => Buttons(window).Any(b => b.Content is "Показать ещё 3"));
        CollectionAssert.AreEqual(new[] { "Пауза", "Открыть настройки", "Повторить все", "Показать", "Повторить", "Подробнее", "Показать ещё 3", "Что занимает место" }, Buttons(window).Select(b => b.Content).OfType<string>().ToList());
        var show = Buttons(window).Single(b => b.Content is "Показать");
        show.Focus();
        var rows = Buttons(window).Count();
        Click(show);
        window.UpdateLayout();
        Assert.AreEqual((rows + 2, "Свернуть", true), (Buttons(window).Count(), show.Content, show.IsFocused));
        Click(Buttons(window).Single(b => b.Content is "Показать ещё 3"));
        window.UpdateLayout();
        Click(Buttons(window).Single(b => b.Content is "Проверить ещё раз"));
        asked.Clear();
        Click(Buttons(window).Single(b => b.Content is "Открыть папку"));
        CollectionAssert.AreEqual(new[] { "\"D:\\Primer\\data\"" }, asked);
        var retry = Buttons(window).Single(b => b.Content is "Повторить все");
        retry.Focus();
        Click(retry);
        CollectionAssert.AreEqual(new[] { (ScreenAction.CheckAgain, "1000000005"), (ScreenAction.Retry, "1000000001"), (ScreenAction.Retry, "1000000002") }, done);
        state = state with { Recordings = state.Recordings with { Items = [.. state.Recordings.Items.Skip(2)] } };
        await window.RefreshAsync(); // the affair is gone, the focus is not (UI-7)
        await Until(() => !Buttons(window).Any(b => b.Content is "Повторить все"));
        Assert.AreSame(((App.Screens.OverviewScreen)window.Place.Content).Heading, FocusManager.GetFocusedElement(window));

        done.Clear();
        Click(Buttons(window).Single(b => b.Content is "Пауза"));
        state = state with { Paused = true };
        await window.RefreshAsync();
        await Until(() => Buttons(window).Any(b => b.Content is "Снять паузу"));
        Click(Buttons(window).Single(b => b.Content is "Снять паузу"));
        CollectionAssert.AreEqual(new[] { (ScreenAction.Pause, ""), (ScreenAction.Resume, "") }, done);

        Click(Buttons(window).Single(b => b.Content is "Открыть настройки"));
        Assert.IsInstanceOfType<App.Screens.SettingsScreen>(window.Place.Content);
        window.MayClose = true;
        window.Close();

        Task<string?> Do(ScreenAction action, string recording)
        {
            done.Add((action, recording));
            return Task.FromResult<string?>(null);
        }
    });

    /// <summary>UI-7: a refresh moves neither the page nor the focus, not even to another recording. The base is read on another thread.</summary>
    [TestMethod]
    public void Ui7_ARefreshLeavesThePlaceAndTheFocus() => OnWindowThread(async () =>
    {
        var me = Environment.CurrentManagedThreadId;
        var (state, own) = (State(), false);
        var window = Make(() =>
        {
            own |= Environment.CurrentManagedThreadId == me;
            return state;
        });
        window.Height = 480;
        window.Show();
        await Until(() => Buttons(window).Any());
        window.UpdateLayout();
        window.Scroll.ScrollToVerticalOffset(200);
        var row = Buttons(window).Single(b => b.DataContext is OverviewRow { Title: "Обзор настольных игр" });
        FocusManager.SetFocusedElement(window, row);
        window.UpdateLayout();
        var place = window.Scroll.VerticalOffset;
        Assert.IsGreaterThan(100, place);

        // The going one has moved, a new one is above, the words of this one are other.
        var items = state.Recordings.Items.ToList();
        items[0] = RecordingPageTests.With(items[0], r => r with { Chat = "yes" });
        items.Add(OverviewTests.Numbered(9, RecordingPageTests.Item(StepName.Render, StepState.Done)));
        state = state with { Recordings = state.Recordings with { Items = items, Going = new(3, new(9600, 15120)) } };
        await window.RefreshAsync();
        window.UpdateLayout();
        Assert.IsTrue(Texts(window).Any(t => WordsOf(t).StartsWith("Распознаётся речь: 2 ч 40 мин из 4 ч 12 мин")));
        Assert.AreSame(row, FocusManager.GetFocusedElement(window));
        Assert.AreEqual(("1000000001", "Готово: 10 клипов", true), row.DataContext is OverviewRow now ? (now.Id, now.State, row.IsVisible) : default);
        Assert.AreEqual(place, window.Scroll.VerticalOffset);
        Assert.IsFalse(own);
        window.MayClose = true;
        window.Close();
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

        Click(Named("Все шаги этой записи"));
        await Until(() => Shows("Пока она включена, записи не обрабатываются."));
        fail = true;
        Click(Named("Снять паузу"));
        await Until(() => window.Said.IsVisible && window.SaidWords.Text == "не вышло");
        fail = false;
        Click(Named("Снять паузу"));
        await Until(() => !window.Said.IsVisible && !Shows("Пауза"));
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
        using (var tray = new Tray(() => true, () => { }, () => { }, () => session.Paused, asked.Add))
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

    /// <summary>INB-9: the one button opens «Клипы»; without channels too; a row opens its recording at the top. UI-12: "back" leads to the overview.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(560, 480)]
    public void Inb9_TheOverviewLeadsToTheClips(int width, int height) => OnWindowThread(async () =>
    {
        var state = ClipsPageTests.Full();
        var window = MakeClips(() => state, new ManualTime(), new DrawnPlayer());
        (window.Width, window.Height) = (width, height);
        window.Show();
        await Until(() => Buttons(window).Any(b => b.Content is "Разобрать клипы: 9"));
        window.UpdateLayout();
        if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } folder)
            Shoot(window, Path.Combine(folder, $"overview-clips-{width}x{height}.png"));
        Assert.IsFalse(Buttons(window).Any(b => b.Content is "Смотреть клипы"));
        Click(Buttons(window).Single(b => b.Content is "Разобрать клипы: 9"));
        Assert.IsTrue(window.Place.Content is App.Screens.ClipsScreen { IsFirst: true } && window.Sections.SelectedIndex == 1);
        await Until(() => Texts(window).Any(t => t.Text == "Чай остыл"));

        Back(window);
        await Until(() => Buttons(window).Any(b => b.DataContext is OverviewRow));
        Click(Buttons(window).First(b => b.DataContext is OverviewRow));
        await Task.Delay(300);
        Assert.AreEqual((true, 0.0), (window.Place.Content is App.Screens.RecordingScreen, window.Scroll.VerticalOffset));

        Back(window);
        state = state with { Channels = new([]) };
        await window.RefreshAsync();
        await Until(() => Texts(window).Any(t => t.Text == "Добавьте первый канал"));
        Assert.IsTrue(Buttons(window).Any(b => b.Content is "Разобрать клипы: 9"));
        state = ClipsPageTests.State();
        await window.RefreshAsync();
        await Until(() => !Buttons(window).Any(b => b.Content is string words && words.StartsWith("Разобрать")));
        window.MayClose = true;
        window.Close();
    });

    /// <summary>NOTE-10: to the block of publishing at once, and to the very clip that is unclear.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(560, 480)]
    public void Note10_TheButtonsLeadToWhereItIsSolved(int width, int height) => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using var service = new FakeZernio();
        await using var session = OpenForPublishing(bench, service);
        var state = OverviewTests.Cases().Single(c => c.Title == "Публикация в TikTok остановлена и ждёт вас").State;
        var window = OfSettings(session, [], () => state);
        (window.Width, window.Height) = (width, height);
        window.Show();
        await Until(() => Buttons(window).Any(b => b.Content is "Открыть настройки"));
        Click(Buttons(window).Single(b => b.Content is "Открыть настройки"));
        var block = ((App.Screens.SettingsScreen)window.Place.Content).Publish;
        window.UpdateLayout();
        Assert.IsTrue(block.Heading.IsFocused);
        await Until(() => block.TranslatePoint(default, window.Scroll).Y is >= 0 and < 60);
        Assert.AreEqual(3, window.Sections.SelectedIndex);

        state = ClipsPageTests.Published(ClipsPageTests.Full());
        Back(window);
        await Until(() => Buttons(window).Any(b => b.Content is "Открыть клип"));
        Click(Buttons(window).Single(b => b.Content is "Открыть клип"));
        var screen = (App.Screens.ClipsScreen)window.Place.Content;
        window.UpdateLayout();
        Assert.AreEqual((true, true, 1), (screen.CameOut.IsVisible, screen.DidNot.IsVisible, window.Sections.SelectedIndex));
        Assert.IsTrue(Texts(window).Any(t => t.Text == "Паяем провод"));
        window.MayClose = true;
        window.Close();
    });

    /// <summary>UI-7: the same for a row inside an open affair, when the affair and its other rows change.</summary>
    [TestMethod]
    public void Ui7_ARefreshLeavesTheFocusInAnOpenAffair() => OnWindowThread(async () =>
    {
        ScreenState Failed(params int[] numbers) => OverviewTests.State([.. numbers.Select(n => OverviewTests.Numbered(n, RecordingPageTests.Item(StepName.Speech, StepState.Failed, "x", 3)))]);
        var state = Failed(1, 2);
        var window = Make(() => state);
        window.Show();
        await Until(() => Buttons(window).Any());
        Click(Buttons(window).Single(b => b.Content is "Показать"));
        window.UpdateLayout();
        var row = Buttons(window).First(b => b.DataContext is OverviewRow { Id: "1000000002" });
        FocusManager.SetFocusedElement(window, row);
        state = Failed(1, 2, 3);
        await window.RefreshAsync();
        window.UpdateLayout();
        Assert.IsTrue(Texts(window).Any(t => t.Text == "Речь не распозналась: 3 записи"));
        Assert.AreSame(row, FocusManager.GetFocusedElement(window));
        Assert.AreEqual(("1000000002", true), row.DataContext is OverviewRow now ? (now.Id, row.IsVisible) : default);
        window.MayClose = true;
        window.Close();
    });

    [TestMethod]
    public void Ui4_OnlyWhatIsWrittenIsInTheMenu() => OnWindowThread(() =>
    {
        var window = Make(() => State());
        window.Show();
        window.UpdateLayout();
        CollectionAssert.AreEqual(new[] { "Обзор", "Клипы", "Каналы", "Настройки" }, window.Sections.Items.Cast<App.MenuItem>().Select(i => i.Name).ToList());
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

    /// <summary>The size of the text comes from Windows and changes without a restart; the registry here is invented.</summary>
    [TestMethod]
    public void Ui2_TheSizeOfTheTextIsThatOfWindows() => OnWindowThread(async () =>
    {
        object? percent = 150;
        var read = Theme.Read;
        Theme.Read = (key, name, other) => name == "TextScaleFactor" ? percent : read(key, name, other);
        try
        {
            var window = new MainWindow(() => State())
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -5000,
                ShowActivated = false,
                ShowInTaskbar = false,
                Width = 1120,
            };
            window.Show();
            window.UpdateLayout();
            Assert.AreEqual((21.0, Dock.Top), Now()); // UI-3: with such a text the window is narrow
            foreach (var (now, size, menu) in new (object?, double, Dock)[] { (100, 14, Dock.Left), (225, 31.5, Dock.Top), (null, 14, Dock.Left), (900, 31.5, Dock.Top) })
            {
                percent = now;
                Microsoft.Win32.SystemEvents.InvokeOnEventsThread(() => EnumThreadWindows(GetCurrentThreadId(), (own, _) => SendMessage(own, 0x001A, 0, 0) is var _, 0)); // WM_SETTINGCHANGE, only to this process
                await Until(() => Now() == (size, menu));
            }

            window.MayClose = true;
            window.Close();

            (double, Dock) Now() => ((double)window.FindResource("F14"), DockPanel.GetDock(window.MenuPlace));
        }
        finally
        {
            Theme.Read = read;
        }
    });

    private delegate bool OfWindow(nint window, nint parameter);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, OfWindow each, nint parameter);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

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

    /// <summary>The same while the mouse button is down, whatever it holds.</summary>
    [TestMethod]
    public void Ui7_NothingIsRedrawnUnderAHeldMouseButton() => OnWindowThread(async () =>
    {
        var channel = "first";
        var window = Make(() => State(channel));
        window.Show();
        await Until(() => Shows("first"));
        window.Timer.Stop(); // every look is asked for here
        Mouse.Capture((IInputElement)window.Place.Content); // or WPF does not ask about the buttons: the mouse is elsewhere
        Hold(true);
        try
        {
            Assert.AreEqual(MouseButtonState.Pressed, Mouse.LeftButton);
            channel = "second";
            await window.RefreshAsync();
            Assert.IsTrue(Shows("first"));
            Hold(false);
            await Until(() =>
            {
                _ = window.RefreshAsync(); // skipped while the timer is still reading
                return Shows("second");
            });
        }
        finally
        {
            Hold(false);
            Mouse.Capture(null);
        }

        window.MayClose = true;
        window.Close();

        bool Shows(string name)
        {
            window.UpdateLayout();
            return Texts(window).Any(t => t.Text == $"Обрабатывается стрим {name}");
        }

        // What this thread knows of the keys; the real mouse and the other programs are not touched.
        static void Hold(bool isDown)
        {
            var keys = new byte[256];
            keys[1] = (byte)(isDown ? 0x80 : 0); // VK_LBUTTON
            Assert.IsTrue(SetKeyboardState(keys));
        }
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] keys);

    /// <summary>UI-7: everything a screen reader comes to has words of its own.</summary>
    private static void EverythingHasAName(MainWindow window, string where)
    {
        window.UpdateLayout();
        List<string> nameless = [];
        Look(UIElementAutomationPeer.CreatePeerForElement(window));
        Assert.IsEmpty(nameless, $"{where}: {string.Join("; ", nameless)}");

        void Look(AutomationPeer peer)
        {
            if (peer.GetAutomationControlType() is AutomationControlType.ScrollBar or AutomationControlType.Thumb)
                return; // parts of a control of Windows
            if (peer is UIElementAutomationPeer { Owner.IsVisible: false })
                return;
            peer.ResetChildrenCache();
            var isSilent = peer is TextBlockAutomationPeer { Owner: TextBlock { Text: "" } } || peer.GetAutomationControlType() is AutomationControlType.Pane or AutomationControlType.Custom && !peer.IsKeyboardFocusable(); // a place for the others, nothing of its own
            if (peer.IsControlElement() && !isSilent && (peer.GetName() is var name && string.IsNullOrWhiteSpace(name) || name.Contains("ClipForge.") || name.Contains("System.") || name.Contains(" { "))) // a type or a record instead of words
                nameless.Add($"{peer.GetAutomationControlType()} {peer.GetClassName()} {peer.GetAutomationId()} '{name}'");
            foreach (var below in peer.GetChildren() ?? [])
                Look(below);
        }
    }

    /// <summary>UI-12: a screen is opened anew: what was unfolded is folded.</summary>
    [TestMethod]
    public void Ui12_TheListsAreFoldedAfterBack() => OnWindowThread(async () =>
    {
        var state = Overviews().Single(o => o.Name == "quiet").State;
        var window = Make(() => state);
        window.Show();
        await Until(() => Rows() > 0);
        var few = Rows();
        Click(Buttons(window).Single(b => b.Content is string words && words.StartsWith("Показать")));
        Assert.IsGreaterThanOrEqualTo(10, Rows());
        window.Sections.SelectedIndex = 3;
        Back(window);
        await window.RefreshAsync();
        Assert.IsLessThan(10, few);
        Assert.AreEqual(few, Rows());
        window.MayClose = true;
        window.Close();

        int Rows() => Buttons(window).Count(b => b.DataContext is OverviewRow);
    });

    /// <summary>UI-12: the menu of a field, opened by its key, holds the screen until it is closed.</summary>
    [TestMethod]
    public void Ui12_AnOpenMenuHoldsTheScreen() => OnWindowThread(async () =>
    {
        var window = Make(() => State() with { ClipLength = new(180, []) });
        window.Show();
        window.Sections.SelectedIndex = 3;
        var screen = (App.Screens.SettingsScreen)window.Place.Content;
        var input = screen.ClipLength.Field.Input;
        await Until(() => input.Text == "180");
        window.UpdateLayout();
        input.Focus();
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        SendMessage(handle, 0x0100, 0x5D, 0); // WM_KEYDOWN, VK_APPS
        SendMessage(handle, 0x0101, 0x5D, 0); // WM_KEYUP
        await Until(() => Mouse.Captured is ContextMenu { IsOpen: true });
        var menu = (ContextMenu)Mouse.Captured;
        Back(window);
        Assert.AreSame(screen, window.Place.Content);
        menu.IsOpen = false;
        await Until(() => Mouse.Captured is null);
        Back(window);
        Assert.IsInstanceOfType<App.Screens.OverviewScreen>(window.Place.Content);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>UI-12: a stream without a recording that is gone is passed by too.</summary>
    [TestMethod]
    public void Ui12_AGoneStreamIsPassedBy() => OnWindowThread(async () =>
    {
        var state = Overviews().Single(o => o.Name == "not-ready").State;
        var window = Make(() => state);
        window.Show();
        await Until(() => Buttons(window).Any(b => b.Content is "Подробнее"));
        Click(Buttons(window).Single(b => b.Content is "Подробнее"));
        Assert.IsInstanceOfType<App.Screens.RecordingScreen>(window.Place.Content);
        window.Sections.SelectedIndex = 3;
        Back(window);
        Assert.IsInstanceOfType<App.Screens.RecordingScreen>(window.Place.Content); // while it is there
        Forward(window);
        state = state with { Recordings = state.Recordings with { Streams = [] } };
        await window.SaveAsync(null, _ => null!); // it is read anew, and not by the timer that has begun before
        Back(window);
        Assert.IsInstanceOfType<App.Screens.OverviewScreen>(window.Place.Content);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>UI-12: the history, a question, a recording that is gone.</summary>
    [TestMethod]
    public void Ui12_BackAndForward() => OnWindowThread(async () =>
    {
        var state = State();
        var window = Make(() => state);
        window.Show();
        await Until(() => Buttons(window).Any(b => b.DataContext is OverviewRow));
        Back(window);
        Forward(window);
        Assert.AreEqual("Overview, 0", Now()); // nowhere to go

        OpenRow();
        Assert.AreEqual("Recording, 0", Now());
        var title = Heading();
        Back(window);
        Assert.AreEqual("Overview, 0", Now());
        Forward(window);
        Assert.AreEqual(("Recording, 0", title), (Now(), Heading()));
        Forward(window);
        Assert.AreEqual("Recording, 0", Now());

        window.Sections.SelectedIndex = 3;
        Back(window);
        Assert.AreEqual("Recording, 0", Now()); // the section in the menu too, and the choice made by "back" is not a new way
        Back(window);
        Forward(window);
        Forward(window);
        Assert.AreEqual("Settings, 3", Now());

        Back(window); // a new way forgets "forward"
        Back(window);
        window.Sections.SelectedIndex = 3;
        Forward(window);
        Assert.AreEqual("Settings, 3", Now());
        Back(window);
        Assert.AreEqual("Overview, 0", Now());
        Back(window);
        Assert.AreEqual("Overview, 0", Now());

        // UI-9: a question stays until it is answered.
        OpenRow(r => r.Title == "Собираем бота с нуля");
        var recording = (App.Screens.RecordingScreen)window.Place.Content;
        Click(recording.Ask);
        Back(window);
        Assert.AreSame(recording, window.Place.Content);
        Assert.IsTrue(recording.Question.IsVisible);
        Click(recording.Keep);
        Mouse.Capture(recording); // something is dragged
        Back(window);
        Assert.AreSame(recording, window.Place.Content);
        Mouse.Capture(null);
        Back(window);
        Assert.AreEqual("Overview, 0", Now());

        // The recording between the two screens is gone: it is passed by.
        Forward(window);
        window.Sections.SelectedIndex = 3;
        Back(window);
        Back(window);
        state = state with { Recordings = state.Recordings with { Items = [] } };
        await Until(() =>
        {
            window.UpdateLayout();
            return !Buttons(window).Any(b => b.DataContext is OverviewRow);
        });
        Forward(window);
        Assert.AreEqual("Settings, 3", Now());
        Back(window);
        Assert.AreEqual("Overview, 0", Now());
        window.MayClose = true;
        window.Close();

        string Now() => $"{window.Place.Content.GetType().Name.Replace("Screen", "")}, {window.Sections.SelectedIndex}";
        string Heading()
        {
            window.UpdateLayout(); // the text is bound
            return ((App.Screens.RecordingScreen)window.Place.Content).Heading.Text;
        }

        void OpenRow(Func<OverviewRow, bool>? which = null)
        {
            window.UpdateLayout();
            Click(Buttons(window).First(b => b.DataContext is OverviewRow row && (which is null || which(row))));
            window.UpdateLayout();
        }
    });

    /// <summary>UI-12: what Windows sends for a side button and for a key; one press is one step. Backspace is not "back".</summary>
    [TestMethod]
    public void Ui12_OnePressIsOneStep() => OnWindowThread(async () =>
    {
        var window = Make(() => State());
        window.Show();
        for (var i = 1; i < 6; i++) // in turns: two steps would lead to the same section
            window.Sections.SelectedIndex = i % 2 * 2;
        await window.RefreshAsync();
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        window.Sections.Focus();

        Send(0x020B, 1 << 16, 0); // WM_XBUTTONDOWN, XBUTTON1
        Send(0x020C, 1 << 16, 0); // WM_XBUTTONUP: Windows itself makes WM_APPCOMMAND of it
        Assert.AreEqual(0, window.Sections.SelectedIndex);
        Send(0x020B, 2 << 16, 0);
        Send(0x020C, 2 << 16, 0);
        Assert.AreEqual(2, window.Sections.SelectedIndex);
        Send(0x0319, handle, 1 << 16); // WM_APPCOMMAND, APPCOMMAND_BROWSER_BACKWARD: a key or the program of the mouse
        Assert.AreEqual(0, window.Sections.SelectedIndex);
        Send(0x0319, handle, 2 << 16);
        Assert.AreEqual(2, window.Sections.SelectedIndex);

        // Posted, so that the character follows as from a keyboard: the menu would search by it.
        foreach (var focus in new[] { (UIElement)window.Sections.ItemContainerGenerator.ContainerFromIndex(1), window.Sections })
        {
            focus.Focus();
            PostMessage(handle, 0x0100, 0x08, 0); // WM_KEYDOWN, VK_BACK
            await Task.Delay(300);
            Assert.AreEqual(2, window.Sections.SelectedIndex);
        }

        Assert.AreEqual((0, 0), (NavigationCommands.BrowseBack.InputGestures.Count, NavigationCommands.BrowseForward.InputGestures.Count)); // Shift+Backspace is "forward" in WPF
        window.MayClose = true;
        window.Close();

        void Send(int message, nint w, nint l) => SendMessage(handle, message, w, l);
    });

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint w, nint l);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, int message, nint w, nint l);

    /// <summary>UI-12, UI-8: "back" from a field that is still being typed in.</summary>
    [TestMethod]
    public void Ui12_WhatWasTypedIsSaved() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        var window = new MainWindow(session.Read, Palette.Light)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Change = session.Change,
        };
        window.Show();
        window.Sections.SelectedIndex = 3;
        var input = ((App.Screens.SettingsScreen)window.Place.Content).ClipLength.Field.Input;
        await Until(() => input.Text == "180");
        window.UpdateLayout();
        input.Focus();
        Assert.IsTrue(input.IsKeyboardFocused);
        input.Text = "60";
        Back(window);
        Assert.IsInstanceOfType<App.Screens.OverviewScreen>(window.Place.Content);
        await Until(() => window.Said.IsVisible);
        Assert.AreEqual("Сохранено", window.SaidWords.Text);
        Assert.AreEqual(60, bench.Look(d => CommonSettings.Read(d.Connection)).MaxLength);
        Assert.IsNotInstanceOfType<TextBox>(FocusManager.GetFocusedElement(window)); // or nothing would be refreshed any more
        window.MayClose = true;
        window.Close();
    });

    private static void Back(MainWindow window) => NavigationCommands.BrowseBack.Execute(null, (IInputElement)window.Place.Content);

    private static void Forward(MainWindow window) => NavigationCommands.BrowseForward.Execute(null, (IInputElement)window.Place.Content);

    private static void NothingIsCut(MainWindow window)
    {
        foreach (var text in Texts(window).Where(t => t.Text != ""))
        {
            Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, text.TransformToAncestor(window.Shell).TransformBounds(new Rect(text.RenderSize)).Right, text.Text);
            Assert.IsNull(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(text), $"cut: {text.Text}");
        }
    }

    private static IEnumerable<System.Windows.Controls.Primitives.ButtonBase> Buttons(MainWindow window)
    {
        window.UpdateLayout(); // the rows of a list appear only with the layout, later than the text around them
        return Below(window.Place).OfType<System.Windows.Controls.Primitives.ButtonBase>().Where(b => b.IsVisible);
    }

    /// <summary>Also of a text of several parts.</summary>
    private static string WordsOf(TextBlock text) => new System.Windows.Documents.TextRange(text.ContentStart, text.ContentEnd).Text;

    private static void Click(UIElement button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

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
        var over = new TaskCompletionSource();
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
                    Keyboard.ClearFocus(); // KeyboardDevice of the thread keeps the window that had the focus last
                }
            });
            Dispatcher.Run();
            over.SetResult();
            // Join, not Sleep: it answers COM calls, or the finalizer waits for this thread forever and nothing unmanaged is freed.
            Thread.CurrentThread.Join(); // a window thread that ends can crash the process: dotnet/wpf#11785; to remove when it is fixed
        });
        thread.IsBackground = true; // it does not hold the exit
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        over.Task.Wait();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }
}
