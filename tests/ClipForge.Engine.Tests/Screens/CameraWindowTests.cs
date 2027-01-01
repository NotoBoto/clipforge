using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipForge.App;
using ClipForge.App.Screens;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Processes;
using Place = ClipForge.Engine.Channels.Rect;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>The screen of the camera (CAM-3…CAM-12) with the real base; instead of ffmpeg a command file that copies a drawn frame.</summary>
public partial class WindowTests
{
    private const int CameraLength = 14400; // the scenes are at 900, 2700, 4500…
    private static readonly Place DrawnWindow = new(40, 700, 480, 340);

    private static async Task<Bench> CameraBenchAsync()
    {
        var bench = new Bench();
        await bench.FillAsync("""{"name": "channel_one"}""");
        await bench.DoAsync("run");
        using var database = bench.Folder.Open();
        database.Write(_ => { database.Connection.Execute("UPDATE recordings SET title = 'Готовим и болтаем', length_s = $length, stream_started_at = '2026-12-25T16:05:00.000Z'", ("$length", CameraLength)); });
        PutFrames(bench);
        return bench;
    }

    /// <summary>Instead of FFmpeg: a frame for every scene of a recording of <see cref="CameraLength"/>.</summary>
    private static void PutFrames(Bench bench)
    {
        var root = bench.Folder.Data.Root;
        for (var i = 0; i < 8; i++)
            File.WriteAllBytes(Path.Combine(root, $"{900 + 1800 * i}.bgr"), Drawing(i % 4 == 2, i % 4 != 3));
        File.WriteAllBytes(Path.Combine(root, "5000.bgr"), Drawing(false, true));
        File.WriteAllText(Path.Combine(root, "copy.cmd"), $"""
            @set at=%6
            @if not exist "{root}\%at%.bgr" set at=900
            :next
            @if not "%~2"=="" (shift & goto next)
            @copy /y "{root}\%at%.bgr" "%~1" >nul
            """.ReplaceLineEndings("\r\n"));
        File.WriteAllText(Path.Combine(root, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { ffmpeg = Path.Combine(root, "copy.cmd") }));
    }

