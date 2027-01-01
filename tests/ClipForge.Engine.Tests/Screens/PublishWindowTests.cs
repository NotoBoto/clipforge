using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.App;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Publishing;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>SET-8 in the window, with a real session and the service on 127.0.0.1.</summary>
public partial class WindowTests
{
    /// <summary>Nothing but this PC can be asked; <paramref name="gate"/> holds the requests.</summary>
    private sealed class OnlyHere(Func<Task>? gate) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Assert.IsTrue(request.RequestUri!.IsLoopback, request.RequestUri.Host);
            await (gate?.Invoke() ?? Task.CompletedTask).WaitAsync(cancel);
            return await base.SendAsync(request, cancel);
        }
    }

    private static Session OpenForPublishing(Bench bench, FakeZernio service, Func<Task>? gate = null)
    {
        var secrets = Path.Combine(bench.Folder.Data.Root, "keys");
        Directory.CreateDirectory(secrets);
        return Session.Open(bench.Folder.Data.Root, bench.Around with
        {
            Secrets = secrets,
            Zernio = service.At,
            Network = () => new OnlyHere(gate),
            Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel),
        })!;
    }

    private static MainWindow OfSettings(Session session, List<string> opened, Func<ScreenState>? read = null, Palette palette = Palette.Light, double textScale = 1) => new(read ?? session.Read, palette, textScale)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -5000,
        ShowActivated = false,
        ShowInTaskbar = false,
        Change = session.Change,
        Publishing = session.Publishing,
        Explorer = opened.Add,
        Data = @"D:\Primer\clipforge",
    };

    private static async Task<App.Screens.Settings.PublishBlock> OpenPublishingAsync(MainWindow window)
    {
        window.Show();
        window.Sections.SelectedIndex = 2;
        await Until(() => window.Place.Content is App.Screens.SettingsScreen { Publish.IsVisible: true });
        window.UpdateLayout();
        return ((App.Screens.SettingsScreen)window.Place.Content).Publish;
    }

    private static List<Button> Offers(App.Screens.Settings.PublishBlock block)
    {
        block.UpdateLayout();
        return [.. Below(block.Accounts).OfType<Button>().Where(b => b.IsVisible)];
    }

    private static void Toggle(CheckBox box)
    {
        box.IsChecked = !box.IsChecked;
        Click(box);
    }

    /// <summary>KEY-1, KEY-2, PSET-1…PSET-5, TEXT-1, UI-9: from nothing to publishing and back.</summary>
    [TestMethod]
    public void Set8_TheWholeWay() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using var service = new FakeZernio();
        await using var session = OpenForPublishing(bench, service);
        List<string> opened = [];
        var window = OfSettings(session, opened);
        var block = await OpenPublishingAsync(window);
        PublishSettings Saved() => bench.Look(d => PublishSettings.Read(d.Connection));
        string[] Focused() => [((FrameworkElement)FocusManager.GetFocusedElement(window)).Name];

        // Nothing can be turned on, and nobody is asked without a key.
        Assert.AreEqual((false, false, false, false), (block.Connect.IsEnabled, block.Consent.IsEnabled, block.Switch.IsEnabled, block.DeleteKey.IsVisible));
        Assert.AreEqual("Включить нельзя. Сначала сохраните ключ Zernio.", block.SwitchWords.Text);
        Assert.IsEmpty(service.Calls);

        // A key that is not taken is not kept; its words stay under the field.
        block.Key.Password = "sk_wrong";
        Click(block.SaveKey);
        await Until(() => block.KeyError.Text != "");
        Assert.AreEqual("Zernio не принял ключ. Вставьте новый ключ в настройках.", block.KeyError.Text);
        Assert.IsFalse(session.Publisher.HasKey);
        block.Key.Password = FakeZernio.Key;
        Click(block.SaveKey);
        await Until(() => Offers(block).Count == 1);
        Assert.AreEqual(("", "", true), (block.Key.Password, block.KeyError.Text, session.Publisher.HasKey));
        Assert.DoesNotContain(FakeZernio.Key, string.Concat(Texts(window).Select(t => t.Text)));
        await Until(() => block.DeleteKey.IsVisible);

        Click(block.Connect);
        await Until(() => opened.Count == 1);
        Assert.AreEqual($"\"{new Uri(service.At.Old, "/login")}\"", opened[0]);

        Assert.AreEqual("Выбрать @invented", System.Windows.Automation.AutomationProperties.GetName(Offers(block)[0]));
        Click(Offers(block)[0]);
        await Until(() => Saved().Account == "a1" && block.Consent.IsEnabled);
        Assert.IsFalse(block.Switch.IsEnabled);
        Assert.Contains("видимыми всем, в аккаунт @invented.", (string)System.Windows.Automation.AutomationProperties.GetName(block.Consent));
        Toggle(block.Consent);
        Assert.IsTrue(block.Switch.IsEnabled);
        Assert.IsFalse(Saved().On);
        Toggle(block.Switch);
        await Until(() => block.State.Text == "Публикация включена");
        Assert.AreEqual((true, "Публикация включена. Принятые клипы выйдут в @invented", false), (Saved().On, window.SaidWords.Text, block.Consent.IsVisible));

        // The numbers: the nearest allowed one, with a way back.
        await PutAsync(block.PerDay, "99", () => Saved().PerDay == 15);
        Assert.AreEqual("Можно от 1 до 15. Сохранено: 15", window.SaidWords.Text);
        Click(window.Undo);
        await Until(() => Saved().PerDay == 4 && !block.PerDay.Input.IsReadOnly);
        block.Heading.Focus();
        await PutAsync(block.Gap, "90", () => Saved().GapMinutes == 90);
        await PutAsync(block.Shelf, "100", () => Saved().ShelfDays == 90);
        await PutAsync(block.To, "9", () => Saved().ToHour == 11);
        Assert.AreEqual("Можно от 11 до 24. Сохранено: 11. Конец должен быть позже начала.", window.SaidWords.Text);
        await PutAsync(block.From, "23", () => block.From.Input.Text == "10" && window.SaidWords.Text == "Можно от 0 до 10. Сохранено: 10");

        // The text: the example while it is typed, the warning, and a refused one is not lost.
        block.Before.Input.Text = "Смот";
        Assert.AreEqual(("Смот\n[подпись от нейросети]", ""), (block.Example.Text, Saved().Before));
        await PutAsync(block.Before, "Смотри стрим", () => block.Example.Text == "Смотри стрим\n[подпись от нейросети]");
        Assert.IsFalse(block.Warning.IsVisible);
        await PutAsync(block.After, new string('я', 2100), () => block.Warning.IsVisible);
        Assert.StartsWith("Для подписи осталось знаков: 87.", block.WarningWords.Text);
        var tooLong = new string('ж', 2201);
        await PutAsync(block.After, tooLong, () => window.SaidWords.Text?.StartsWith("Не сохранено.") == true);
        Assert.AreEqual(("Не сохранено. Свой текст длиннее 2200 знаков: TikTok такой не примет.", tooLong, new string('я', 2100)), (window.SaidWords.Text, block.After.Input.Text, Saved().After));
        await PutAsync(block.After, "#пример", () => Saved().After == "#пример");

        // Another account: first the question; "Esc" and "Оставить" change nothing.
        service.Instead["GET accounts"] = (200, """{"data": [{"id": "a1", "platform": "tiktok", "status": "connected", "username": "invented"}, {"id": "a4", "platform": "tiktok", "status": "connected", "username": "invented_two"}]}""");
        Click(block.Again);
        await Until(() => Offers(block).Count == 1 && block.Accounts.Items.Count == 2);
        Click(Offers(block)[0]);
        Assert.AreEqual(("KeepAccount", true, "Сменить аккаунт на @invented_two?"), (Focused()[0], ((App.Screens.SettingsScreen)window.Place.Content).IsAsking, block.AccountTitle.Text));
        block.KeepAccount.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Escape) { RoutedEvent = UIElement.KeyDownEvent });
        Assert.AreEqual((false, "a1", true), (block.IsAsking, Saved().Account, Saved().On));
        Click(Offers(block)[0]);
        Click(block.SwitchAccount);
        await Until(() => block.Consent.IsVisible);
        Assert.AreEqual(("a4", false, false, false), (Saved().Account, Saved().On, block.Consent.IsChecked == true, block.Switch.IsEnabled)); // the former consent was for another one

        // The consent is for the account that was read: another one meanwhile is refused, and the switch goes back.
        Toggle(block.Consent);
        using (var database = bench.Folder.Open())
            PublishSettings.Change(database, s => s with { Account = "a1" });
        Toggle(block.Switch);
        await Until(() => window.SaidWords.Text == "Не сохранено. Аккаунт сменился, посмотрите ещё раз.");
        await Until(() => block.Switch.IsChecked == false && block.Consent.IsChecked == false);
        Assert.IsFalse(Saved().On);

        // The key goes only after the question, and the publishing is off first.
        Toggle(block.Consent);
        Toggle(block.Switch);
        await Until(() => Saved().On && block.Switch.IsChecked == true);
        Click(block.DeleteKey);
        Assert.AreEqual("KeepKey", Focused()[0]);
        Click(block.KeepKey);
        Assert.AreEqual(("DeleteKey", true), (Focused()[0], session.Publisher.HasKey));
        Click(block.DeleteKey);
        Click(block.DropKey);
        await Until(() => !session.Publisher.HasKey && !block.DeleteKey.IsVisible);
        Assert.AreEqual((false, 0), (Saved().On, block.Accounts.Items.Count));
        Assert.IsEmpty(service.Posts);
        window.MayClose = true;
        window.Close();

        async Task PutAsync(App.Screens.NumberField field, string text, Func<bool> until)
        {
            await Until(() => !field.Input.IsReadOnly);
            field.Input.Text = text;
            Leave(field.Input);
            await Until(until);
            await Until(() => !field.Input.IsReadOnly);
        }
    });

    /// <summary>ONCE-6, and a service that is silent: the window lives, and turning off does not wait for it.</summary>
    [TestMethod]
    public void Set8_StoppedAndWithoutTheNetwork() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using var service = new FakeZernio();
        TaskCompletionSource? gate = null;
        await using var session = OpenForPublishing(bench, service, () => gate?.Task ?? Task.CompletedTask);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        using (var database = bench.Folder.Open())
        {
            PublishSettings.Change(database, s => s with { Account = "a1" });
            PublishSettings.Change(database, s => s with { On = true });
            Releases.Stop(database.Connection, "База вернулась к копии. Проверьте настройки публикации");
        }

        service.Instead["GET accounts"] = (0, "");
        var window = OfSettings(session, []);
        var block = await OpenPublishingAsync(window);
        await Until(() => block.AccountWords.Text == "Имена аккаунтов узнать не получилось. Нет связи с Zernio.");
        Assert.AreEqual((true, false, "Продолжить публикацию"), (block.Resume.IsVisible, block.Resume.IsEnabled, System.Windows.Automation.AutomationProperties.GetName(block.Resume)));

        service.Instead.Clear();
        gate = new();
        Click(block.Again);
        Assert.AreEqual(("Спрашиваем…", "Спрашиваем у Zernio имена аккаунтов…"), (block.Again.Content, block.AccountWords.Text));
        Toggle(block.Switch);
        await Until(() => !bench.Look(d => PublishSettings.Read(d.Connection)).On);
        gate.SetResult();
        await Until(() => block.Resume.IsEnabled);
        Assert.AreEqual("Продолжить публикацию в @invented", System.Windows.Automation.AutomationProperties.GetName(block.Resume));
        Click(block.Resume);
        await Until(() => !block.Resume.IsVisible);
        Assert.IsNull(bench.Look(d => PublishSettings.Read(d.Connection)).Stopped);
        await Until(() => window.SaidWords.Text == "Остановка снята. Публикация выключена, включить её можно ниже");

        // The names are asked once for the session.
        var calls = service.Calls.Count;
        window.Sections.SelectedIndex = 0;
        window.Sections.SelectedIndex = 2;
        block = ((App.Screens.SettingsScreen)window.Place.Content).Publish;
        await Until(() => block.Accounts.Items.Count == 1);
        Assert.HasCount(calls, service.Calls);
        window.MayClose = true;
        window.Close();
    });

    [TestMethod]
    [DataRow(1120, 740)]
    [DataRow(800, 640)]
    [DataRow(560, 480)]
    public void Set8_NothingIsCut(int width, int height) => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using var service = new FakeZernio();
        service.Instead["GET accounts"] = (200, """{"data": [{"id": "a1", "platform": "tiktok", "status": "connected", "username": "primer_clips"}, {"id": "a4", "platform": "tiktok", "status": "connected", "username": "a_very_long_name_of_24ch"}]}""");
        await using var session = OpenForPublishing(bench, service);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        await session.Publishing.LookAsync();
        var (ready, on) = (PublishBlockTests.Ready, PublishBlockTests.On);
        var text = on.Settings with { Before = "Смотри стримы каждый вечер", After = "#пример #клипы\n@primer_studio" };
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
            {
                var now = ready with { HasKey = false, Settings = ready.Settings with { Account = null } };
                var window = OfSettings(session, [], () => State() with { Publish = now }, palette, textScale);
                (window.Width, window.Height) = (width, height);
                var block = await OpenPublishingAsync(window);
                foreach (var (name, state) in new (string, PublishState)[]
                {
                    ("1-no-key", now),
                    ("2-no-account", ready with { Settings = ready.Settings with { Account = null } }),
                    ("3-off", ready),
                    ("4-agreed", ready with { Waiting = 2 }),
                    ("5-on", on with { Settings = text, Waiting = 3, NextAt = PublishBlockTests.Now.AddHours(2) }),
                    ("6-problem", on with { Problem = "Zernio не принял ключ. Вставьте новый ключ в настройках" }),
                    ("7-stopped", on with { Settings = text with { Stopped = "База вернулась к копии. Проверьте настройки публикации" } }),
                    ("8-long", on with { Settings = text with { After = string.Join(' ', Enumerable.Repeat("#пример", 260)) } }),
                    ("9-account", on with { Settings = text, Waiting = 3, NextAt = PublishBlockTests.Now.AddHours(22) }),
                })
                {
                    now = state;
                    await window.RefreshAsync();
                    await Until(() => ((Engine.Screens.PublishBlock)block.DataContext).Settings == state.Settings && ((Engine.Screens.PublishBlock)block.DataContext).HasKey == state.HasKey);
                    await Until(() => block.State.Text == PublishBlock.From(state, session.Publishing.Accounts, false, "", null, false).Title);
                    if (name == "4-agreed")
                        Toggle(block.Consent);
                    if (name == "9-account")
                        Click(Offers(block)[0]);
                    window.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots && palette != Palette.Contrast)
                        ShootWhole(window, block, Path.Combine(shots, $"publish-{name}-{width}-{textScale * 100:0}-{palette}.png"));
                    NothingIsCut(window);
                    if (palette == Palette.Light && textScale == 1)
                        EverythingHasAName(window, name);
                    foreach (var button in Buttons(window))
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, button.TransformToAncestor(window.Shell).TransformBounds(new Rect(button.RenderSize)).Right, $"{name}: {button.Content}");
                }

                window.MayClose = true;
                window.Close();
            }

        Assert.IsEmpty(service.Posts);
    });

    /// <summary>The whole block, although the window shows only a part of it.</summary>
    private static void ShootWhole(MainWindow window, FrameworkElement block, string path)
    {
        var picture = new System.Windows.Media.Imaging.RenderTargetBitmap((int)block.ActualWidth, (int)block.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var drawing = new System.Windows.Media.DrawingVisual();
        using (var canvas = drawing.RenderOpen())
        {
            canvas.DrawRectangle(window.Background, null, new Rect(block.RenderSize));
            canvas.DrawRectangle(new System.Windows.Media.VisualBrush(block) { ViewboxUnits = System.Windows.Media.BrushMappingMode.Absolute, Viewbox = new Rect((Point)System.Windows.Media.VisualTreeHelper.GetOffset(block), block.RenderSize) }, null, new Rect(block.RenderSize));
        }

        picture.Render(drawing);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(picture) } }.Save(file);
    }
}
