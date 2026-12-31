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
        window.Sections.SelectedIndex = 1;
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
        window.Sections.SelectedIndex = 1;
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
        window.Sections.SelectedIndex = 1;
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
}