    /// <summary>A made-up streamer in a window or on the whole frame, or only a made-up page.</summary>
    private static byte[] Drawing(bool isFace, bool hasWindow)
    {
        var visual = new DrawingVisual();
        using (var canvas = visual.RenderOpen())
        {
            canvas.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xDC, 0xE5, 0xEA)), null, new(0, 0, 1920, 1080));
            for (var i = 0; i < 9; i++)
                canvas.DrawRectangle(Brushes.SlateGray, null, new(620, 90 + i * 100, 1100 - i % 3 * 200, i == 0 ? 70 : 34));
            if (isFace)
                Streamer(new(0, 0, 1920, 1080));
            else if (hasWindow)
                Streamer(new(DrawnWindow.X, DrawnWindow.Y, DrawnWindow.Width, DrawnWindow.Height));

            void Streamer(Rect at)
            {
                canvas.PushClip(new RectangleGeometry(at));
                canvas.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x4B, 0x63, 0x77)), null, at);
                Point On(double x, double y) => new(at.X + x * at.Width, at.Y + y * at.Height);
                canvas.DrawEllipse(Brushes.DarkSlateGray, null, On(0.5, 1), at.Height * 0.5, at.Height * 0.35);
                canvas.DrawEllipse(Brushes.BurlyWood, null, On(0.5, 0.45), at.Height * 0.24, at.Height * 0.3);
                foreach (var x in new[] { 0.45, 0.55 })
                    canvas.DrawEllipse(Brushes.Black, null, On(x, 0.4), at.Height * 0.03, at.Height * 0.03);
                canvas.Pop();
            }
        }

        var picture = new RenderTargetBitmap(1920, 1080, 96, 96, PixelFormats.Pbgra32);
        picture.Render(visual);
        var bytes = new byte[Picture.Stride * Picture.Height];
        new FormatConvertedBitmap(picture, PixelFormats.Bgr24, null, 0).CopyPixels(bytes, Picture.Stride, 0);
        return bytes;
    }

    private static CameraDesk Desk(Bench bench, Helpers helpers, Action? onSaved = null) => new(bench.Folder.Data, helpers, new ManualTime(), null) { OnSaved = onSaved ?? (() => { }) };

    private static async Task<CameraScreen> OpenCameraAsync(Bench bench, MainWindow window, CameraDesk desk)
    {
        window.OpenCamera(desk, bench.Channel);
        var screen = (CameraScreen)window.Place.Content;
        await Until(() => screen.Work.IsVisible);
        window.UpdateLayout();
        return screen;
    }

    private static void Draw(CameraScreen screen, int x1, int y1, int x2, int y2) => Draw(screen.Frame, x1, y1, x2, y2);

    private static void Draw(FrameView frame, int x1, int y1, int x2, int y2)
    {
        var scale = frame.ActualWidth / Picture.Width;
        frame.Down(new(x1 * scale, y1 * scale));
        frame.Move(new(x2 * scale, y2 * scale));
        frame.Up();
    }

    private static Button Foot(CameraScreen screen, string text)
    {
        screen.Foot.UpdateLayout();
        return Below(screen.Foot).OfType<Button>().Single(b => b.Content is string words && words == text);
    }

    /// <param name="desk">Its clock is moved by hand: CAM-8.</param>
    private static async Task AnswerAsync(CameraDesk desk, CameraScreen screen, string text)
    {
        ((ManualTime)desk.Clock).Add(TimeSpan.FromSeconds(0.9));
        await System.Windows.Threading.Dispatcher.Yield(); // the words of new buttons come with the next turn
        Click(Foot(screen, text));
        await System.Windows.Threading.Dispatcher.Yield();
    }

    /// <summary>UI-3 and CAM-8: every state at every size; no answer is ever where "Сохранить" is.</summary>
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Cam8_Ui3_TheCameraAtEverySize(int width, int height) => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
                desk.Save(desk.Read(bench.Channel)!.ChannelId, null);
                var window = Make(() => State(), palette, textScale);
                (window.Width, window.Height) = (width, height);
                window.Show();
                var screen = await OpenCameraAsync(bench, window, desk);
                var (saves, answers) = (new List<Rect>(), new List<Rect>());
                Look("ask");
                Draw(screen, 45, 705, 515, 1035);
                Look("drawn");
                Draw(screen, 280, 700, 280, 700);
                Look("side");
                Draw(screen, 520, 870, 600, 870);
                Look("missing");
                await AnswerAsync(desk, screen, "Верно");
                await AnswerAsync(desk, screen, "Добавить рамку");
                Look("added");
                Click(Thumb(3));
                Look("ask-face");
                await AnswerAsync(desk, screen, "Лицо и так на весь кадр");
                await AnswerAsync(desk, screen, "Здесь окошка нет");
                Click(Thumb(3));
                Look("face");
                Click(Thumb(4));
                Look("screen");
                Click(Thumb(1));
                Look("right");
                screen.Seek.Value = 5000;
                await Until(() => screen.Frame.Opacity == 1);
                Look("slider");
                await AnswerAsync(desk, screen, "Вернуться к сценам");
                foreach (var n in new[] { 2, 5, 6, 7, 8 })
                {
                    Click(Thumb(n));
                    await AnswerAsync(desk, screen, "Здесь окошка нет");
                }

                Look("sum", hasSave: true);
                window.Scroll.ScrollToBottom();
                window.UpdateLayout();
                NothingIsCut(window);
                await AnswerAsync(desk, screen, "Отметить баннеры");
                Look("banners");
                Click(Thumb(4)); // one list with other scenes
                Draw(screen, 700, 100, 1500, 240);
                Draw(screen, 700, 500, 1300, 600);
                await Until(() => screen.Banners.Items.Count == 2);
                window.UpdateLayout();
                Click(Below(screen.Banners).OfType<System.Windows.Controls.Primitives.ToggleButton>().Last());
                Look("banners-drawn");
                var tags = VisualTreeHelper.GetDrawing(screen.Frame).Children.OfType<GeometryDrawing>()
                    .Where(d => d.Brush is SolidColorBrush { Color: { R: 0x7D, G: 0xE3, B: 0xFF } }).Select(d => d.Bounds).ToList();
                Assert.HasCount(2, tags);
                Assert.IsFalse(tags[0].IntersectsWith(tags[1]), $"{textScale}: the tag of one banner is over the tag of another one");
                await AnswerAsync(desk, screen, "Верно, размывать");
                Look("banners-next"); // the second scene of a common list
                Draw(screen, 1000, 800, 1500, 900);
                await AnswerAsync(desk, screen, "Закончить с баннерами");
                Look("finish");
                await AnswerAsync(desk, screen, "Размывать так: 2 места");
                Look("sum-banners", hasSave: true);
                // CAM-9: the longest words: a place confirmed on seven scenes is spoiled on the eighth, whose kind the program has told.
                await desk.One.WaitAsync(); // what the screen is still saving would be written over this draft
                desk.One.Release();
                var start = desk.Read(bench.Channel)!;
                var all = CameraDraft.New(start.Recording!, CameraLength);
                desk.Save(start.ChannelId, all with
                {
                    OnlyBanners = true,
                    LastWindow = 1,
                    Windows = [new(1, DrawnWindow)],
                    Scenes = [.. all.Scenes.Select((s, i) => s with { Answer = CameraAnswer.Right, Window = 1, Place = DrawnWindow, IsGuessed = true, Seen = i < 7 ? "w1" : null })],
                    Lists = new Dictionary<string, BannerList> { ["w1"] = new([new(new(700, 100, 800, 140))], [new(new(700, 100, 800, 140))]) },
                });
                screen = await OpenCameraAsync(bench, window, desk);
                Draw(screen, 1100, 170, 1100, 400);
                Assert.AreEqual("Проверьте, что все баннеры закрыты целиком. Вы изменили место, подтверждённое на сценах 1, 2, 3, 4, 5, 6 и 7. Они откроются ещё раз. Включённые места размываются на всех сценах, где окошко стоит здесь же: 1, 2, 3, 4, 5, 6, 7 и 8. Если здесь это не так, возьмите другой кадр этой сцены.", screen.Below.Text);
                window.Said.Visibility = Visibility.Collapsed; // about the draft that was left, over the picture
                window.Scroll.ScrollToVerticalOffset(window.Scroll.VerticalOffset + screen.Question.TransformToAncestor(window.Scroll).Transform(new()).Y);
                Look("banners-longest");
                screen.Work.Visibility = Visibility.Collapsed; // the words instead of the frames
                screen.Message.Visibility = Visibility.Visible;
                (screen.MessageTitle.Text, screen.MessageText.Text) = (CameraMessage.Gone.Title, CameraMessage.Gone.Text);
                screen.Foot.Show(null);
                Look("gone", hasAnswers: false);
                Assert.IsFalse(saves.Any(s => answers.Any(a => Rect.Intersect(s, a) is { IsEmpty: false, Width: > 0, Height: > 0 })), "an answer of one state is where the save of another one is");
                window.MayClose = true;
                window.Close();

                Button Thumb(int n) => Below(screen.Thumbs).OfType<Button>().ElementAt(n - 1);

                void Look(string name, bool hasAnswers = true, bool hasSave = false)
                {
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } folder && palette != Palette.Contrast)
                    {
                        screen.Foot.Bar.BeginAnimation(UIElement.OpacityProperty, null);
                        Shoot(window, Path.Combine(folder, $"{width}x{height}-{textScale * 100:0}-{palette}", $"camera-{name}.png"));
                        window.Scroll.ScrollToBottom();
                        window.UpdateLayout();
                        if (name is "drawn" or "face" or "slider" or "sum" or "banners-drawn" or "sum-banners")
                            Shoot(window, Path.Combine(folder, $"{width}x{height}-{textScale * 100:0}-{palette}", $"camera-{name}-below.png"));
                        window.Scroll.ScrollToTop();
                        window.UpdateLayout();
                    }

                    NothingIsCut(window);
                    var save = Of(screen.Foot.SavePlace);
                    var real = new Button { Content = "Сохранить", Style = (Style)window.FindResource("Main"), FontSize = window.FontSize, FontFamily = window.FontFamily };
                    real.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                    Assert.IsGreaterThanOrEqualTo(real.DesiredSize.Width, save.Width, $"{name}: no room for the button");
                    Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, save.Right, name);
                    Assert.AreEqual(hasSave, screen.Foot.Keep.IsVisible, name);
                    var buttons = Below(screen.Foot).OfType<Button>().Where(b => b.IsVisible && b != screen.Foot.Keep).ToList();
                    saves.Add(save);
                    answers.AddRange(buttons.Select(Of));
                    Assert.AreEqual(hasAnswers, buttons.Count > 1, name);
                    foreach (var button in buttons)
                    {
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualHeight, Of(button).Bottom, $"{name}: {button.Content}");
                    }

                    if (hasAnswers && !hasSave)
                        Assert.IsLessThanOrEqualTo(window.Scroll.ActualHeight, screen.Frame.ActualHeight, $"{name}: the frame does not fit");
                }

                Rect Of(FrameworkElement of) => of.TransformToAncestor(window.Shell).TransformBounds(new Rect(of.RenderSize));
            }
    });

    /// <summary>CAM-14: the warning comes by itself, goes away when the frame is moved, and is in the sum; Python is a command file that knows one place.</summary>
    [TestMethod]
    [DataRow(1120, 740, 1)]
    [DataRow(560, 480, 1.5)]
    public void Cam14_AFrameThatTheLayoutWouldNotKnow(int width, int height, double textScale) => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        var root = bench.Folder.Data.Root;
        File.WriteAllText(Path.Combine(root, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { ffmpeg = Path.Combine(root, "copy.cmd"), python = Path.Combine(root, "python.cmd") }));
        File.WriteAllText(Path.Combine(root, "python.cmd"), $"""
            @set seen=00000000
            @findstr /r /c:"^ *{DrawnWindow.Y}," "%~4" >nul && set seen=11111111
            @<nul set /p=%seen%>"%~dpn4.kind"
            @exit 0
            """.ReplaceLineEndings("\r\n"));
        var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
        var window = Make(() => State(), textScale: textScale);
        (window.Width, window.Height) = (width, height);
        window.Show();
        var screen = await OpenCameraAsync(bench, window, desk);
        Assert.IsFalse(screen.Off.IsVisible);
        Draw(screen, 45, 705, 515, 1035); // it goes to the edge
        for (var i = 0; i < 10; i++)
            Press(Key.Down);
        window.UpdateLayout();
        Assert.IsFalse(screen.Off.IsVisible);
        var was = Pressed();
        await Until(() => screen.Off.IsVisible);
        window.UpdateLayout();
        CollectionAssert.AreEqual(was, Pressed()); // it comes late: nothing goes from under the mouse
        Shot("frame");
        for (var i = 0; i < 10; i++)
            Press(Key.Up);
        Assert.IsFalse(screen.Off.IsVisible);
        for (var i = 0; i < 10; i++)
            Press(Key.Down);
        await Until(() => screen.Off.IsVisible);
        await AnswerAsync(desk, screen, "Верно");
        for (var i = 0; i < 7; i++)
            await AnswerAsync(desk, screen, "Здесь окошка нет");
        Assert.IsTrue(screen.Sum.IsVisible);
        Assert.AreEqual(CameraPage.Off, ((CameraNote)screen.Notes.Items[0]!).Title);
        Shot("sum");

        window.OpenCamera(desk, bench.Channel); // what was marked before, opened again
        screen = (CameraScreen)window.Place.Content;
        await Until(() => screen.Sum.IsVisible && screen.Notes.Items.Count > 0 && ((CameraNote)screen.Notes.Items[0]!).Title == CameraPage.Off);
        window.MayClose = true;
        window.Close();

        List<Rect> Pressed() => [.. new FrameworkElement[] { screen.Frame, screen.Links, screen.Thumbs, screen.Seek, screen.GiveUp }.Select(e => e.TransformToAncestor(screen).TransformBounds(new Rect(e.RenderSize)))];

        void Press(Key key) => screen.Frame.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, key) { RoutedEvent = Keyboard.KeyDownEvent });

        void Shot(string name)
        {
            window.UpdateLayout();
            NothingIsCut(window);
            if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is not { Length: > 0 } folder)
                return;
            screen.Foot.Bar.BeginAnimation(UIElement.OpacityProperty, null);
            Shoot(window, Path.Combine(folder, $"mark-off-{name}-{width}x{height}-{textScale * 100:0}.png"));
            if (name == "frame")
            {
                screen.Off.BringIntoView();
                window.UpdateLayout();
                Shoot(window, Path.Combine(folder, $"mark-off-{name}-below-{width}x{height}-{textScale * 100:0}.png"));
            }
        }
    });

    /// <summary>In a narrow window the answers of a drawn frame take one more row; the picture must not move before the mouse is let go.</summary>
    [TestMethod]
    public void Cam7_ThePictureStaysUnderTheHandThatDraws() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        var window = Make(() => State());
        (window.Width, window.Height) = (560, 480);
        window.Show();
        var screen = await OpenCameraAsync(bench, window, Desk(bench, new(TimeSpan.FromSeconds(5))));
        var was = Of();
        var scale = screen.Frame.ActualWidth / Picture.Width;
        screen.Frame.Down(new(45 * scale, 705 * scale));
        screen.Frame.Move(new(515 * scale, 1035 * scale));
        window.UpdateLayout();
        await System.Windows.Threading.Dispatcher.Yield();
        Assert.AreEqual(was, Of());
        screen.Frame.Up();
        window.UpdateLayout();
        Assert.AreNotEqual(was, Of()); // that is what would have happened
        window.MayClose = true;
        window.Close();

        Rect Of() => screen.Frame.TransformToAncestor(window.Shell).TransformBounds(new Rect(screen.Frame.RenderSize));
    });

    /// <summary>CAM-9: with the reach of the real window a stroke begun next to a place pulls that place; "Добавить место" and a stroke begun further add one.</summary>
    [TestMethod]
    public void Cam9_AStrokeNextToAPlace() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
        var window = Make(() => State());
        window.Show();
        var screen = await OpenCameraAsync(bench, window, desk);
        for (var i = 0; i < 8; i++)
            await AnswerAsync(desk, screen, "Здесь окошка нет");
        await AnswerAsync(desk, screen, "Отметить баннеры");
        Draw(screen, 700, 100, 1000, 200);
        await AnswerAsync(desk, screen, "Верно, размывать");
        Assert.Contains("кнопкой «Добавить место»", screen.Below.Text);
        var was = Places().Single();
        var points = Picture.Width / screen.Frame.ActualWidth; // of the picture in one of the screen
        var (near, far) = ((int)(1000 + 10 * points), (int)(1000 + 14 * points));
        Draw(screen, near, 150, near + 200, 250);
        Assert.AreEqual((1, was.X, was.Width + 200), (Places().Count, Places()[0].X, Places()[0].Width));
        Draw(screen, near + 200, 150, near, 150); // as it was
        Assert.AreEqual(was, Places().Single());
        Click(Below(screen).OfType<Button>().Single(b => b.Content is "Добавить место"));
        Assert.AreEqual((2, was), (Places().Count, Places()[0]));
        Draw(screen, far, 110, far + 200, 190);
        Assert.AreEqual((3, was), (Places().Count, Places()[0]));
        window.MayClose = true;
        window.Close();

        List<Place> Places()
        {
            var page = (CameraPage)typeof(FrameView).GetField("page", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(screen.Frame)!;
            return [.. page.Draft.List(page.Now).Places.Select(b => b.Place)];
        }
    });

    /// <summary>UI-12: "back" right after an answer, while the base is busy and the answer is not written yet.</summary>
    [TestMethod]
    public void Ui12_TheAnswersOfTheCameraAreNotLost() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
        var window = Make(() => State());
        window.Show();
        await Until(() => window.Place.Content is OverviewScreen);
        var screen = await OpenCameraAsync(bench, window, desk);
        await AnswerAsync(desk, screen, "Здесь окошка нет");
        using (var busy = bench.Folder.Open())
        {
            busy.Connection.Execute("BEGIN IMMEDIATE");
            Draw(screen, 45, 705, 515, 1035);
            Back(window);
            Assert.IsInstanceOfType<OverviewScreen>(window.Place.Content);
            Assert.IsNull(window.Foot.Content);
            Forward(window);
            await Task.Delay(500); // time enough to read what is out of date
            busy.Connection.Execute("ROLLBACK");
        }

        screen = (CameraScreen)window.Place.Content;
        await Until(() => screen.Work.IsVisible);
        Assert.AreEqual("Отвечено: 1 из 8", screen.Foot.Answered.Text);
        Assert.AreEqual("Сцена 2 из 8. Рамка стоит по краю окошка, лицо целиком?", screen.Question.Text);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>The whole way: a frame by the mouse and by the keys, the answers, the slider, the draft after a new opening.</summary>
    [TestMethod]
    public void Cam12_TheCameraFromTheFirstFrameToTheDraft() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        var desk = Desk(bench, session.Helpers);
        var window = Make(session.Read);
        window.Show();
        var pictures = bench.Folder.Data.Root;
        Directory.CreateDirectory(Path.Combine(pictures, "away"));
        foreach (var file in Directory.GetFiles(pictures, "*.bgr"))
            File.Move(file, Path.Combine(pictures, "away", Path.GetFileName(file)));
        window.OpenCamera(desk, bench.Channel); // ffmpeg can make none
        await Until(() => ((CameraScreen)window.Place.Content).MessageTitle.Text == CameraMessage.Failed.Title);
        Assert.IsFalse(((CameraScreen)window.Place.Content).Work.IsVisible);
        foreach (var file in Directory.GetFiles(Path.Combine(pictures, "away")))
            File.Move(file, Path.Combine(pictures, Path.GetFileName(file)));
        var screen = await OpenCameraAsync(bench, window, desk);
        Assert.IsNull(desk.Read(bench.Channel)!.Draft); // only looked at
        Assert.IsFalse(screen.GiveUp.IsVisible);
        Assert.AreSame(screen.Question, FocusManager.GetFocusedElement(window)); // no main button here

        screen.Seek.Value = 5000; // CAM-6: only a scene is added, nothing is answered
        await Until(() => screen.Frame.Opacity == 1);
        await AnswerAsync(desk, screen, "Добавить эту сцену");
        await Until(() => desk.Read(bench.Channel)!.Draft?.Scenes.Count == 9);
        desk.Save(desk.Read(bench.Channel)!.ChannelId, null);
        screen = await OpenCameraAsync(bench, window, desk);

        Click(Foot(screen, "Здесь окошка нет")); // CAM-8: too early
        Click(Foot(screen, "Не сейчас"));
        Assert.AreEqual("Сцена 1 из 8. Есть ли здесь окошко с камерой?", screen.Question.Text);
        Assert.AreSame(screen, window.Place.Content);

        Draw(screen, 45, 705, 515, 1035);
        Assert.AreEqual("Рамка подтянута к краю окошка.", screen.Below.Text);
        await Until(() => desk.Read(bench.Channel)!.Draft?.Scenes[0].Place == DrawnWindow);
        Click(screen.ReturnMine);
        await Until(() => desk.Read(bench.Channel)!.Draft?.Scenes[0].Place == new Place(45, 705, 470, 330) || desk.Read(bench.Channel)!.Draft?.Scenes[0].Place?.X is 44 or 46);
        Assert.IsFalse(screen.ReturnMine.IsVisible);
        Assert.AreSame(screen.Frame, FocusManager.GetFocusedElement(window));
        var was = Placed();
        Key(System.Windows.Input.Key.Left);
        Assert.AreEqual(was with { X = was.X - 4 }, Placed());
        Draw(screen, 1000, 100, 1200, 300);
        Assert.AreEqual("Рамка уже есть. Потяните её за край или уберите", window.SaidWords.Text);
        Key(System.Windows.Input.Key.Delete);
        await Until(() => desk.Read(bench.Channel)!.Draft!.Scenes[0].Place is null);
        Draw(screen, 45, 705, 515, 1035);

        await AnswerAsync(desk, screen, "Поправить");
        Assert.AreSame(screen.Frame, FocusManager.GetFocusedElement(window));
        Assert.IsFalse(window.Said.IsVisible && window.SaidWords.Text.Contains("Тяните")); // section 11, 1
        foreach (var key in new[] { System.Windows.Input.Key.Enter, System.Windows.Input.Key.Space })
        {
            var held = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            typeof(KeyEventArgs).GetMethod("SetRepeat", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(held, [true]);
            Foot(screen, "Верно").RaiseEvent(held);
            Assert.IsTrue(held.Handled, $"{key}"); // CAM-8: a key held down
        }

        await AnswerAsync(desk, screen, "Верно");
        Assert.AreEqual(("Сцена 2 из 8. Есть ли здесь окошко с камерой?", "Отвечено: 1 из 8"), (screen.Question.Text, screen.Foot.Answered.Text));
        screen.Seek.Value = 5000;
        Assert.IsFalse(Foot(screen, "Добавить эту сцену").IsEnabled); // its picture is not here yet
        await Until(() => screen.Frame.Opacity == 1);
        await AnswerAsync(desk, screen, "Добавить эту сцену");
        Assert.AreEqual("Сцена 9 из 9. Есть ли здесь окошко с камерой?", screen.Question.Text);
        Click(Below(screen.Thumbs).OfType<Button>().ElementAt(1));
        screen.Seek.Value = 5000;
        await Until(() => screen.Frame.Opacity == 1);
        await AnswerAsync(desk, screen, "Добавить эту сцену");
        Assert.AreEqual("Такая сцена уже есть среди кадров", window.SaidWords.Text);
        await AnswerAsync(desk, screen, "Лицо и так на весь кадр");

        await AnswerAsync(desk, screen, "Не сейчас");
        Assert.IsInstanceOfType<ChannelScreen>(window.Place.Content);
        Assert.IsNull(window.Foot.Content);
        Assert.AreEqual("Отметка не сохранена, но не потеряна: её можно продолжить", window.SaidWords.Text);
        NavigationCommands.BrowseBack.Execute(null, window); // UI-12
        screen = (CameraScreen)window.Place.Content;
        await Until(() => screen.Work.IsVisible);
        Assert.AreEqual(("Сцена 2 из 9. Есть ли здесь окошко с камерой?", "Отвечено: 2 из 9"), (screen.Question.Text, screen.Foot.Answered.Text));

        Click(screen.GiveUp);
        await Until(() => window.Undo.IsVisible && screen.Work.IsVisible && screen.Foot.Answered.Text == "Отвечено: 0 из 8");
        Assert.IsNull(desk.Read(bench.Channel)!.Draft);
        Click(window.Undo);
        await Until(() => screen.Foot.Answered.Text == "Отвечено: 2 из 9");

        // The video is deleted from another place: the frames go away, the draft can be given up.
        using (var database = bench.Folder.Open())
            database.Write(_ => { database.Connection.Execute("UPDATE recordings SET video_deleted_at = '2026-12-26T12:00:00.000Z'"); });
        await window.RefreshAsync();
        await Until(() => screen.MessageTitle.Text == "Кадров нет: видео этой записи удалено"); // the timer may be reading already: then its next turn shows it
        Assert.IsFalse(screen.Work.IsVisible);
        Click(screen.GiveUpGone);
        await Until(() => desk.Read(bench.Channel)!.Draft is null && !screen.GiveUpGone.IsVisible);
        window.MayClose = true;
        window.Close();

        Place Placed() => ((CameraPage)typeof(FrameView).GetField("page", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(screen.Frame)!).Now.Place!;

        void Key(Key key) => screen.Frame.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
    });

    /// <summary>CAM-9, CAM-11, WIN-6, OVR-4: from the button in "Нужно ваше участие" to the saved marking; the recording goes on by itself.</summary>
    [TestMethod]
    public void Cam11_Win6_FromTheButtonToTheSavedMarking() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        var desk = Desk(bench, session.Helpers, session.Cameras.OnSaved);
        var window = Make(session.Read, desk: desk);
        window.Show();
        await FakeStep.Until(() => bench.Step(StepName.Selection).State == StepState.WaitsForCamera, "the recording does not wait");
        await window.RefreshAsync();
        await Until(() => Mark() is not null);
        Click(Mark()!);
        var screen = (CameraScreen)window.Place.Content;
        await Until(() => screen.Work.IsVisible);
        Draw(screen, 45, 705, 515, 1035);
        await AnswerAsync(desk, screen, "Верно");
        for (var i = 0; i < 7; i++)
            await AnswerAsync(desk, screen, "Здесь окошка нет");
        Assert.AreEqual(("Проверьте и сохраните", 8), (screen.Heading.Text, screen.Cards.Items.Count));
        Click(screen.Foot.Keep); // CAM-8: at once it is held
        Assert.AreSame(screen, window.Place.Content);

        await AnswerAsync(desk, screen, "Отметить баннеры");
        Draw(screen, 700, 100, 1500, 240);
        window.UpdateLayout();
        Assert.IsTrue(screen.OffWords.IsVisible);
        Assert.AreEqual("Выключенное место не размывается, но не пропадает.", screen.OffWords.Text); // CAM-9
        await AnswerAsync(desk, screen, "Верно, размывать");
        await AnswerAsync(desk, screen, "Закончить с баннерами");
        Assert.AreEqual("Размытие будет не везде", ((CameraNote)screen.Notes.Items[0]!).Title);
        Assert.IsFalse(screen.KindPlace.IsVisible); // there is a window: nothing to ask
        Assert.AreEqual("Показано 8 кадров, редкую сцену они могли пропустить. Окошко бывает в другом месте или другого размера? Добавьте эту сцену.", screen.Rare.Text);
        ((ManualTime)desk.Clock).Add(TimeSpan.FromSeconds(0.9));
        Click(screen.Foot.Keep);
        await Until(() => window.Place.Content is ChannelScreen);
        Assert.AreEqual("Отметка сохранена. Записи, которые её ждали, обрабатываются дальше.", window.SaidWords.Text);
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the work does not go on");
        var profile = Engine.Channels.Profile.Parse(bench.Look(d => d.Connection.Scalar<string>("SELECT profile FROM channels"))!);
        Assert.AreEqual((DrawnWindow, 1), (profile.Camera!.Places.Single(), profile.Banners!["screen_cam0"].Count));
        window.MayClose = true;
        window.Close();

        Button? Mark() => Below(window).OfType<Button>().FirstOrDefault(b => b.IsVisible && (b.Content as string ?? (b.Content as TextBlock)?.Text) == "Отметить камеру");
    });

    /// <summary>CHN-4: another recording of a channel with a camera; Python is a command file.</summary>
    [TestMethod]
    public void Chn4_TheKindsOfTheFramesInTheWindow() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        await bench.SetProfileAsync("""{"name": "channel_one", "camera": [[40, 700, 480, 340]]}""");
        var root = bench.Folder.Data.Root;
        File.WriteAllText(Path.Combine(root, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { ffmpeg = Path.Combine(root, "copy.cmd"), python = Path.Combine(root, "python.cmd") }));
        Python("@exit 1");
        var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
        var window = Make(() => State());
        window.Show();
        window.OpenCamera(desk, bench.Channel, onlyBanners: true);
        await Until(() => window.Place.Content is CameraScreen { MessageTitle.Text: var title } && title == CameraMessage.Failed.Title); // no kind is known

        Python($":wait\r\n@if not exist \"{root}\\go\" (ping -n 2 127.0.0.1 >nul & goto wait)\r\n@<nul set /p=screen_cam0>\"%~dpn4.kind\"\r\n@exit 0");
        var screen = await OpenCameraAsync(bench, window, desk);
        Assert.AreEqual("Сцена 1 из 8. Есть ли здесь окошко с камерой?", screen.Question.Text); // it is not waited for
        screen.Frame.Down(new(1, 1)); // and what is begun stays
        await AnswerAsync(desk, screen, "Здесь окошка нет");
        File.WriteAllText(Path.Combine(root, "go"), "");
        await Until(() => screen.Below.Text == "Окошко стояло здесь на прежней записи. Проверьте рамку.");
        Assert.AreEqual("Отвечено: 1 из 8", screen.Foot.Answered.Text);

        // The kinds of the other scenes still come, and each is written into the draft: it is given up after the screen is left.
        window.Sections.SelectedIndex = 1;
        await Until(() => !screen.IsLoaded);
        await desk.One.WaitAsync();
        desk.Save(desk.Read(bench.Channel)!.ChannelId, null);
        desk.One.Release();
        window.OpenCamera(desk, bench.Channel, onlyBanners: true);
        screen = (CameraScreen)window.Place.Content;
        await Until(() => screen.Work.IsVisible);
        Assert.AreEqual(("Какие баннеры размыть", "Сцена 1 из 8. Есть ли здесь баннеры?", 8), (screen.Heading.Text, screen.Question.Text, screen.Thumbs.Items.Count));
        Assert.IsFalse(screen.NoBlur.IsVisible);
        File.WriteAllText(Path.Combine(root, "copy.cmd"), "@exit 1");
        Draw(screen, 700, 100, 1500, 240);
        await Until(() => screen.NoBlur.IsVisible); // CAM-9: the example without the blur is explained
        window.MayClose = true;
        window.Close();

        void Python(string lines) => File.WriteAllText(Path.Combine(root, "python.cmd"), lines);
    });

    /// <summary>WIN-6, CHN-4: the kind of a frame comes while "Сохранить" is at work; a marking given up before cannot be taken back over the new answers.</summary>
    [TestMethod]
    [DataRow("waits")] // for its turn
    [DataRow("writes")]
    [DataRow("undo")]
    public void Win6_Chn4_WhatComesDuringSavingDoesNotBreakIt(string when) => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        await bench.SetProfileAsync("""{"name": "channel_one", "camera": [[40, 700, 480, 340]]}""");
        var root = bench.Folder.Data.Root;
        File.WriteAllText(Path.Combine(root, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { ffmpeg = Path.Combine(root, "copy.cmd"), python = Path.Combine(root, "python.cmd") }));
        File.WriteAllText(Path.Combine(root, "python.cmd"), $"""
            :wait
            @if not exist "{root}\go" (ping -n 2 127.0.0.1 >nul & goto wait)
            @<nul set /p=screen_cam0>"%~dpn4.kind"
            @exit 0
            """.ReplaceLineEndings("\r\n"));
        var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
        var window = Make(() => State());
        window.Show();
        var screen = await OpenCameraAsync(bench, window, desk);
        if (when == "undo")
        {
            await AnswerAsync(desk, screen, "Здесь окошка нет");
            Click(screen.GiveUp);
            await Until(() => window.Undo.IsVisible && screen.Work.IsVisible && screen.Foot.Answered.Text == "Отвечено: 0 из 8");
        }

        for (var i = 0; i < 8; i++)
            await AnswerAsync(desk, screen, "Здесь окошка нет");
        ((ManualTime)desk.Clock).Add(TimeSpan.FromSeconds(0.9));
        await desk.One.WaitAsync(); // the last draft is written
        using var held = bench.Folder.Open();
        if (when == "writes")
        {
            held.Connection.Execute("BEGIN IMMEDIATE");
            desk.One.Release();
        }
        Click(screen.Foot.Keep);
        if (when == "undo")
            Assert.IsFalse(window.Undo.IsVisible);
        File.WriteAllText(Path.Combine(root, "go"), "");
        var start = desk.Read(bench.Channel)!;
        await desk.KindAsync(start.Recording!, 900, start.New!.Camera, CancellationToken.None); // they go in turn: the one that was asked about is told
        if (when == "writes")
            held.Connection.Execute("COMMIT");
        else
            desk.One.Release();
        await Until(() => window.Place.Content is ChannelsScreen);
        await desk.One.WaitAsync(); // whatever was still to be written
        Assert.AreEqual((1L, 0L), bench.Look(d => (d.Connection.Scalar<long>("SELECT scenes IS NOT NULL FROM channels"), d.Connection.Scalar<long>("SELECT draft IS NOT NULL FROM channels"))));
        window.MayClose = true;
        window.Close();
    });

    /// <summary>WIN-6, UI-12: the base refuses; the answers are here and can be saved again.</summary>
    [TestMethod]
    public void Win6_ARefusalKeepsTheAnswersOnTheScreen() => OnWindowThread(async () =>
    {
        using var bench = await CameraBenchAsync();
        var desk = Desk(bench, new(TimeSpan.FromSeconds(5)));
        var window = Make(() => State());
        window.Show();
        var screen = await OpenCameraAsync(bench, window, desk);
        for (var i = 0; i < 8; i++)
            await AnswerAsync(desk, screen, "Здесь окошка нет");
        Change("CREATE TRIGGER broken BEFORE UPDATE OF scenes ON channels BEGIN SELECT RAISE(ABORT, 'broken'); END");
        ((ManualTime)desk.Clock).Add(TimeSpan.FromSeconds(0.9));
        Click(screen.Foot.Keep);
        await Until(() => window.SaidWords.Text.StartsWith("Не сохранено", StringComparison.Ordinal));
        Assert.AreSame(screen, window.Place.Content);
        Change("DROP TRIGGER broken");
        const string whole = "В клипах экран будет виден целиком, сверху и снизу размытый фон.";
        Assert.AreEqual((true, false, whole), (screen.NoCamera.IsChecked, screen.NoWindow.IsChecked, screen.KindWords.Text));
        Click(screen.NoWindow); // CAM-11
        Assert.AreEqual((false, true, "Лицо на весь кадр будет крупно, экран без лица — целиком, сверху и снизу размытый фон. Крупное лицо в чужом видео программа может принять за стримера."),
            (screen.NoCamera.IsChecked, screen.NoWindow.IsChecked, screen.KindWords.Text));
        Click(screen.NoCamera);
        Assert.AreEqual(whole, screen.KindWords.Text);
        Click(screen.NoWindow);
        ((ManualTime)desk.Clock).Add(TimeSpan.FromSeconds(0.9));
        Click(screen.Foot.Keep);
        await Until(() => window.Place.Content is ChannelsScreen); // the window here has no channels: as after a change of the name
        Assert.Contains("no_window", bench.Look(d => d.Connection.Scalar<string>("SELECT profile FROM channels"))!);
        window.MayClose = true;
        window.Close();

        void Change(string sql)
        {
            using var database = bench.Folder.Open();
            database.Write(_ => { database.Connection.Execute(sql); });
        }
    });
}
