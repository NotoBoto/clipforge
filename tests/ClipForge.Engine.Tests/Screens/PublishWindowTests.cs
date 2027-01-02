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

    private static MainWindow OfSettings(Session session, List<string> opened, Func<ScreenState>? read = null, Palette palette = Palette.Light, double textScale = 1, TimeProvider? clock = null, DrawnPlayer? player = null) => new(read ?? session.Read, palette, textScale)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -5000,
        ShowActivated = false,
        ShowInTaskbar = false,
        Change = session.Change,
        Publishing = session.Publishing,
        Browser = opened.Add,
        Clock = clock ?? TimeProvider.System,
        Player = () => player ?? new DrawnPlayer(),
        Data = @"D:\Primer\clipforge",
    };

    private static async Task<App.Screens.Settings.PublishBlock> OpenPublishingAsync(MainWindow window)
    {
        window.Show();
        window.Sections.SelectedIndex = 3;
        await Until(() => window.Place.Content is App.Screens.SettingsScreen { Publish.IsVisible: true });
        window.UpdateLayout();
        return ((App.Screens.SettingsScreen)window.Place.Content).Publish;
    }

    private static void Toggle(CheckBox box)
    {
        box.IsChecked = !box.IsChecked;
        Click(box);
    }

    private static App.Screens.Settings.PublishCard CardOf(App.Screens.Settings.PublishBlock block, string account) => block.Cards.Children.OfType<App.Screens.Settings.PublishCard>().First(c => (string)c.Tag == account);

    private static List<App.Screens.Settings.PublishStreamer> StreamersOf(App.Screens.Settings.PublishBlock block) => [.. block.Streamers.Children.OfType<App.Screens.Settings.PublishStreamer>()];

    private static void Choose(App.Screens.Settings.PublishStreamer streamer, string name) => streamer.Choice.SelectedItem = streamer.Choice.Items.OfType<AccountChoice>().First(c => c.Name == name);

    private static void Press(UIElement on, Key key) => on.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(on)!, 0, key) { RoutedEvent = UIElement.KeyDownEvent });

    private static string NameOf(DependencyObject of) => System.Windows.Automation.AutomationProperties.GetName(of);

    private const string TwoAccounts = """{"data": [{"id": "a1", "platform": "tiktok", "status": "connected", "username": "invented"}, {"id": "a4", "platform": "tiktok", "status": "connected", "username": "invented_two"}]}""";

    private static void AddStreamers(Bench bench)
    {
        using var database = bench.Folder.Open();
        foreach (var name in new[] { "channel_one", "channel_two" })
            Engine.Channels.Channel.Set(database, Engine.Channels.Profile.Parse($$"""{"name": "{{name}}", "selection_card": "Выдуманная карточка"}"""));
    }

    /// <summary>KEY-1, KEY-2, PSET-1…PSET-6, TEXT-1, UI-9: from nothing to two accounts and back.</summary>
    [TestMethod]
    public void Set8_TheWholeWay() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        AddStreamers(bench);
        using var service = new FakeZernio();
        await using var session = OpenForPublishing(bench, service);
        List<string> opened = [];
        var waiting = 0; // clips of every streamer in the queue, as the window sees them
        var window = OfSettings(session, opened, () => session.Read() is var state && state.Publish is { } publish
            ? state with { Publish = publish with { Streamers = [.. publish.Streamers.Select(s => s with { Waiting = waiting })] } } : state);
        var block = await OpenPublishingAsync(window);
        PublishSettings Saved(string account = "a1") => bench.Look(d => PublishSettings.Read(d.Connection, account));
        PublishCommon Common() => bench.Look(d => PublishCommon.Read(d.Connection));
        string? AccountOf(string name) => bench.Look(d => PublishSettings.AccountOf(d.Connection, Engine.Channels.WatchedChannel.Read(d.Connection).Single(c => c.Name == name).Id));
        string Focused() => ((FrameworkElement)FocusManager.GetFocusedElement(window)).Name;

        // Without a key nothing can be chosen or turned on, and nobody is asked.
        Assert.AreEqual((false, false, 0, "Начните с ключа Zernio."), (block.Connect.IsEnabled, block.DeleteKey.IsVisible, block.Cards.Children.Count, ((PublishBlock)block.DataContext).Below));
        Assert.IsTrue(StreamersOf(block) is [{ Choice.IsEnabled: false, Streamer.Text: "channel_one" }, { Choice.IsEnabled: false }]);
        Assert.IsEmpty(service.Calls);

        // A key that is not taken is not kept; its words stay under the field.
        block.Key.Password = "sk_wrong";
        Click(block.SaveKey);
        await Until(() => block.KeyError.Text != "");
        Assert.AreEqual("Zernio не принял ключ. Вставьте новый ключ в настройках.", block.KeyError.Text);
        Assert.IsFalse(session.Publisher.HasKey);
        block.Key.Password = FakeZernio.Key;
        Click(block.SaveKey);
        await Until(() => block.Cards.Children.Count == 1);
        Assert.AreEqual(("", "", true), (block.Key.Password, block.KeyError.Text, session.Publisher.HasKey));
        Assert.DoesNotContain(FakeZernio.Key, string.Concat(Texts(window).Select(t => t.Text)));
        await Until(() => block.DeleteKey.IsVisible);

        Click(block.Connect);
        await Until(() => opened.Count == 1);
        Assert.AreEqual($"{new Uri(service.At.Old, "/login")}", opened[0]);
        service.Instead["GET accounts"] = (200, TwoAccounts);
        Click(block.Again);
        await Until(() => block.Cards.Children.Count == 2);
        var (one, two) = (CardOf(block, "a1"), CardOf(block, "a4"));
        Assert.AreEqual((true, false), (one.Fold.IsExpanded, two.Fold.IsExpanded)); // the only one was open

        // Each streamer has an account of its own.
        var streamers = StreamersOf(block);
        Assert.AreEqual("Аккаунт TikTok для channel_one", NameOf(streamers[0].Choice));
        Choose(streamers[0], "@invented");
        await Until(() => AccountOf("channel_one") == "a1" && window.SaidWords.Text == "channel_one: выбран @invented. Публикация в него пока выключена");
        Choose(streamers[1], "@invented_two");
        await Until(() => AccountOf("channel_two") == "a4");
        await Until(() => ((AccountCard)two.DataContext).Below == "Стример channel_two.");

        // The consent is asked before the first account only.
        Assert.AreEqual((false, true), (one.Switch.IsEnabled, one.Consent.IsVisible));
        Toggle(one.Consent);
        Assert.AreEqual((true, null), (one.Switch.IsEnabled, Common().AgreedAt));
        Assert.AreEqual("Публиковать в @invented", NameOf(one.Switch));
        Toggle(one.Switch);
        await Until(() => block.State.Text == "Публикация включена");
        Assert.AreEqual((true, false, "Публикация в @invented включена", false), (Saved().On, Saved("a4").On, window.SaidWords.Text, one.Consent.IsVisible));
        Assert.IsNotNull(Common().AgreedAt);
        two.Fold.IsExpanded = true;
        window.UpdateLayout();
        Assert.AreEqual((false, true), (two.Consent.IsVisible, two.Switch.IsEnabled));
        Toggle(two.Switch);
        await Until(() => Saved("a4").On && ((PublishBlock)block.DataContext).Below == "Принятые клипы выходят в @invented, @invented_two.");

        // The numbers are those of one account; the nearest allowed one, with a way back.
        await PutAsync(one.PerDay, "99", () => Saved().PerDay == 15);
        Assert.AreEqual(("Можно от 1 до 15. Сохранено: 15", 4), (window.SaidWords.Text, Saved("a4").PerDay));
        Click(window.Undo);
        await Until(() => Saved().PerDay == 4 && !one.PerDay.Input.IsReadOnly);
        block.Heading.Focus();
        await PutAsync(one.Gap, "90", () => Saved().GapMinutes == 90);
        // An hour is never replaced by another one.
        await PutAsync(one.To, "9", () => window.SaidWords.Text == "Не сохранено. Конец можно от 11 до 24: начало сейчас в 10:00. Чтобы заканчивать раньше, сначала измените начало.");
        await PutAsync(one.From, "22", () => window.SaidWords.Text == "Не сохранено. Начало можно от 0 до 21: конец сейчас в 22:00. Чтобы начинать позже, сначала измените конец.");
        Assert.AreEqual(("10", "22", 10, 22), (one.From.Input.Text, one.To.Input.Text, Saved().FromHour, Saved().ToHour));
        await PutAsync(one.To, "24", () => Saved().ToHour == 24);
        await PutAsync(one.From, "22", () => Saved().FromHour == 22);
        await PutAsync(two.PerDay, "2", () => Saved("a4").PerDay == 2);
        Assert.AreEqual((4, 90, 120), (Saved().PerDay, Saved().GapMinutes, Saved("a4").GapMinutes));
        await PutAsync(block.Shelf, "100", () => Common().ShelfDays == 90); // one for all

        // The text: the example while it is typed, the warning, and a refused one is not lost.
        one.Before.Input.Text = "Смот";
        Assert.AreEqual(("Смот\n[подпись от нейросети]", "", "[подпись от нейросети]"), (one.Example.Text, Saved().Before, two.Example.Text));
        Assert.StartsWith("Ещё не сохранено, клипы выходят с прежним текстом.", one.ExampleTitle.Text);
        await PutAsync(one.Before, "Смотри стрим", () => one.Example.Text == "Смотри стрим\n[подпись от нейросети]" && Saved().Before == "Смотри стрим");
        Assert.AreEqual((false, "Под клипом будет:"), (one.Warning.IsVisible, one.ExampleTitle.Text));
        await PutAsync(one.After, new string('я', 2100), () => one.Warning.IsVisible && Saved().After.Length == 2100);
        Assert.StartsWith("Для подписи осталось знаков: 87.", one.WarningWords.Text);
        var tooLong = new string('ж', 2201);
        await PutAsync(one.After, tooLong, () => window.SaidWords.Text?.StartsWith("Не сохранено.") == true);
        Assert.AreEqual(("Не сохранено. Свой текст длиннее 2200 знаков: TikTok такой не примет.", tooLong, new string('я', 2100)), (window.SaidWords.Text, one.After.Input.Text, Saved().After));
        Assert.StartsWith("Ещё не сохранено, клипы выходят с прежним текстом.", one.ExampleTitle.Text);
        await PutAsync(one.After, "#пример", () => Saved().After == "#пример" && one.ExampleTitle.Text == "Под клипом будет:");
        Assert.AreEqual("", Saved("a4").After);

        // Another account for a streamer with a queue: first the question; "Esc" and "Оставить" change nothing.
        waiting = 3;
        await window.RefreshAsync();
        await Until(() => ((PublishBlock)block.DataContext).Streamers[0].Waiting == 3); // if that look was refused, the window looks again in a second
        Choose(streamers[0], "@invented_two");
        Assert.AreEqual(("Keep", true, "Публиковать клипы channel_one в @invented_two?", "Из очереди уйдут клипы этого стримера: 3. Они останутся принятыми, но сами уже не выйдут."),
            (Focused(), ((App.Screens.SettingsScreen)window.Place.Content).IsAsking, streamers[0].QuestionTitle.Text, streamers[0].Consequences.Text));
        Press(streamers[0].Keep, Key.Escape);
        Assert.AreEqual((false, "a1", "@invented", "Choice"), (block.IsAsking, AccountOf("channel_one"), $"{streamers[0].Choice.SelectedItem}", Focused()));
        Choose(streamers[0], "@invented_two");
        Click(streamers[0].Keep);
        Assert.AreEqual((false, "a1"), (block.IsAsking, AccountOf("channel_one")));
        Choose(streamers[0], "@invented_two");
        Click(streamers[0].Replace);
        await Until(() => AccountOf("channel_one") == "a4" && window.SaidWords.Text == "channel_one: принятые клипы выйдут в @invented_two");

        // The answer is to what was read: another account meanwhile is refused, and the list shows it.
        Choose(streamers[0], "Не публиковать");
        Assert.AreEqual("Не публиковать клипы channel_one?", streamers[0].QuestionTitle.Text);
        using (var database = bench.Folder.Open())
            PublishSettings.Choose(database, Engine.Channels.WatchedChannel.Read(database.Connection).Single(c => c.Name == "channel_one").Id, "a1");
        Click(streamers[0].Replace);
        await Until(() => window.SaidWords.Text == "Не сохранено. Аккаунт стримера сменился, посмотрите ещё раз." && $"{streamers[0].Choice.SelectedItem}" == "@invented");
        Assert.AreEqual("a1", AccountOf("channel_one"));

        // The key goes only after the question, and every account is off first.
        Click(block.DeleteKey);
        Assert.AreEqual("KeepKey", Focused());
        Click(block.KeepKey);
        Assert.AreEqual(("DeleteKey", true), (Focused(), session.Publisher.HasKey));
        Click(block.DeleteKey);
        Click(block.DropKey);
        await Until(() => !session.Publisher.HasKey && !block.DeleteKey.IsVisible);
        Assert.AreEqual((false, false), (Saved().On, Saved("a4").On));
        Assert.AreEqual(("a1", "a4"), (AccountOf("channel_one"), AccountOf("channel_two")));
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

    /// <summary>ONCE-6, both stops, and a service that is silent: the window lives, and turning off does not wait for it.</summary>
    [TestMethod]
    public void Set8_StoppedAndWithoutTheNetwork() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        AddStreamers(bench);
        using var service = new FakeZernio();
        TaskCompletionSource? gate = null;
        await using var session = OpenForPublishing(bench, service, () => gate?.Task ?? Task.CompletedTask);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        using (var database = bench.Folder.Open())
        {
            var streamers = Engine.Channels.WatchedChannel.Read(database.Connection);
            PublishSettings.Choose(database, streamers[0].Id, "a1");
            PublishSettings.Choose(database, streamers[1].Id, "a4");
            PublishSettings.Change(database, "a1", s => s with { On = true });
            PublishSettings.Change(database, "a4", s => s with { On = true });
            PublishSettings.Stop(database.Connection, null, "База вернулась к копии. Проверьте настройки публикации");
            PublishSettings.Stop(database.Connection, "a4", "Zernio не даёт отправить клип");
        }

        service.Instead["GET accounts"] = (0, "");
        var window = OfSettings(session, []);
        var block = await OpenPublishingAsync(window);
        await Until(() => block.AccountWords.Text == "Имена аккаунтов узнать не получилось. Нет связи с Zernio.");
        var (one, two) = (CardOf(block, "a1"), CardOf(block, "a4"));
        Assert.AreEqual((true, false, "Продолжить публикацию в аккаунт …a1"), (block.Resume.IsVisible, block.Resume.IsEnabled, NameOf(block.Resume)));
        window.UpdateLayout();
        Assert.AreEqual((false, true, true, false), (one.Fold.IsExpanded, two.Fold.IsExpanded, two.Resume.IsVisible, two.Resume.IsEnabled)); // the stopped one is open

        service.Instead["GET accounts"] = (200, TwoAccounts);
        gate = new();
        Click(block.Again);
        Assert.AreEqual(("Спрашиваем…", "Спрашиваем у Zernio имена аккаунтов…"), (block.Again.Content, block.AccountWords.Text));
        Toggle(one.Switch);
        await Until(() => !bench.Look(d => PublishSettings.Read(d.Connection, "a1")).On);
        gate.SetResult();
        await Until(() => block.Resume.IsEnabled && two.Resume.IsEnabled);

        // Two buttons for two stops: the common one leaves the other in its place.
        Assert.AreEqual(("Снять общую остановку", "Продолжить публикацию в @invented_two"), (NameOf(block.Resume), NameOf(two.Resume)));
        Click(block.Resume);
        await Until(() => !block.Resume.IsVisible && window.SaidWords.Text == "Остановка снята, но клипы пока не уходят. Причина — в блоке «Публикация»");
        Assert.AreEqual((true, "Ждёт вас: @invented_two"), (two.Resume.IsVisible, block.State.Text));
        Assert.IsNotNull(bench.Look(d => PublishSettings.Read(d.Connection, "a4")).Stopped);
        Click(two.Resume);
        await Until(() => !two.Resume.IsVisible && block.State.Text == "Публикация включена" && window.SaidWords.Text == "Публикация продолжается в @invented_two");
        Assert.AreEqual((null, null), (bench.Look(d => PublishSettings.Read(d.Connection, "a4")).Stopped, bench.Look(d => PublishCommon.Read(d.Connection)).Stopped));

        // The names are asked once for the session.
        var calls = service.Calls.Count;
        window.Sections.SelectedIndex = 0;
        window.Sections.SelectedIndex = 3;
        block = ((App.Screens.SettingsScreen)window.Place.Content).Publish;
        await Until(() => block.Cards.Children.Count == 2);
        Assert.HasCount(calls, service.Calls);
        Assert.IsEmpty(service.Posts);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>UI-7, UI-8: while a text field has the focus the window reads and does not show; the block must not then draw what was before.</summary>
    [TestMethod]
    public void Set8_NothingOldIsDrawnWhileAFieldHasTheFocus() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        AddStreamers(bench);
        using var service = new FakeZernio();
        TaskCompletionSource? gate = null;
        await using var session = OpenForPublishing(bench, service, () => gate?.Task ?? Task.CompletedTask);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        await session.Publishing.LookAsync();
        var window = OfSettings(session, []);
        var block = await OpenPublishingAsync(window);
        await Until(() => block.Cards.Children.Count == 1);
        var card = CardOf(block, "a1");
        PublishSettings Saved() => bench.Look(d => PublishSettings.Read(d.Connection, "a1"));

        // Turned on, and a field takes the focus before the save ends.
        Toggle(card.Consent);
        Toggle(card.Switch);
        card.Before.Input.Focus();
        await Until(() => window.SaidWords.Text == "Публикация в @invented включена");
        Assert.AreEqual((true, true, true), (Saved().On, card.Switch.IsChecked == true, card.Before.Input.IsFocused));
        Assert.StartsWith("Публикация включена", block.State.Text);

        // A number is saved, the focus is in the next field, and only then the names come.
        gate = new();
        Click(block.Again);
        card.PerDay.Input.Text = "6";
        Leave(card.PerDay.Input, card.Gap.Input);
        card.Gap.Input.Focus();
        await Until(() => Saved().PerDay == 6 && !card.PerDay.Input.IsReadOnly);
        gate.SetResult();
        await Until(() => (string)block.Again.Content == "Обновить список");
        Assert.AreEqual(("6", 6, true), (card.PerDay.Input.Text, Saved().PerDay, card.Gap.Input.IsFocused));
        window.MayClose = true;
        window.Close();
    });

    /// <summary>The deletion of the key is the emergency stop: no answer that is waited for holds it, and a key on its way does not come after it.</summary>
    [TestMethod]
    public void Set8_TheKeyGoesWhileZernioIsSilent() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        AddStreamers(bench);
        using var service = new FakeZernio();
        TaskCompletionSource? gate = null;
        await using var session = OpenForPublishing(bench, service, () => gate?.Task ?? Task.CompletedTask);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        await session.Publishing.LookAsync();
        using (var database = bench.Folder.Open())
        {
            PublishSettings.Change(database, "a1", s => s with { On = true });
            PublishSettings.Stop(database.Connection, "a1", "Причина");
        }

        List<string> opened = [];
        var window = OfSettings(session, opened);
        var block = await OpenPublishingAsync(window);
        await Until(() => block.Cards.Children.Count == 1 && CardOf(block, "a1").Resume.IsEnabled);
        gate = new();
        Click(block.Connect);
        block.Key.Password = FakeZernio.Key;
        Click(block.SaveKey);
        Assert.AreEqual(("Открываем…", "Проверяем…"), (block.Connect.Content, block.SaveKey.Content));

        // «Продолжить» looks at the name first, and says so.
        Click(CardOf(block, "a1").Resume);
        Assert.AreEqual("Продолжаем…", CardOf(block, "a1").Resume.Content);

        Click(block.DeleteKey);
        Click(block.DropKey);
        await Until(() => window.SaidWords.Text == "Ключ удалён, публикация выключена");
        Assert.AreEqual((false, false), (session.Publisher.HasKey, bench.Look(d => PublishSettings.Read(d.Connection, "a1")).On));
        gate.SetResult();
        await Until(() => (string)block.Connect.Content == "Подключить TikTok" && (string)block.SaveKey.Content == "Сохранить ключ");
        await Task.Delay(200);
        Assert.AreEqual((false, 0, "Причина"), (session.Publisher.HasKey, opened.Count, bench.Look(d => PublishSettings.Read(d.Connection, "a1")).Stopped));
        window.MayClose = true;
        window.Close();
    });

    /// <summary>ACC-7: connected anew under another number, and another TikTok behind the former number.</summary>
    [TestMethod]
    public void Set8_ConnectedAnew() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        AddStreamers(bench);
        using var service = new FakeZernio();
        service.Instead["GET accounts"] = (200, TwoAccounts);
        await using var session = OpenForPublishing(bench, service);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        await session.Publishing.LookAsync();
        PublishSettings Saved(string account) => bench.Look(d => PublishSettings.Read(d.Connection, account));
        using (var database = bench.Folder.Open())
        {
            PublishSettings.Choose(database, Engine.Channels.WatchedChannel.Read(database.Connection)[0].Id, "a1");
            PublishSettings.Change(database, "a1", s => s with { On = true, PerDay = 2 });
            PublishSettings.Stop(database.Connection, "a1", "Причина");
        }

        var window = OfSettings(session, []);
        var block = await OpenPublishingAsync(window);
        await Until(() => block.Cards.Children.Count == 2 && CardOf(block, "a1").Resume.IsVisible);

        // The name that was read is not the one of now: nothing goes on until the user has seen it.
        service.Instead["GET accounts"] = (200, TwoAccounts.Replace("\"invented\"", "\"invented_other\""));
        Click(CardOf(block, "a1").Resume);
        await Until(() => window.SaidWords.Text == "Не продолжено: имя аккаунта изменилось, посмотрите ещё раз");
        Assert.AreEqual(("Причина", "Продолжить публикацию в @invented_other"), (Saved("a1").Stopped, NameOf(CardOf(block, "a1").Resume)));
        service.Instead["GET accounts"] = (0, "");
        Click(CardOf(block, "a1").Resume);
        await Until(() => window.SaidWords.Text == "Не продолжено: имя аккаунта проверить не получилось. Нет связи с Zernio.");
        Assert.AreEqual("Причина", Saved("a1").Stopped);
        service.Instead["GET accounts"] = (200, TwoAccounts.Replace("\"invented\"", "\"invented_other\""));
        Click(CardOf(block, "a1").Resume);
        await Until(() => Saved("a1").Stopped is null && window.SaidWords.Text == "Публикация продолжается в @invented_other");

        // Under another number it is a new account: off, with the first numbers, and chosen for the streamer by hand.
        service.Instead["GET accounts"] = (200, TwoAccounts.Replace("\"a1\"", "\"a9\""));
        Click(block.Again);
        await Until(() => block.Cards.Children.Count == 3 && block.State.Text == "Нужно подключить снова: аккаунт …a1");
        Assert.AreEqual(("аккаунт …a1, не подключён", false, 4), ($"{StreamersOf(block)[0].Choice.SelectedItem}", Saved("a9").On, Saved("a9").PerDay));
        Assert.StartsWith("Так показала последняя проверка. Подключите его снова", ((AccountCard)CardOf(block, "a1").DataContext).Below);
        Choose(StreamersOf(block)[0], "@invented");
        await Until(() => window.SaidWords.Text == "channel_one: выбран @invented. Публикация в него пока выключена");
        Toggle(CardOf(block, "a9").Switch);
        await Until(() => Saved("a9").On && block.State.Text == "Публикация включена"); // the former connection does not trouble any more
        Assert.AreEqual("Клипов для него нет, его можно выключить. Стример не выбран.", ((AccountCard)CardOf(block, "a1").DataContext).Below);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>ONCE-6, ACC-7: the name is compared with the answer, also when the user has left the settings meanwhile; a lost account is asked about anew at the next opening.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)] // a stop of an account that is off: it would be turned on by the former name
    public void Set8_LeavingDoesNotLetItGoOn(bool isOn) => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        AddStreamers(bench);
        using var service = new FakeZernio();
        TaskCompletionSource? gate = null;
        await using var session = OpenForPublishing(bench, service, () => gate?.Task ?? Task.CompletedTask);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        await session.Publishing.LookAsync();
        string? Stopped() => bench.Look(d => PublishSettings.Read(d.Connection, "a1")).Stopped;
        using (var database = bench.Folder.Open())
        {
            PublishSettings.Choose(database, Engine.Channels.WatchedChannel.Read(database.Connection)[0].Id, "a1");
            PublishSettings.Change(database, "a1", s => s with { On = isOn, PerDay = 2 });
            PublishSettings.Stop(database.Connection, "a1", "Причина");
        }

        var window = OfSettings(session, []);
        var block = await OpenPublishingAsync(window);
        await Until(() => block.Cards.Children.Count == 1 && CardOf(block, "a1").Resume.IsEnabled);
        service.Instead["GET accounts"] = (200, TwoAccounts.Replace("\"invented\"", "\"invented_other\""));
        gate = new();
        Click(CardOf(block, "a1").Resume);
        window.Sections.SelectedIndex = 0;
        await Until(() => window.Place.Content is App.Screens.OverviewScreen);
        gate.SetResult();
        await Until(() => window.SaidWords.Text == "Не продолжено: имя аккаунта изменилось, посмотрите ещё раз");
        Assert.AreEqual("Причина", Stopped());

        // The same name, and the user has left again: it goes on, and the words are about now.
        block = await OpenPublishingAsync(window);
        await Until(() => NameOf(CardOf(block, "a1").Resume) == "Продолжить публикацию в @invented_other");
        gate = new();
        Click(CardOf(block, "a1").Resume);
        window.Sections.SelectedIndex = 0;
        gate.SetResult();
        await Until(() => window.SaidWords.Text == (isOn ? "Публикация продолжается в @invented_other" : "Остановка снята. Публикация выключена"));
        Assert.IsNull(Stopped());

        // Lost at the last question and connected again under the same number: known without the button.
        service.Instead["GET accounts"] = (200, """{"data": []}""");
        await session.Publishing.LookAsync();
        service.Instead["GET accounts"] = (200, TwoAccounts);
        block = await OpenPublishingAsync(window);
        await Until(() => ((AccountCard)CardOf(block, "a1").DataContext).To == "@invented");
        window.MayClose = true;
        window.Close();
    });

    /// <summary>The base could not be read just after «Продолжить»: the answer is said all the same, and the program goes on.</summary>
    [TestMethod]
    public void Set8_GoingOnWhenTheBaseIsNotRead() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using var service = new FakeZernio();
        await using var session = OpenForPublishing(bench, service);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        using (var database = bench.Folder.Open())
        {
            PublishSettings.Change(database, "a1", s => s with { On = true });
            PublishSettings.Stop(database.Connection, "a1", "Причина");
        }

        var isBroken = false;
        var window = OfSettings(session, [], () => isBroken ? session.Read() with { Publish = null, Broken = true } : session.Read());
        var block = await OpenPublishingAsync(window);
        await Until(() => block.Cards.Children.Count == 1 && CardOf(block, "a1").Resume.IsEnabled);
        isBroken = true;
        service.Instead["GET accounts"] = (200, TwoAccounts.Replace("\"invented\"", "\"invented_other\""));
        Click(CardOf(block, "a1").Resume);
        await Until(() => window.SaidWords.Text == "Не продолжено: имя аккаунта изменилось, посмотрите ещё раз");
        window.MayClose = true;
        window.Close();
    });

    /// <summary>docs/PUBLISH_SPEC.md: both halves in one window: turned on in the settings, the name is on the screen of clips, accepted, and it goes to that account.</summary>
    [TestMethod]
    public void Pub_FromTheSettingsToAnAcceptedClip() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        var clip = FillClips(bench.Folder)[0];
        using var service = new FakeZernio();
        await using var session = OpenForPublishing(bench, service);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        service.Instead["GET accounts"] = (200, TwoAccounts);
        var (clock, player) = (new ManualTime(), new DrawnPlayer());
        var window = OfSettings(session, [], clock: clock, player: player);
        window.Show();
        window.OpenClips(ClipList.Waiting, clip);
        var screen = (App.Screens.ClipsScreen)window.Place.Content;
        await Until(() => screen.Foot.YesWords.Text == "Принять"); // it goes nowhere yet

        var block = await OpenPublishingAsync(window);
        await Until(() => block.Cards.Children.Count == 2 && StreamersOf(block)[0].Choice.IsEnabled);
        Choose(StreamersOf(block)[0], "@invented_two");
        await Until(() => ((AccountCard)CardOf(block, "a4").DataContext).Below.StartsWith("Стример ", StringComparison.Ordinal));
        var card = CardOf(block, "a4");
        card.Fold.IsExpanded = true;
        window.UpdateLayout();
        Toggle(card.Consent);
        Toggle(card.Switch);
        await Until(() => window.SaidWords.Text == "Публикация в @invented_two включена");

        window.OpenClips(ClipList.Waiting, clip);
        screen = (App.Screens.ClipsScreen)window.Place.Content;
        await Until(() => screen.Foot.YesWords.Text == "Принять и опубликовать в @invented_two" && player.File is not null);
        Assert.AreEqual("@invented_two", ((ClipPublication)screen.Publication.DataContext).Account);
        player.Now = 1;
        await Task.Delay(100);
        clock.Add(ClipsPage.Hold);
        await Task.Delay(100);
        Click(screen.Foot.Yes);
        await Until(() => bench.Look(d => Releases.Of(d.Connection, clip)) is { State: ReleaseState.Queued, Account: "a4" });
        window.OpenClips(ClipList.Accepted, clip);
        screen = (App.Screens.ClipsScreen)window.Place.Content;
        await Until(() => screen.Publication.DataContext is ClipPublication { Account: "@invented_two", CanWithdraw: true });
        Assert.IsEmpty(service.Posts);
        window.MayClose = true;
        window.Close();
    });

    /// <summary>KEY-2: only the sites that are known are opened, and the address comes whole: commas and "&amp;" too.</summary>
    [TestMethod]
    public void Set8_WhatIsOpenedInTheBrowser() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        using var service = new FakeZernio();
        await using var session = OpenForPublishing(bench, service);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        List<string> opened = [];
        var window = OfSettings(session, opened);
        var block = await OpenPublishingAsync(window);
        await Until(() => block.Connect.IsEnabled);
        foreach (var bad in new[] { "http://tiktok.com.invented.example/login", "http://invented.example/?to=www.tiktok.com", "http://www.tiktok.com@invented.example/", "http://login.tiktok.com/" })
        {
            service.Instead["GET connect/tiktok"] = (200, $$"""{"authUrl": "{{bad}}"}""");
            Click(block.Connect);
            await Until(() => (string)block.Connect.Content == "Подключить TikTok");
            Assert.AreEqual($"Zernio прислал ссылку на незнакомый сайт: {new Uri(bad).Host}. Программа её не открыла.", block.ConnectError.Text);
        }

        Assert.IsEmpty(opened);
        const string Page = "http://www.tiktok.com/v2/auth/authorize/?client_key=invented&scope=user.info.basic,video.publish,video.upload&redirect_uri=http%3A%2F%2Finvented.example%2Fback&state=a%2Cb";
        service.Instead["GET connect/tiktok"] = (200, $$"""{"authUrl": "{{Page}}"}""");
        Click(block.Connect);
        await Until(() => opened.Count == 1);
        var start = MainWindow.PageOf(opened[0]);
        Assert.AreEqual((Page, "", true, ""), (start.FileName, start.Arguments, start.UseShellExecute, block.ConnectError.Text)); // nothing divides it: it is no argument
        Assert.AreEqual(("zernio.com", "api.zernio.com"), (ZernioAddress.Real.Old.Host, ZernioAddress.Real.Api.Host));
        window.MayClose = true;
        window.Close();
    });

    /// <summary>A list that is closed does not change by a key or by the wheel; what is chosen in an open one is saved once.</summary>
    [TestMethod]
    public void Set8_TheListOfAccounts() => OnWindowThread(async () =>
    {
        using var bench = new Bench();
        AddStreamers(bench);
        using var service = new FakeZernio();
        service.Instead["GET accounts"] = (200, TwoAccounts);
        await using var session = OpenForPublishing(bench, service);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        await session.Publishing.LookAsync();
        var window = OfSettings(session, []);
        var block = await OpenPublishingAsync(window);
        await Until(() => StreamersOf(block) is [{ Choice.IsEnabled: true }, _]);
        var choice = StreamersOf(block)[0].Choice;
        foreach (var key in new[] { Key.Down, Key.Up, Key.Right, Key.End })
        {
            choice.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, key) { RoutedEvent = UIElement.PreviewKeyDownEvent });
            Assert.AreEqual((true, 0), (choice.IsDropDownOpen, choice.SelectedIndex));
            choice.IsDropDownOpen = false;
        }

        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
        choice.RaiseEvent(wheel);
        Assert.AreEqual((true, 0), (wheel.Handled, choice.SelectedIndex));
        Assert.IsNull(bench.Look(d => PublishSettings.AccountOf(d.Connection, (string)StreamersOf(block)[0].Tag)));

        // UI-7: the control stays in its place, and the focus with it.
        choice.Focus();
        choice.IsDropDownOpen = true;
        await Until(() => FocusManager.GetFocusedElement(window) is ComboBoxItem);
        Choose(StreamersOf(block)[0], "@invented_two");
        await Until(() => bench.Look(d => PublishSettings.AccountOf(d.Connection, (string)StreamersOf(block)[0].Tag)) == "a4" && window.SaidWords.Text?.StartsWith("channel_one: ") == true);
        Assert.AreEqual((false, choice), (choice.IsDropDownOpen, FocusManager.GetFocusedElement(window)));

        // The cards: a screen reader opens them, and Tab goes through the folded ones without what is inside.
        var cards = block.Cards.Children.OfType<App.Screens.Settings.PublishCard>().ToList();
        var fold = (System.Windows.Automation.Provider.IExpandCollapseProvider)System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(cards[1].Fold).GetPattern(System.Windows.Automation.Peers.PatternInterface.ExpandCollapse);
        Assert.AreEqual(System.Windows.Automation.ExpandCollapseState.Collapsed, fold.ExpandCollapseState);
        List<string> Stops()
        {
            List<string> stops = [];
            window.UpdateLayout();
            block.Shelf.Input.Focus();
            for (var i = 0; i < 20 && FocusManager.GetFocusedElement(window) is FrameworkElement at && at.IsDescendantOf(block); i++)
            {
                stops.Add(at.Name);
                at.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }

            return stops;
        }

        Assert.AreEqual("Input Choice Choice HeaderSite HeaderSite", string.Join(' ', Stops()));
        fold.Expand();
        Assert.AreEqual("Input Choice Choice HeaderSite HeaderSite Input Input Input Input Input Input Consent", string.Join(' ', Stops())); // the switch waits for the consent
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
        service.Instead["GET accounts"] = (200, """
            {"data": [{"id": "acc_0001", "platform": "tiktok", "status": "connected", "username": "primer_clips"}, {"id": "acc_0002", "platform": "tiktok", "status": "connected", "username": "a_very_long_name_of_24ch"},
            {"id": "acc_0003", "platform": "tiktok", "status": "connected", "username": "severny_veter"}]}
            """);
        await using var session = OpenForPublishing(bench, service);
        await session.Publisher.SaveKeyAsync(FakeZernio.Key);
        await session.Publishing.LookAsync();
        var (ready, now) = (PublishBlockTests.Ready, PublishBlockTests.Now);
        var on = PublishBlockTests.On with { Before = "Смотри стримы каждый вечер", After = "#пример #клипы\n@primer_studio" };
        StreamerState[] streamers = [new("c1", "primer_studio", "acc_0001", 3), new("c2", "severny_veter_i_ochen_dlinnoe", "acc_0002", 0), new("c3", "gorod_igr", "acc_0001", 0), new("c4", "tihy_bereg", null, 0)];
        var three = ready with
        {
            Streamers = streamers,
            Accounts = [new(on, null, 3, now.AddHours(2)), new(PublishBlockTests.On with { Account = "acc_0002", PerDay = 2 }), new(PublishBlockTests.Off with { Account = "acc_0003" })],
        };
        PublishState One(AccountState account) => ready with { Accounts = [account] };
        foreach (var palette in new[] { Palette.Light, Palette.Dark, Palette.Contrast })
            foreach (var textScale in new[] { 1, 1.5 })
                foreach (var (name, state) in new (string, PublishState)[]
                {
                    ("0-no-key", ready with { HasKey = false, Streamers = [new("c1", "primer_studio", null, 0)], Accounts = [] }),
                    ("1-first", One(new(PublishBlockTests.Off)) with { Common = PublishBlockTests.Agreed with { AgreedAt = null } }),
                    ("1-on", One(new(on, null, 3, now.AddHours(2)))),
                    ("1-long", One(new(on with { After = string.Join(' ', Enumerable.Repeat("#пример", 260)) }))),
                    ("1-lost", One(new(on with { Account = "acc_0009" })) with { Streamers = [new("c1", "primer_studio", "acc_0009", 0)] }),
                    ("3-folded", three),
                    ("3-stopped", three with { Accounts = [three.Accounts[0], new(three.Accounts[1].Settings with { Stopped = "Zernio не даёт отправить клип. Сервис не принял клип (402 limit)" }, null, 1), three.Accounts[2]] }),
                    ("3-all-stopped", three with { Common = three.Common with { Stopped = "База вернулась к копии. Проверьте настройки публикации" } }),
                    ("3-question", three),
                })
                {
                    var window = OfSettings(session, [], () => State() with { Publish = state }, palette, textScale);
                    (window.Width, window.Height) = (width, height);
                    var block = await OpenPublishingAsync(window);
                    Assert.AreSame(window.FindResource("Surface"), StreamersOf(block)[0].Choice.Background); // not the one of Windows
                    if (name == "3-question")
                        Choose(StreamersOf(block)[0], "@severny_veter");
                    window.UpdateLayout();
                    Assert.AreEqual((state.Streamers.Count, state.Accounts.Count), (block.Streamers.Children.Count, block.Cards.Children.Count));
                    if (Environment.GetEnvironmentVariable("CLIPFORGE_SHOTS") is { Length: > 0 } shots && palette != Palette.Contrast)
                        ShootWhole(window, block, Path.Combine(shots, $"publish-{name}-{width}-{textScale * 100:0}-{palette}.png"));
                    NothingIsCut(window);
                    if (palette == Palette.Light && textScale == 1)
                        EverythingHasAName(window, name);
                    foreach (var control in Buttons(window).Cast<FrameworkElement>().Concat(StreamersOf(block).Select(s => s.Choice)))
                        Assert.IsLessThanOrEqualTo(window.Shell.ActualWidth, control.TransformToAncestor(window.Shell).TransformBounds(new Rect(control.RenderSize)).Right, $"{name}: {control.Name}");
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
