using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.App;
using ClipForge.App.Screens;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Twitch;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>CHN-1 and OVR-2 in the window with a real session.</summary>
public partial class WindowTests
{
    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Ovr2_Chn1_TheFirstChannel(int width, int height) => OnWindowThread(async () =>
    {
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                using var bench = new Bench();
                await using var session = OpenWith(bench, InventedTwitch.Some());
                TaskCompletionSource? answer = null;
                var window = new MainWindow(session.Read, palette, textScale)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -5000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Width = width,
                    Height = height,
                    Hand = session.Hand,
                    AddChannel = async typed =>
                    {
                        await (answer = new()).Task;
                        return await session.AddChannelAsync(typed);
                    },
                };
                window.Show();
                await Until(() => Texts(window.Place).Any(t => t.Text == "Добавьте первый канал"));
                var screen = (OverviewScreen)window.Place.Content;
                var block = screen.First;
                CollectionAssert.AreEqual(new[] { block.Go }, Buttons(window).ToList()); // nothing else is on the screen
                CollectionAssert.AreEqual(new[] { "Добавьте первый канал", "Когда стрим на нём закончится, программа скачает запись и сделает из неё вертикальные клипы.", "Имя канала или ссылка", "Добавить" },
                    Texts(window.Place).Select(t => t.Text).ToList());
                Look("empty");

                // UI-7: by the keyboard; the focus stays in the field, a second press does nothing.
                const string typed = "https://www.twitch.tv/Lampovo";
                block.Input.Text = typed;
                Enter();
                var first = answer;
                Enter();
                Assert.AreSame(first, answer);
                Assert.AreEqual((true, false, "Проверяем на Twitch…"), (block.Input.IsReadOnly, block.Go.IsEnabled, block.Go.Content));
                Assert.AreSame(block.Input, FocusManager.GetFocusedElement(window));
                Look("waits");
                answer!.SetResult();
                await Until(() => block.Error.IsVisible);
                Assert.AreEqual((typed, false, true, "Добавить"), (block.Input.Text, block.Input.IsReadOnly, block.Go.IsEnabled, block.Go.Content));
                Assert.StartsWith("Twitch не знает такого канала.", block.Error.Text);
                Assert.AreEqual(block.Error.Text, System.Windows.Automation.AutomationProperties.GetHelpText(block.Input));
                Look("unknown");

                // The user leaves during the check, and the answer is a refusal: it is said, and it waits in the field with the name.
                Click(block.Go);
                window.Sections.SelectedIndex = 2;
                window.Say(null);
                answer!.SetResult();
                await Until(() => window.SaidWords.Text.StartsWith("Twitch не знает такого канала.", StringComparison.Ordinal));
                window.Sections.SelectedIndex = 0;
                block = ((OverviewScreen)window.Place.Content).First;
                await Until(() => block.Error.IsVisible);
                Assert.AreEqual((typed, true, window.SaidWords.Text), (block.Input.Text, block.Go.IsEnabled, block.Error.Text));

                block.Input.Text = "primer_studio";
                Click(block.Go);
                Assert.IsFalse(block.Error.IsVisible);
                if (textScale == 1) // the window goes to the tray meanwhile
                    window.Hide();
                answer!.SetResult();
                await Until(() => window.SaidWords.Text == "Канал добавлен.");
                window.Show();
                await Until(() => window.Place.Content is ChannelScreen { Heading.Text: "primer_studio" });
                Assert.AreSame(((ChannelScreen)window.Place.Content).Heading, FocusManager.GetFocusedElement(window));
                Assert.AreEqual(1, window.Sections.SelectedIndex);
                Look("added");

                // The next one: in the list of the channels.
                window.Sections.SelectedIndex = 0;
                await Until(() => window.Place.Content is OverviewScreen { Rest.IsVisible: true, First.IsVisible: false });
                window.Sections.SelectedIndex = 1;
                await Until(() => Buttons(window).Any(b => b.DataContext is Engine.Screens.ChannelRow));
                block = ((ChannelsScreen)window.Place.Content).New;
                Assert.AreEqual("", block.Input.Text); // what is added does not stay in the field
                Look("list");
                block.Input.Text = "PRIMER_STUDIO";
                Click(block.Go);
                answer!.SetResult();
                await Until(() => block.Error.IsVisible);
                Assert.AreEqual("Этот канал уже добавлен.", block.Error.Text);

                // The user is back before the refusal.
                block.Input.Text = typed;
                Click(block.Go);
                window.Sections.SelectedIndex = 2;
                window.Sections.SelectedIndex = 1;
                block = ((ChannelsScreen)window.Place.Content).New;
                Assert.AreEqual((typed, true, false), (block.Input.Text, block.Input.IsReadOnly, block.Go.IsEnabled));
                answer!.SetResult();
                await Until(() => block.Error.IsVisible);
                Assert.AreEqual((typed, false, true), (block.Input.Text, block.Input.IsReadOnly, block.Go.IsEnabled));
                Assert.StartsWith("Twitch не знает такого канала.", block.Error.Text);

                block.Input.Text = "twitch.tv/kofe_i_kod";
                Click(block.Go);
                answer!.SetResult();
                await Until(() => window.Place.Content is ChannelScreen { Heading.Text: "kofe_i_kod" });
                await Until(() => Buttons(window).Any(b => b.Content is "Обработать последнюю запись")); // CHN-3

                // The user has gone to another screen: it is not taken away.
                window.OpenChannel(null);
                block = ((ChannelsScreen)window.Place.Content).New;
                block.Input.Text = "lampovo_live";
                Click(block.Go);
                window.Sections.Focus();
                window.Sections.SelectedIndex = 2;
                window.Say(null);
                answer!.SetResult();
                await Until(() => window.SaidWords.Text == "Канал добавлен.");
                Assert.IsInstanceOfType<SettingsScreen>(window.Place.Content);

                // CHN-8: from a lost channel to the field. Not before the first check, which would find the channel again.
                await Until(() => session.Read().Channels is not null);
                using (var database = bench.Folder.Open())
                    Engine.Data.Sql.Execute(database.Connection, "UPDATE channels SET gone = 1 WHERE name = 'primer_studio'");
                await window.RefreshAsync();
                window.OpenChannel("primer_studio");
                await Until(() => Buttons(window).Any(b => b.Content is "Добавить под новым именем"));
                Look("lost");
                Click(Buttons(window).Single(b => b.Content is "Добавить под новым именем"));
                Assert.IsInstanceOfType<ChannelsScreen>(window.Place.Content);
                window.MayClose = true;
                window.Close();

                void Enter() => block.Input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter) { RoutedEvent = UIElement.KeyDownEvent });

                void Look(string name)
                {
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots)
                        Shoot(window, Path.Combine(shots, $"add-{name}-{width}x{height}-{textScale * 100:0}-{palette}.png"));
                    NothingIsCut(window);
                    foreach (var button in Buttons(window))
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, button.TransformToAncestor(window.Shell).TransformBounds(new Rect(button.RenderSize)).Right, $"{name}: {button.Content}");
                }
            }
    });
}
