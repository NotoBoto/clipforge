using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ClipForge.App;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Pipeline;
using Microsoft.Win32;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>Task 3.9 in the window: the place on the disk, the start with Windows, the folders.</summary>
public partial class WindowTests
{
    /// <summary>A registry that is only here.</summary>
    internal static Autostart Invented(Dictionary<string, object?> registry) =>
        new(registry.GetValueOrDefault, (key, value) => registry[key] = value, @"D:\Primer\ClipForge.App.exe");

    private static ScreenState Videos(int count) => OverviewTests.State([.. new[]
    {
        RecordingPageTests.Item(StepName.Speech, StepState.Running) with { VideoBytes = 24L << 30 },
        RecordingPageTests.With(RecordingPageTests.Item(StepName.Selection, StepState.Cancelled), r => r with { VideoDeleted = true }) with { VideoBytes = 14L << 30, Title = "Рисуем карту выдуманного города и спорим о дорогах" },
    }.Concat(Enumerable.Repeat(RecordingPageTests.Item(StepName.Render, StepState.Done), 6)).Take(count).Select((item, n) => OverviewTests.Numbered(n + 1, item))])
        with
    { ClipLength = new(180, []) };

    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Set1_Set2_NothingIsCut(int width, int height) => OnWindowThread(async () =>
    {
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                var state = Videos(8);
                var window = new MainWindow(() => state, palette, textScale)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -5000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Width = width,
                    Height = height,
                    Data = @"D:\Primer\clipforge",
                    Autostart = Invented(new() { [Autostart.Run] = "\"D:\\Primer\\ClipForge.App.exe\" --tray" }),
                };
                window.Show();
                await Until(() => Buttons(window).Any(b => b.Content is "Что занимает место"));
                window.Press(ScreenAction.FreeSpace);
                var screen = (App.Screens.SettingsScreen)window.Place.Content;
                Look("disk");
                Click(Offers(screen)[0]);
                Look("question");
                EverythingHasAName(window, "the question about a video");
                screen.Sound.BringIntoView();
                Look("sound");
                window.Scroll.ScrollToEnd();
                Look("end");
                state = OverviewTests.State(OverviewTests.Numbered(1, RecordingPageTests.Item(StepName.Speech, StepState.Cancelled) with { VideoBytes = null, UnknownBytes = 24L << 30 }));
                await window.RefreshAsync();
                await Until(() => screen.Disk.Nothing.IsVisible);
                Assert.StartsWith("24 ГБ занимают видео, которых нет в списке", screen.Disk.Others.Text);
                Assert.IsTrue(screen.Disk.Others.IsVisible);
                window.Scroll.ScrollToTop();
                Look("empty");
                window.MayClose = true;
                window.Close();

                void Look(string name)
                {
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                        Shoot(window, Path.Combine(shots, $"settings-{name}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    NothingIsCut(window);
                    foreach (var button in Buttons(window))
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, button.TransformToAncestor(window.Shell).TransformBounds(new Rect(button.RenderSize)).Right, $"{name}: {button.Content}");
                }
            }
    });

    private static List<Button> Offers(App.Screens.SettingsScreen screen) => [.. Below(screen.Disk.List).OfType<Button>().Where(b => b.IsVisible && b.Name == "Ask")];

    /// <summary>SET-2, REC-4, UI-7, UI-9: nothing goes without the question, and only the red button deletes, this very video.</summary>
    [TestMethod]
    public void Set2_TheQuestionInTheList() => OnWindowThread(async () =>
    {
        List<DeletionQuestion> deleted = [];
        var state = Videos(8);
        var window = new MainWindow(() => state, Palette.Light)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            DeleteVideo = question =>
            {
                deleted.Add(question);
                return Task.FromResult<string?>(null);
            },
        };
        window.Show();
        await Until(() => Buttons(window).Any(b => b.Content is "Что занимает место"));
        window.Press(ScreenAction.OpenDisk);
        window.UpdateLayout();
        var screen = (App.Screens.SettingsScreen)window.Place.Content;
        Assert.HasCount(5, Offers(screen));
        Assert.StartsWith("Удалить видео: ", System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(Offers(screen)[0]).GetName());

        Click(Offers(screen)[0]);
        Assert.AreEqual(("Keep", true, 4), (Focused().Name, screen.IsAsking, Offers(screen).Count));
        NavigationCommands.BrowseBack.Execute(null, Focused()); // UI-12: not away from a question
        Assert.AreSame(screen, window.Place.Content);
        Assert.IsTrue(Texts(screen).Any(t => t.Text.Contains(" Идущий шаг остановится, обработка этой записи прекратится.")));
        Focused().RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Escape) { RoutedEvent = UIElement.KeyDownEvent });
        Assert.AreEqual((false, 5), (screen.IsAsking, Offers(screen).Count));
        Assert.AreSame(Offers(screen)[0], Focused());

        // REC-5: a file that is left is asked about too; one question at a time.
        Click(Offers(screen)[0]);
        Click(Offers(screen)[0]);
        Assert.IsTrue(Texts(screen).Any(t => t.Text.Contains("Если вы положили его сюда сами")));
        Assert.HasCount(1, Below(screen.Disk.List).OfType<Button>().Where(b => b.IsVisible && b.Name == "Keep").ToList());
        Click(Focused());
        Assert.IsEmpty(deleted);

        // The progress goes on under the question; other consequences bring the focus back to "keep".
        Click(Offers(screen)[0]);
        var delete = Below(screen.Disk.List).OfType<Button>().Single(b => b.IsVisible && b.Name == "Delete");
        delete.Focus();
        state = state with { Recordings = state.Recordings with { Going = new(3, new(10000, 15120)) } };
        await Until(() => Texts(screen).Any(t => t.Text.Contains("2 ч 47 мин")));
        Assert.AreSame(delete, Focused());
        state = state with { Recordings = state.Recordings with { Items = [RecordingPageTests.Item(StepName.Speech, StepState.Queued) with { VideoBytes = 24L << 30 }, .. state.Recordings.Items.Skip(1)] } };
        await Until(() => Texts(screen).Any(t => t.Text.Contains("нельзя будет перемонтировать. Обработка этой записи прекратится.")));
        Assert.AreEqual("Keep", Focused().Name);
        Assert.IsEmpty(deleted);
        Click(Below(screen.Disk.List).OfType<Button>().Single(b => b.IsVisible && b.Name == "Delete"));
        Assert.AreEqual((RecordingPageTests.Id, "24 ГБ"), (deleted.Single().Recording, deleted[0].Size));
        state = state with { Recordings = state.Recordings with { Items = [.. state.Recordings.Items.Skip(1)] } };
        await Until(() => !screen.IsAsking);
        Assert.AreSame(screen.Disk.Heading, Focused());

        Click(screen.Disk.More);
        window.UpdateLayout();
        Assert.HasCount(7, Offers(screen));

        Click(Offers(screen)[2]); // not the first row: this very video goes and no other
        Click(Below(screen.Disk.List).OfType<Button>().Single(b => b.IsVisible && b.Name == "Delete"));
        Assert.AreEqual("1000000004", deleted[^1].Recording);
        window.MayClose = true;
        window.Close();

        FrameworkElement Focused() => (FrameworkElement)FocusManager.GetFocusedElement(window);
    });

    /// <summary>SET-1…SET-3, SET-7 with a real session on invented files: the number, the video, the switch, the folders.</summary>
    [TestMethod]
    public void Set1_TheSettingsWork() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await bench.FillAsync();
        await bench.DoAsync("run");
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        Dictionary<string, object?> registry = [];
        var fails = false;
        List<string> opened = [];
        var window = new MainWindow(session.Read, Palette.Light)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Change = session.Change,
            DeleteVideo = session.Actions.DeleteVideoAsync,
            Data = bench.Folder.Data.Root,
            Explorer = opened.Add,
            Autostart = new(registry.GetValueOrDefault, (key, value) => registry[key] = fails ? throw new UnauthorizedAccessException() : value, "x.exe"),
        };
        window.Show();
        await Until(() => Buttons(window).Any(b => b.Content is "Что занимает место"));
        Click(Buttons(window).Single(b => b.Content is "Что занимает место"));
        var screen = (App.Screens.SettingsScreen)window.Place.Content;
        var input = screen.Disk.Field.Input;
        await Until(() => input.Text == "200");

        input.Text = "20";
        Leave(input);
        await Until(() => window.Said.IsVisible);
        Assert.AreEqual(("50", "Можно от 50 до 100000. Сохранено: 50", 50), (input.Text, window.SaidWords.Text, bench.Look(d => CommonSettings.Read(d.Connection)).LimitGb));
        Click(window.Undo);
        await Until(() => bench.Look(d => CommonSettings.Read(d.Connection)).LimitGb == 200);

        Assert.IsFalse(screen.Startup.Switch.IsChecked);
        Assert.EndsWith("Если программа была закрыта, при запуске она найдёт стримы, которые прошли без неё, и поставит их в очередь", screen.Startup.Below.Text);
        Assert.IsEmpty(registry);
        Toggle();
        Assert.AreEqual((true, "\"x.exe\" --tray"), (screen.Startup.Switch.IsChecked, registry[Autostart.Run]));
        fails = true;
        Toggle();
        Assert.AreEqual((true, "Не сохранено: Windows не даёт менять автозапуск."), (screen.Startup.Switch.IsChecked, window.SaidWords.Text));
        fails = false;
        Toggle();
        Assert.AreEqual((false, null), (screen.Startup.Switch.IsChecked, registry[Autostart.Run]));

        Click(screen.Folders.OpenFolder);
        Click(screen.Folders.OpenLogs);
        CollectionAssert.AreEqual(new[] { $"\"{bench.Folder.Data.Root}\"", $"\"{bench.Folder.Data.Logs}\"" }, opened);

        var video = bench.Folder.Data.Video(Bench.First);
        window.UpdateLayout();
        Click(Offers(screen).Single());
        Assert.IsTrue(File.Exists(video));
        Click(Below(screen.Disk.List).OfType<Button>().Single(b => b.IsVisible && b.Name == "Delete"));
        await Until(() => screen.Disk.Nothing.IsVisible);
        Assert.IsFalse(File.Exists(video));
        Assert.HasCount(2, Directory.GetFiles(bench.Folder.Data.Clips));
        window.MayClose = true;
        window.Close();

        void Toggle()
        {
            screen.Startup.Switch.IsChecked = !screen.Startup.Switch.IsChecked;
            Click(screen.Startup.Switch);
        }
    });

    /// <summary>OVR-4, REC-1: every button about room leads to the settings.</summary>
    [TestMethod]
    public void Ovr4_TheButtonsAboutRoomLeadToTheDisk() => OnWindowThread(async () =>
    {
        RecordingItem[] waiting = [.. new[] { "занято 195.3 ГиБ, нужно ещё 10.7 ГиБ, предел 200 ГиБ", "свободно 3 ГиБ, нужно 41.8 ГиБ" }
            .Select((reason, n) => OverviewTests.Numbered(n + 1, RecordingPageTests.Item(StepName.Video, n == 0 ? StepState.WaitsForLimit : StepState.WaitsForSpace, reason)))];
        List<ScreenAction> done = [];
        foreach (var (words, isFull) in new[] { ("Открыть место на диске", false), ("Освободить место", false), ("Открыть место на диске", true) })
            foreach (var onPage in new[] { false, true })
            {
                if (isFull && onPage)
                    continue;
                var state = OverviewTests.State(isFull ? [] : waiting);
                if (isFull)
                    state = state with { Disk = state.Disk! with { Recordings = state.Disk.Limit } };
                var window = new MainWindow(() => state, Palette.Light)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -5000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Do = (action, _) =>
                    {
                        done.Add(action);
                        return Task.FromResult<string?>(null);
                    },
                };
                window.Show();
                await Until(() => Buttons(window).Any(b => b.Content is string text && text == words));
                window.UpdateLayout();
                if (onPage)
                {
                    Click(Buttons(window).First(b => b.DataContext is OverviewRow row && row.Recording == waiting[words == "Освободить место" ? 1 : 0].Row.Id));
                    window.UpdateLayout();
                }

                Click(Buttons(window).Single(b => b.Content is string text && text == words));
                Assert.IsInstanceOfType<App.Screens.SettingsScreen>(window.Place.Content, $"{words}, {onPage}");
                Assert.AreEqual(Section.Settings, ((ClipForge.App.MenuItem)window.Sections.SelectedItem).Section);
                window.MayClose = true;
                window.Close();
            }

        Assert.IsEmpty(done);
    });

    /// <summary>SET-3, UI-11: the real start of the application, on a desktop of its own, so nothing is seen on the screen.</summary>
    [TestMethod]
    [DataRow(true, false, "MainWindow, False")]
    [DataRow(true, true, "MainWindow, True")]
    [DataRow(false, false, "MessageWindow, True")]
    public void Set3_WithWindowsOnlyTheIconComes(bool hasFolder, bool byHand, string shown)
    {
        using var bench = new Bench();
        using (var database = bench.Folder.Open()) // nothing really sounds in the tests
            database.Write(t => CommonSettings.Change(t, bench.Folder.Clock, s => s with { Sound = false }));
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "ClipForge.Engine.Tests.exe"), byHand ? ["app"] : ["app", Autostart.Quiet]) { RedirectStandardOutput = true };
        start.Environment["CLIPFORGE_DATA"] = hasFolder ? bench.Folder.Data.Root : "";
        start.Environment.Remove("CLIPFORGE_SECRETS");
        using var app = Process.Start(start)!;
        Assert.AreEqual(shown, app.StandardOutput.ReadToEnd().Trim());
        app.WaitForExit();
    }

    /// <summary>CMD-7, SET-3: as Windows or a double click starts it, without the variable; the registry is a key of the test.</summary>
    [TestMethod]
    [DataRow(true, "MainWindow, False; True")]
    [DataRow(false, "MessageWindow, True; False")]
    public void Cmd7_TheInstalledProgramFindsItsData(bool hasBase, string shown)
    {
        using var bench = new Bench();
        var program = Directory.CreateDirectory(Path.Combine(bench.Folder.Data.Root, "a program")).FullName;
        File.WriteAllText(Path.Combine(program, DataPointer.FileName), bench.Folder.Data.Root);
        if (hasBase)
            using (var database = bench.Folder.Open())
                database.Write(t => CommonSettings.Change(t, bench.Folder.Clock, s => s with { Sound = false }));
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "ClipForge.Engine.Tests.exe"), ["app", Autostart.Quiet]) { RedirectStandardOutput = true };
        start.Environment.Remove("CLIPFORGE_DATA");
        start.Environment.Remove("CLIPFORGE_SECRETS");
        start.Environment["CLIPFORGE_TEST_PROGRAM"] = program;
        using var app = Process.Start(start)!;
        Assert.AreEqual(shown, app.StandardOutput.ReadToEnd().Trim());
        app.WaitForExit();
        Assert.AreEqual(hasBase, File.Exists(bench.Folder.Data.Database));
    }

    /// <summary>`app`: this program once more, on a desktop that nobody sees; there it is the application, says what window it has once it has started, and ends.</summary>
    internal static int RunApp(string[] args)
    {
        if (args[0] == "app")
        {
            var name = $"clipforge-{Environment.ProcessId}";
            CreateDesktop(name, 0, 0, 0, 0x10000000, 0); // GENERIC_ALL
            var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = name, Flags = 0x100, Output = GetStdHandle(-11) }; // STARTF_USESTDHANDLES
            if (!CreateProcess(null, $"\"{Environment.ProcessPath}\" app-there {string.Join(' ', args[1..])}", 0, 0, true, 0, 0, null, ref start, out var process))
                throw new System.ComponentModel.Win32Exception();
            using var there = Process.GetProcessById(process.Id);
            there.WaitForExit();
            return 0;
        }

        var thread = new Thread(() =>
        {
            // Never the real registry of the user. The record there leads to a file that is gone.
            var key = $@"Software\ClipForge.Tests.{Guid.NewGuid()}";
            Autostart.User = Registry.CurrentUser.CreateSubKey(key, true, RegistryOptions.Volatile);
            using (var run = Autostart.User.CreateSubKey(Autostart.Run, true, RegistryOptions.Volatile))
                run.SetValue(Product.Name, "\"D:\\no such folder\\ClipForge.App.exe\" --tray");
            var program = Environment.GetEnvironmentVariable("CLIPFORGE_TEST_PROGRAM");
            var app = new ClipForge.App.App { Program = program ?? AppContext.BaseDirectory };
            app.InitializeComponent();
            // Comes when the start is over or shows a message.
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                Console.WriteLine(string.Join("; ", app.Windows.Cast<Window>().Select(w => $"{w.GetType().Name}, {w.IsVisible}"))
                    + (program is null ? "" : $"; {Autostart.OfWindows().IsOn}"));
                Registry.CurrentUser.DeleteSubKeyTree(key);
                Environment.Exit(0);
            });
            app.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return 1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, Reserved2;
        public nint Reserved3, Input, Output, Error;
    }

    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int Id, ThreadId;
    }

    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, int flags, uint access, nint security);

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int which);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string? program, string command, nint process, nint thread, bool inherit, uint flags, nint environment, string? folder, ref StartupInfo start, out ProcessInfo info);
}
