using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipForge.App;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;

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
                var window = Make(() => State(), palette, textScale);
                (window.Width, window.Height) = (width, height);
                window.Show();
                await window.RefreshAsync();
                await Until(() => Texts(window).Any(t => t.Text == "Обрабатывается стрим primer_studio"));
                window.UpdateLayout();

                if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } folder)
                    Shoot(window, Path.Combine(folder, $"overview-{width}x{height}-{textScale * 100:0}-{palette}.png"));

                var narrow = width < 58 * 14 * textScale;
                Assert.AreEqual(narrow ? Dock.Top : Dock.Left, DockPanel.GetDock(window.MenuPlace));
                var side = Texts(window).Single(t => t.Text == "Работа");
                var main = Texts(window).Single(t => t.Text == "Последние записи");
                Assert.AreEqual(narrow, Place(side).Top > Place(main).Bottom, "the right column goes down");
                foreach (var text in Texts(window).Where(t => t.Text != ""))
                {
                    Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, Place(text).Right, text.Text);
                    Assert.IsNull(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(text), $"cut: {text.Text}");
                }

                window.MayClose = true;
                window.Close();

                Rect Place(FrameworkElement of) => of.TransformToAncestor(window.Shell).TransformBounds(new Rect(of.RenderSize));
            }
    });

    [TestMethod]
    public void Ui4_OnlyWhatIsWrittenIsInTheMenu() => OnWindowThread(() =>
    {
        var window = Make(() => State());
        window.Show();
        window.UpdateLayout();
        CollectionAssert.AreEqual(new[] { "Обзор" }, window.Sections.Items.Cast<App.MenuItem>().Select(i => i.Name).ToList());
        window.MayClose = true;
        window.Close();
        return Task.CompletedTask;
    });

    [TestMethod]
    public void Ui5_TheCrossAndMinimizeOnlyHide() => OnWindowThread(() =>
    {
        var window = Make(() => State());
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
        window.MayClose = true;
        window.Close();
        Assert.IsTrue(closed);
        return Task.CompletedTask;
    });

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

    private static IEnumerable<TextBlock> Texts(DependencyObject of)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(of); i++)
        {
            var child = VisualTreeHelper.GetChild(of, i);
            if (child is TextBlock { IsVisible: true } text)
                yield return text;
            foreach (var below in Texts(child))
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
