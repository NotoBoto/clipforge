using System.Media;
using System.Windows.Controls;
using ClipForge.App;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Pipeline;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>Task 3.16 in the window: the icon in the tray and the switch of the sound. Nothing really sounds here.</summary>
public partial class WindowTests
{
    /// <summary>NOTE-6, NOTE-7: the state comes to the icon also while the window is in the tray; the click leads to the overview if there is an affair.</summary>
    [TestMethod]
    public void Note6_TheIconAndItsClick() => OnWindowThread(async () =>
    {
        var affair = OverviewTests.State(OverviewTests.Numbered(1, RecordingPageTests.Item(StepName.Speech, StepState.Failed, "программа закончилась с кодом 1", 3)));
        var state = OverviewTests.State();
        Tray? tray = null;
        var window = new MainWindow(() => state, Palette.Light)
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Seen = s => tray?.Show(s),
        };
        using var icon = tray = new Tray(window.Open, window.OpenOverview, () => { }, () => false, _ => { });

        Assert.AreEqual((true, TimeSpan.FromSeconds(10)), (window.Timer.IsEnabled, window.Timer.Interval));
        await Until(() => tray.Icon.Text == "ClipForge: Ждём новых стримов"); // the first look comes with the window itself
        var quiet = tray.Icon.Icon;
        state = affair;
        await window.RefreshAsync(); // the timer itself is asked above, not waited for
        Assert.IsFalse(window.IsVisible);
        Assert.AreEqual("ClipForge: Речь не распозналась", tray.Icon.Text);
        Assert.AreNotSame(quiet, tray.Icon.Icon);

        tray.Click();
        Assert.IsTrue(window.IsVisible);
        Assert.AreEqual(TimeSpan.FromSeconds(1), window.Timer.Interval);
        window.Sections.SelectedIndex = 3;
        window.Hide();
        Assert.AreEqual((true, TimeSpan.FromSeconds(10)), (window.Timer.IsEnabled, window.Timer.Interval));
        tray.Click();
        Assert.IsInstanceOfType<App.Screens.OverviewScreen>(window.Place.Content);
        await Until(() => Buttons(window).Any(b => b.DataContext is OverviewRow));
        Click(Buttons(window).First(b => b.DataContext is OverviewRow));
        Assert.IsInstanceOfType<App.Screens.RecordingScreen>(window.Place.Content);
        tray.Click(); // the section in the menu is the same
        Assert.IsInstanceOfType<App.Screens.OverviewScreen>(window.Place.Content);

        state = OverviewTests.State();
        await Until(() => tray.Icon.Icon == quiet);
        window.Sections.SelectedIndex = 3;
        tray.Click(); // no affair: the window as it was
        Assert.IsInstanceOfType<App.Screens.SettingsScreen>(window.Place.Content);

        state = OverviewTests.State(OverviewTests.Numbered(1, RecordingPageTests.Item(StepName.Selection, StepState.WaitsForCamera), new string('a', 200)));
        await Until(() => tray.Icon.Text.Length == 127);

        // Every form is a picture of its own.
        var forms = new[] { OverviewTests.State(), affair, OverviewTests.State() with { Paused = true }, State() with { Key = OverviewTests.Works, Recordings = new([RecordingPageTests.Item(StepName.Speech, StepState.Running)]) } }.Select(s =>
        {
            tray.Show(s);
            using var picture = tray.Icon.Icon!.ToBitmap();
            if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                picture.Save(System.IO.Path.Combine(shots, $"tray-{TrayIcon.From(s).Form}.png"));
            return string.Concat(from y in Enumerable.Range(0, picture.Height) from x in Enumerable.Range(0, picture.Width) select picture.GetPixel(x, y).A > 128 ? '#' : '.');
        });
        Assert.AreEqual(4, forms.Distinct().Count());
        window.MayClose = true;
        window.Close();
    });

    /// <summary>UI-5: "Выйти" while the state is being read: the icon is gone by the time the answer comes.</summary>
    [TestMethod]
    public void Ui5_TheExitDuringALook() => OnWindowThread(async () =>
    {
        using var answer = new ManualResetEventSlim(true);
        Tray? tray = null;
        var seen = 0;
        var window = new MainWindow(() =>
        {
            answer.Wait();
            return OverviewTests.State();
        }, Palette.Light)
        {
            Seen = s =>
            {
                seen++;
                tray?.Show(s);
            },
        };
        tray = new Tray(window.Open, window.OpenOverview, () => { }, () => false, _ => { });
        await Until(() => seen == 1); // the first look comes with the window itself
        answer.Reset();
        var look = window.RefreshAsync();
        window.MayClose = true;
        window.Close();
        tray.Dispose();
        answer.Set();
        await look;
    });

    /// <summary>NOTE-1, NOTE-7: the window was closed with the cursor in a field (UI-7).</summary>
    [TestMethod]
    public void Note7_AFocusedFieldDoesNotStopTheIcon() => OnWindowThread(async () =>
    {
        var seen = 0;
        var window = new MainWindow(() => OverviewTests.State(), Palette.Light) { Seen = _ => seen++ };
        await Until(() => seen == 1);
        System.Windows.Input.FocusManager.SetFocusedElement(window, new TextBox());
        await window.RefreshAsync();
        Assert.AreEqual(2, seen);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>NOTE-9 with a real session: the button takes the affair away until a new series, also after a restart.</summary>
    [TestMethod]
    public void Note9_TheButtonIsForThisSeries() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        string[] all = [.. Enumerable.Range(1, 8).Select(n => $"{1000000000 + n}")];
        await bench.FillAsync(recordings: all);
        await bench.DoAsync("run");
        Set("chat = NULL", 1, 8);
        Set("chat = 'none'", 1, 3);
        var session = Open();
        Assert.IsTrue(IsAffair());
        var window = new MainWindow(session.Read, Palette.Light)
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Do = session.Actions.DoAsync,
        };
        window.Show();
        await Until(() => Buttons(window).Any(b => b.Content is "Понятно"));
        Click(Buttons(window).Single(b => b.Content is "Понятно"));
        await Until(() => !Buttons(window).Any(b => b.Content is "Понятно"));
        window.MayClose = true;
        window.Close();
        session.Change(d => d.Write(t =>
        {
            Notices.Write(t, new HashSet<string> { "a" }); // NOTE-1 keeps its own there
            return "";
        }));
        await session.DisposeAsync();

        session = Open();
        Set("chat = 'none'", 4, 4);
        Assert.IsFalse(IsAffair(), "the same series");
        Set("chat = 'yes'", 5, 5);
        Set("chat = 'none'", 6, 8);
        Assert.IsTrue(IsAffair(), "a new one");
        await session.DisposeAsync();

        Session Open() => Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        bool IsAffair() => Overview.From(session.Read()).Affairs.Any(a => a.Key == "chat");

        void Set(string what, int from, int to)
        {
            using var database = bench.Folder.Open();
            database.Write(_ => { database.Connection.Execute($"UPDATE recordings SET {what} WHERE id BETWEEN '{all[from - 1]}' AND '{all[to - 1]}'"); });
        }
    });

    /// <summary>SET-4 with a real session: the switch is kept, "Прослушать" sounds also when it is off.</summary>
    [TestMethod]
    public void Set4_TheSwitchOfTheSound() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        await bench.FillAsync();
        await bench.DoAsync("run");
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        var (sounds, fails) = (0, false);
        var window = new MainWindow(session.Read, Palette.Light)
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -5000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Change = change => fails ? null : session.Change(change),
            PlaySound = () => sounds++,
        };
        window.Show();
        window.Sections.SelectedIndex = 3;
        var block = ((App.Screens.SettingsScreen)window.Place.Content).Sound;
        await Until(() => block.Switch.IsChecked == true); // from the start
        Toggle();
        await Until(() => !Kept());
        await window.RefreshAsync();
        Assert.IsFalse(block.Switch.IsChecked);
        Assert.AreEqual(0, sounds);
        Click(block.Listen);
        Assert.AreEqual(1, sounds);
        fails = true;
        Toggle();
        await Until(() => window.Said.IsVisible);
        Assert.AreEqual(("Не сохранено: ошибка программы.", false, false), (window.SaidWords.Text, block.Switch.IsChecked, Kept()));
        window.MayClose = true;
        window.Close();

        bool Kept() => bench.Look(d => CommonSettings.Read(d.Connection)).Sound;

        void Toggle()
        {
            block.Switch.IsChecked = !block.Switch.IsChecked;
            Click(block.Switch);
        }
    });

    /// <summary>NOTE-4: the file is in the program and Windows can play it.</summary>
    [TestMethod]
    public void Note4_TheFileIsInTheProgram()
    {
        using var file = typeof(Tray).Assembly.GetManifestResourceStream("notify.wav");
        using var player = new SoundPlayer(file);
        player.Load();
        Assert.IsTrue(player.IsLoadCompleted);
    }

    /// <summary>NOTE-4: nobody waits for the sound, and one that does not work out is only silence.</summary>
    [TestMethod]
    public void Note4_TheWindowDoesNotWaitAndWithoutADeviceItIsQuiet()
    {
        using ManualResetEventSlim begun = new(), end = new();
        var device = App.Sound.Device;
        App.Sound.Device = () =>
        {
            begun.Set();
            Assert.IsTrue(end.Wait(TimeSpan.FromSeconds(30)));
            throw new InvalidOperationException("there is no device");
        };
        try
        {
            App.Sound.Play();
            Assert.IsTrue(begun.Wait(TimeSpan.FromSeconds(30))); // it sounds, and we are here already
        }
        finally
        {
            App.Sound.Device = device;
            end.Set();
        }

        if (waveOutGetNumDevs() == 0) // as on CI; where there is a device nothing may sound
            device();
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();
}
