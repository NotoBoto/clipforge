using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Pipeline;
using static ClipForge.Engine.Tests.Screens.RecordingPageTests;

namespace ClipForge.Engine.Tests.Screens;

[TestClass]
public class OverviewTests
{
    internal static readonly KeyState Works = new(KeyFile.None, KeyCopy.Works, SecretsFolder.There, @"D:\Primer\secrets"), NoKey = Works with { Copy = KeyCopy.None };
    private static readonly DiskState Room = new(212L << 30, 931L << 30, 60L << 30, 200L << 30), Full = Room with { Recordings = 200L << 30 };
    private const string Error = "программа закончилась с кодом 1", Gone = "Twitch не отдал запись: удалена, закрыта или сбой; можно повторить";

    /// <summary>A recording with a number and a channel of its own; the later the number, the newer.</summary>
    internal static RecordingItem Numbered(int n, RecordingItem item, string channel = "primer_studio") =>
        With(item, r => r with { Id = $"{1000000000 + n}" }) with { ChannelId = channel, Channel = channel, StartedAt = item.StartedAt!.Value.AddHours(n - 20), AddedAt = item.AddedAt.AddMinutes(n - 100) };

    internal static ScreenState State(params RecordingItem[] items) =>
        new(new(items) { At = RecordingPageTests.Now, Going = new(3, new(9000, 15120)) }, Works, new([new("primer_studio", true, false, false)]), Room);

    private static ScreenState Streams(params WatchedStream[] streams) => State() with { Recordings = RecordingPageTests.State(null, streams) };

    /// <summary>OVR-1: everything is true at once; what is said goes away, and the next row is said.</summary>
    [TestMethod]
    public void Ovr1_EveryHeadingInItsOrder()
    {
        var card = Item(StepName.Selection, StepState.WaitsForGpu, Card.Replace("81", "60"));
        List<RecordingItem> items =
        [
            Item(StepName.Speech, StepState.Running), card, Item(StepName.Selection, StepState.WaitsForGpu, Card.Replace("6246", "900")),
            Item(StepName.Selection, StepState.WaitsForGpu, "видеокарта не отвечает"), Item(StepName.Video, StepState.Queued, "нет сети", 2, 1), Item(StepName.Chat, StepState.Queued, "нет сети", 1, 0.5),
            Item(StepName.Speech, StepState.WaitsForSpace, "свободно 3 ГиБ, нужно 5 ГиБ"), Item(StepName.Speech, StepState.Failed, Error, 3),
        ];
        items = [.. items.Select((item, n) => Numbered(n + 1, item))];
        var state = State() with { Paused = true, Key = NoKey, Disk = Full, Channels = new([new("primer_studio", false, false, false)], CheckResult.NoConnection) };
        void Says(string heading, string below) => Assert.AreEqual((heading, below), Overview.From(state with { Recordings = state.Recordings with { Items = items } }) is var now ? (now.Heading, now.Below) : default);

        var watched = state with { Channels = new([new("primer_studio", true, false, false)]) };
        Says("Останавливаем: идущий шаг ещё не закрылся", "Пока включена пауза, новые шаги не начнутся.");
        var running = items[0];
        items.RemoveAt(0);
        Says("Пауза: записи не обрабатываются", ""); // no connection, nobody is watched
        (var bare, state) = (state, watched);
        Says("Пауза: записи не обрабатываются", "Новые стримы программа замечает и ставит в очередь.");
        state = watched with { Channels = watched.Channels! with { Check = CheckResult.NoConnection } };
        Says("Пауза: записи не обрабатываются", "");
        state = bare;
        items.Insert(0, running);
        state = state with { Paused = false };
        foreach (var (heading, day) in new[]
        {
            ("Обрабатывается стрим primer_studio", "25 декабря, 0:05"), ("Ждём свободную видеокарту", "25 декабря, 1:05"), ("Ждём, пока остынет видеокарта", "25 декабря, 2:05"),
            ("Ждём ответа видеокарты", "25 декабря, 3:05"), ("Скачивание скоро повторится", "25 декабря, 4:05"), ("Скачивание скоро повторится", "25 декабря, 5:05"),
        })
        {
            Says(heading, $"Вечер разговоров и шахмат · {day}");
            items.RemoveAt(0);
        }

        Says("Новые стримы не видны: нет ключа Twitch", "Что делать — ниже.");
        state = state with { Key = NoKey with { File = KeyFile.Rejected } };
        Says("Новые стримы не видны: Twitch не принял ключ", "Что делать — ниже.");
        state = state with { Key = Works };
        Says("Новые записи не скачиваются: достигнут предел", "Записям разрешено занимать не больше 200 ГБ.");
        state = state with { Disk = Room };
        Says("Записи ждут места на диске", "Программа продолжит, когда места хватит.");
        items.RemoveAt(0);
        Says("Работа ждёт вас", "1 запись стоит, пока вы не решите, что с ней делать.");
        (var before, state) = (state, state with { Channels = watched.Channels });
        Says("Работа ждёт вас", "1 запись стоит, пока вы не решите, что с ней делать. Новые стримы программа продолжает замечать.");
        state = before;
        items.Clear();
        Says("Нет связи с Twitch", "Новые стримы сейчас не видны. Проверим снова через минуту.");
        state = state with { Channels = state.Channels! with { Check = CheckResult.Failed } };
        Says("Проверить каналы не получилось", "Новые стримы сейчас не видны. Проверим снова через минуту.");
        state = state with { Channels = state.Channels! with { Check = CheckResult.Good } };
        Says("Новые стримы не видны: ни за одним каналом не следим", "");
        state = state with { Channels = new([new("primer_studio", true, false, false)]) };
        Says("Ждём новых стримов", "Каналы проверяются раз в минуту.");

        // Besides the table: the first check has not ended, no channels, between two steps, an error of the program.
        state = state with { Channels = null };
        Says("Проверяем связь с Twitch…", "");
        state = state with { Channels = new([]) };
        var empty = Overview.From(state with { Paused = true, Broken = true, Key = NoKey }); // OVR-2: whatever else is true
        Assert.AreEqual(("Добавьте первый канал", "Когда стрим на нём закончится, программа скачает запись и сделает из неё вертикальные клипы.", true, "Не найден ключ Twitch"),
            (empty.Heading, empty.Below, empty.NoChannels, empty.Affairs.Single().Title));
        state = state with { Channels = new([new("primer_studio", true, false, false)]) };
        Assert.IsFalse(Overview.From(state).NoChannels);
        items.Add(Item(StepName.Speech, StepState.Queued));
        Says("Обработка скоро продолжится", "");
        state = state with { Broken = true, Paused = true };
        Says("Обработка остановилась: ошибка программы", "Программа попробует снова через минуту. Подробности — в техническом журнале, папка logs.");
    }

    [TestMethod]
    [DataRow(2, "2 записи стоят, пока вы не решите, что с ними делать.")]
    [DataRow(5, "5 записей стоят, пока вы не решите, что с ними делать.")]
    [DataRow(21, "21 запись стоит, пока вы не решите, что с ними делать.")]
    public void Ovr1_HowManyWaitForTheUser(int count, string words) =>
        Assert.StartsWith(words, Overview.From(State([.. Enumerable.Range(1, count).Select(n => Numbered(n, Item(StepName.Speech, StepState.Failed, Error, 3)))])).Below);

    /// <summary>OVR-4: every row of the table; the last word is the state in which the affair is gone.</summary>
    internal static IEnumerable<(string Title, string Text, Mark Mark, bool Stops, ScreenAction Can, AffairButton Button, string More, ScreenState State, ScreenState Without)> Cases()
    {
        const ScreenAction none = ScreenAction.None;
        const string blind = "Программа не видит, когда заканчиваются стримы.", day = "primer_studio, 25 декабря, 19:05. ";
        var (fine, queued) = (State(), State(Item(StepName.Speech, StepState.Queued)));
        ScreenState Key(KeyState key) => fine with { Key = key };
        ScreenState One(StepName step, StepState state, string? reason = null) => State(Item(step, state, reason, 3));
        yield return ("Не найден ключ Twitch", blind, Mark.Error, true, none, AffairButton.Settings, "", Key(NoKey), fine);
        yield return ("Twitch не принял ключ", blind, Mark.Error, true, none, AffairButton.Settings, "", Key(NoKey with { File = KeyFile.Rejected }), fine);
        yield return ("Речь не распозналась", day + "Программа распознавания завершалась с ошибкой или переставала отвечать. Попыток было 3.", Mark.Error, true, ScreenAction.Retry, AffairButton.None, "Подробнее",
            One(StepName.Speech, StepState.Failed, Error), queued);
        yield return ("Клип 4 не собрался, остальные готовы", day + "Попыток было 3.", Mark.Error, true, ScreenAction.Retry, AffairButton.None, "Подробнее",
            One(StepName.Render, StepState.Failed, Error), One(StepName.Render, StepState.Done));
        yield return ("Ждёт вас после возврата к копии", day + "Копия не помнит, что было потом, поэтому сама программа не продолжает. Видео на месте. Если вы потом удалили видео или отменили запись, она всё равно вернётся в работу.", Mark.NeedsYou, true, ScreenAction.Continue, AffairButton.None, "Подробнее",
            One(StepName.Speech, StepState.WaitsAfterRestore), queued);
        yield return ("Нет словаря брани", day + "Файл words.tsv не найден, пуст или неполон. Без него подписи к клипам не проверить, поэтому моменты не выбираются. Верните файл в папку данных и нажмите «Проверить ещё раз».", Mark.NeedsYou, true,
            ScreenAction.CheckAgain | ScreenAction.OpenData, AffairButton.Folder, "Подробнее", One(StepName.Selection, StepState.WaitsForSwearWords), One(StepName.Render, StepState.Done));
        yield return ("Отметьте камеру: primer_studio", "Запись разобрана и ждёт только этого. Без отметки клипы не делаются.", Mark.NeedsYou, true, ScreenAction.MarkCamera, AffairButton.None, "Подробнее",
            One(StepName.Selection, StepState.WaitsForCamera), queued);
        yield return ("Отметьте камеру: primer_studio", "Видео уже скачано. Без отметки обработка остановится перед выбором моментов.", Mark.NeedsYou, true, ScreenAction.MarkCamera, AffairButton.None, "Подробнее",
            State(Item(StepName.Speech, StepState.Running) with { NoCamera = true }), State(Item(StepName.Video, StepState.Running) with { NoCamera = true }));
        yield return ("Запись не скачана: стрим ещё идёт", day + "Сама программа к ней не вернётся.", Mark.NeedsYou, true, ScreenAction.CheckAgain, AffairButton.None, "Подробнее",
            One(StepName.Video, StepState.Unavailable, "стрим ещё идёт, или запись не готова"), One(StepName.Video, StepState.Unavailable, "запись только для подписчиков"));
        yield return ("Twitch не отдал запись: primer_studio", day + "Она удалена, закрыта или у Twitch сбой. Сама программа не повторяет.", Mark.NeedsYou, true, ScreenAction.Retry, AffairButton.None, "Подробнее",
            One(StepName.Video, StepState.Unavailable, Gone), One(StepName.Video, StepState.Unavailable, "запись удалена"));
        yield return ("Запись так и не готова: primer_studio", "primer_studio, 26 декабря, 7:00. Twitch не закончил её за сутки. Сама программа больше не проверяет.", Mark.NeedsYou, true,
            ScreenAction.CheckAgain | ScreenAction.DoNotProcess, AffairButton.None, "Подробнее", Streams(Stream(StreamState.NotReady)), Streams(Stream(StreamState.NotReady, cancelled: true)));
        yield return ("Запись так и не готова: primer_studio", day + "Скачали дважды, оба раза она ещё менялась. Сама программа больше не проверяет.", Mark.NeedsYou, true,
            ScreenAction.CheckAgain | ScreenAction.DoNotProcess, AffairButton.None, "Подробнее", State(Item(StepName.Video, StepState.Queued) with { Stream = Stream(StreamState.NotReady, recording: Id, rejected: 2) }), queued);
        yield return ("Twitch не находит канал severny_veter", "Его могли переименовать или удалить. Новых стримов с него программа не увидит.", Mark.Error, true, none, AffairButton.Channel, "",
            fine with { Channels = new([new("severny_veter", true, false, true)]) }, fine with { Channels = new([new("severny_veter", false, false, true)]) });
        yield return ("Мало места: 1 запись ждёт", "Нужно 5 ГБ, свободно 3. Программа проверяет место сама и продолжит, как только его хватит.", Mark.NeedsYou, true, ScreenAction.FreeSpace, AffairButton.None, "Подробнее",
            One(StepName.Speech, StepState.WaitsForSpace, "свободно 3 ГиБ, нужно 5 ГиБ"), One(StepName.Render, StepState.Done));
        yield return ("Записи дошли до предела", "Записям разрешено занимать не больше 200 ГБ. Новые ждут.", Mark.NeedsYou, true, ScreenAction.OpenDisk, AffairButton.None, "", fine with { Disk = Full }, fine);
        yield return ("Чат не скачался у трёх записей подряд", "Без чата программа хуже выбирает моменты. Клипы всё равно делаются. У следующих записей она снова попробует скачать чат.", Mark.NeedsYou, true, ScreenAction.Understood,
            AffairButton.None, "", Chats("none", "none", "none"), Chats("none", "none"));
        yield return ("Нет связи с Twitch", "Проверим снова через минуту. Скачанные записи обрабатываются дальше.", Mark.Error, false, none, AffairButton.None, "", Key(Works with { Check = CheckResult.NoConnection }), fine);
        yield return ("Проверить каналы не получилось", "Twitch ответил ошибкой или непонятно, либо это сбой самой программы. Проверим снова через минуту. Скачанные записи обрабатываются дальше.", Mark.Error, false, none,
            AffairButton.None, "", fine with { Channels = fine.Channels! with { Check = CheckResult.Failed } }, fine);
        yield return ("Удалите насовсем открытый файл с ключом Twitch", "Ключ Twitch зашифрован. Удалите открытый файл twitch.json насовсем (Shift+Delete): из корзины ключ можно достать.", Mark.NeedsYou, false,
            none, AffairButton.Folder, "", Key(Works with { File = KeyFile.Accepted }), fine);
        yield return ("Ключ Twitch лежит открытым", "Ключ не удалось зашифровать, он лежит открытым.", Mark.NeedsYou, false, none, AffairButton.Settings, "",
            Key(Works with { File = KeyFile.Accepted, Copy = KeyCopy.NotSaved }), fine);
        yield return ("Новый ключ Twitch не подошёл", "Twitch не принял новый ключ. Работает прежний.", Mark.NeedsYou, false, none, AffairButton.Settings, "", Key(Works with { File = KeyFile.Rejected }), fine);

        // NOTE-10. Where these words of the publisher come from: PublishAffairsTests.
        const string who = "@primer_clips, стример primer_studio. ", then = " Дальше программа продолжит сама.",
            maybeNew = " Подключится прежним — программа продолжит сама. Не помогло — в Zernio он теперь новый: выберите новый стримеру и включите. Клипы из очереди тогда останутся принятыми, отправить их можно у клипа: «Опубликовать».";
        ScreenState Publish(string? problem = null, int waiting = 2, string? stopped = null, string? all = null, bool hasKey = true, bool on = true) => fine with
        {
            Accounts = [new("acc_0001", "primer_clips")],
            Publish = PublishBlockTests.Ready with
            {
                HasKey = hasKey,
                Common = PublishBlockTests.Agreed with { Stopped = all },
                Accounts = [new((on ? PublishBlockTests.On : PublishBlockTests.Off) with { Stopped = stopped }, problem, waiting)],
            },
        };
        const string noKey = "Zernio не принял ключ. Вставьте новый ключ в настройках", refused = "Zernio не даёт отправить клип. Сервис не принял клип (403 forbidden)";
        yield return ("Публикация в TikTok остановлена и ждёт вас", "Файл отправок releases.jsonl пропал. Проверьте в настройках, куда идут клипы, и нажмите «Продолжить публикацию».", Mark.NeedsYou, true, none,
            AffairButton.Publishing, "", Publish(all: "Файл отправок releases.jsonl пропал", waiting: 0), Publish(all: "Файл отправок releases.jsonl пропал", on: false));
        yield return ("Публикация в аккаунт TikTok остановлена и ждёт вас", who + refused + ". Проверьте аккаунт в настройках и нажмите «Продолжить публикацию».", Mark.NeedsYou, true, none,
            AffairButton.Publishing, "", Publish(stopped: refused), Publish(stopped: refused, on: false));
        yield return ("Неясно, вышел ли клип в TikTok", who + "Посмотрите в TikTok, там ли он, и ответьте у клипа: «Вышел» или «Не вышел». Сама программа его больше не отправит.", Mark.NeedsYou, true, none,
            AffairButton.Clip, "", Released(ReleaseState.Unknown), Released(ReleaseState.Sent));
        yield return ("Неясно, вышли ли клипы в TikTok: 2 клипа", "Посмотрите в TikTok, там ли они, и ответьте у каждого клипа: «Вышел» или «Не вышел». Сама программа их больше не отправит.", Mark.NeedsYou, true, none,
            AffairButton.Clip, "", Released(ReleaseState.Unknown, ReleaseState.Unknown), Released(ReleaseState.Out, ReleaseState.NotOut));
        yield return ("Аккаунт TikTok не подключён", who + "В очереди 2 клипа. Подключите его снова в настройках и нажмите «Обновить список»." + maybeNew, Mark.Error, true, none,
            AffairButton.Publishing, "", Publish("Zernio не показывает этот аккаунт TikTok: он отключён"), Publish("Zernio не показывает этот аккаунт TikTok: он отключён", waiting: 0));
        yield return ("Доступ к аккаунту TikTok истёк", who + "В очереди 2 клипа. В настройках нажмите «Подключить TikTok», войдите в этот же аккаунт и нажмите «Обновить список»." + maybeNew, Mark.Error, true, none,
            AffairButton.Publishing, "", Publish("Доступ Zernio к этому аккаунту TikTok истёк. Подключите его снова"), Publish(on: false));
        yield return ("Клипы не уходят в аккаунт TikTok: Zernio отказывает", who + "В очереди 2 клипа. Проверьте в кабинете Zernio этот аккаунт и права ключа." + then, Mark.Error, true, none,
            AffairButton.Publishing, "", Publish("Zernio ответил ошибкой (403 forbidden)"), Publish("TikTok сейчас не принимает клипы"));
        yield return ("Клипы больше суток не уходят в TikTok", "Первая неудача — 4 января в 9:03. Нет связи с Zernio. Проверьте интернет. Если он работает, остаётся ждать: программа пробует снова сама.", Mark.Error, true, none,
            AffairButton.Publishing, "", Standing("Нет связи с Zernio", 1440), Publish(waiting: 0));
        yield return ("Клипы больше суток не уходят в аккаунт TikTok", who + "Первая неудача — 4 января в 9:03. TikTok сейчас не принимает клипы. Делать ничего не нужно, остаётся ждать: программа пробует снова сама. Можно посмотреть, нет ли предупреждений в самом TikTok.", Mark.Error, true, none,
            AffairButton.Publishing, "", Standing("TikTok сейчас не принимает клипы", 1440), Standing("TikTok сейчас не принимает клипы", 1439));
        yield return ("Zernio отказывает в доступе к аккаунту TikTok", who + "В очереди 2 клипа. Программа не может узнать, вышел ли отправленный клип; новые тоже могут не уйти. Проверьте в кабинете Zernio этот аккаунт, тариф и права ключа.", Mark.Error, true, none,
            AffairButton.Publishing, "", Asked(hours: 1), Asked(hours: 0));
        yield return ("Клипы не уходят в TikTok: Zernio не принял ключ", "Вставьте новый ключ в настройках." + then, Mark.Error, true, none, AffairButton.Publishing, "", Publish(noKey), Publish(waiting: 0));
        yield return ("Клипы не уходят в TikTok: нет ключа Zernio", "Клипы ждут в очереди. Вставьте ключ в настройках.", Mark.Error, true, none, AffairButton.Publishing, "", Publish(hasKey: false), Publish(hasKey: false, waiting: 0));
        yield return ("Клипы не уходят в TikTok: не найдена папка ключей", "Клипы ждут в очереди. Сам ключ программа не трогала. Проверьте переменную Windows CLIPFORGE_SECRETS и папку, которую она называет, и запустите ClipForge заново.", Mark.Error, true, none,
            AffairButton.Publishing, "", NoFolder(2), NoFolder(0));
        yield return ("Клипы не уходят в TikTok: не хватает тарифа Zernio", "На бесплатном — до двух аккаунтов TikTok. Уберите лишний или оплатите тариф в кабинете Zernio: программа сама ничего не оплачивает." + then, Mark.Error, true, none,
            AffairButton.Publishing, "", Publish($"{Zernio.Plan} (402 payment_required)"), Publish(waiting: 0));
        yield return ("Клипы не уходят в TikTok: в Zernio слишком много аккаунтов", "Профилей или аккаунтов там больше, чем программа умеет показать. Уберите лишние в кабинете Zernio." + then, Mark.Error, true, none,
            AffairButton.Publishing, "", Publish("В Zernio профилей или аккаунтов больше, чем программа умеет показать. Уберите лишние"), Publish(waiting: 0));

        ScreenState Standing(string reason, int minutes) => Publish(reason) is var state && new DateTimeOffset(2027, 1, 4, 9, 3, 0, state.Publish!.Now.Offset) is var since ? state with
        {
            Publish = state.Publish with
            {
                Accounts = [state.Publish.Accounts[0] with { IsDue = true, OldestAskedAt = since }],
                Told = new HashSet<string> { $"publish failing acc_0001  {Database.Stamp(since)} {minutes} {Database.Stamp(state.Publish.Now)} {reason}" },
            },
        } : null!;

        ScreenState Asked(int hours) => Publish("Zernio ответил ошибкой (403 forbidden)").Publish is var asked
            ? fine with { Accounts = [new("acc_0001", "primer_clips")], Publish = asked! with { Accounts = [asked.Accounts[0] with { AskedSince = asked.Now.AddHours(-hours) }] } } : null!;

        ScreenState NoFolder(int waiting) => Publish(hasKey: false, waiting: waiting) is var state ? state with { Publish = state.Publish! with { HasKeyFolder = false } } : null!;

        ScreenState Released(params ReleaseState[] states) => Publish(waiting: 0) is var state && Item(StepName.Render, StepState.Done) is var item
            ? state with
            {
                Recordings = state.Recordings with
                {
                    Items = [item with
                    {
                        Clips = [.. states.Select((to, n) => ClipsPageTests.Clip(n + 1, ClipState.Accepted, 80, "Тайный текст", 30, 100 * n) with
                        {
                            Release = new(ClipsPageTests.Id(n + 1), ClipsPageTests.Id(n + 1), "", "", 0, 30, "acc_0001", to, 1, RecordingPageTests.Now, RecordingPageTests.Now, null),
                        })],
                    }],
                },
            } : null!;
    }

    [TestMethod]
    public void Ovr4_EveryAffairComesAndGoes()
    {
        foreach (var (title, text, mark, stops, can, button, more, state, without) in Cases())
        {
            var affair = Overview.From(state).Affairs.Single();
            Assert.AreEqual((title, text, mark, stops, can, button, more), (affair.Title, affair.Text, affair.Mark, affair.Stops, affair.Can, affair.Button, affair.More));
            Assert.AreEqual(can == ScreenAction.None && button == AffairButton.Folder ? @"D:\Primer\secrets" : null, affair.Folder);
            Assert.AreEqual(title.StartsWith("Запись так и не готова") ? "Не обрабатывать эту запись" : "", affair.CancelWords, title);
            Assert.AreEqual(can switch
            {
                ScreenAction.Retry => "Повторить",
                ScreenAction.MarkCamera => "Отметить камеру",
                ScreenAction.Continue => "Продолжить обработку",
                ScreenAction.CheckAgain or (ScreenAction.CheckAgain | ScreenAction.OpenData) or (ScreenAction.CheckAgain | ScreenAction.DoNotProcess) => "Проверить ещё раз",
                ScreenAction.FreeSpace => "Освободить место",
                ScreenAction.OpenDisk => "Открыть место на диске",
                ScreenAction.Understood => "Понятно",
                _ => "",
            }, affair.DoWords, title);
            Assert.IsEmpty(Overview.From(without).Affairs, title);
        }

        Assert.HasCount(1, Overview.From(State() with { Key = NoKey with { Check = CheckResult.NoConnection } }).Affairs, "without a key there is nothing to connect with");

        // REC-5: only the row of the list says it.
        var left = Overview.From(State(With(Item(StepName.Render, StepState.Done), r => r with { VideoDeleted = true })));
        Assert.IsEmpty(left.Affairs);
        Assert.AreEqual("Готово: 10 клипов. Видео удалено, но файл остался", left.Past.Single().State);
    }

    /// <summary>Done recordings, the oldest first; null: the chat is not decided yet.</summary>
    internal static ScreenState Chats(params string?[] chats) => State([.. chats.Select((chat, n) => Numbered(n + 1, With(Item(StepName.Render, StepState.Done), r => r with { Chat = chat })))]);

    /// <summary>NOTE-9: only a series that is not broken, and after "Понятно" only a new one.</summary>
    [TestMethod]
    [DataRow("none none yes none", null, false)]
    [DataRow("none none empty none", null, false)]
    [DataRow("yes none none none", null, true)]
    [DataRow("none none none ?", null, true)]
    [DataRow("none none ?", null, false)]
    [DataRow("none none none yes", null, false)]
    [DataRow("none none none none", 3, false)]
    [DataRow("none none none yes none none none", 3, true)]
    public void Note9_ThreeInARow(string chats, int? seen, bool isAffair)
    {
        var state = Chats([.. chats.Split(' ').Select(c => c == "?" ? null : c)]);
        state = state with { Recordings = state.Recordings with { SeenChat = seen is { } n ? $"{1000000000 + n}" : null } };
        Assert.AreEqual(isAffair, Overview.From(state).Affairs.Count == 1);
    }

    /// <summary>OVR-5: every row of its table; for the pictures too.</summary>
    internal static IEnumerable<(string Name, ScreenState State, string Says, string Needs)> LastOnes()
    {
        const string none = "От вас ничего не нужно", one = "«Повторить» соберёт только этот клип.", several = "«Повторить» соберёт только эти клипы.",
            camera = "Нажмите «Отметить камеру»: без отметки клипов не будет.";
        ScreenState One(StepName step, StepState state, string? reason = null, Func<RecordingRow, RecordingRow>? with = null) => State(With(Item(step, state, reason, 3), with ?? (r => r)));
        ScreenState Clips(int failed, int inWork = 0) => One(StepName.Render, StepState.Done, with: r => r with
        {
            Steps = [.. r.Steps.Select(s => s.Name != StepName.Render ? s : r.Steps.Count(o => o.Name == StepName.Render && o.Id <= s.Id) is var n && n <= failed ? s with { State = StepState.Failed, Reason = Error, Attempts = 3 }
                : n <= failed + inWork ? s with { State = StepState.Queued } : s)],
        });
        yield return ("done", Clips(0), "Готово: 10 клипов", none);
        yield return ("one-failed", Clips(1), "Готово: 9 клипов, 1 не получился", one);
        yield return ("two-failed", Clips(2), "Готово: 8 клипов, 2 не получились", several);
        yield return ("five-failed", Clips(5), "Готово: 5 клипов, 5 не получились", several);
        yield return ("nine-failed", Clips(9), "Готово: 1 клип, 9 не получились", several);
        yield return ("all-failed", Clips(10), "Ошибка: клипы 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 не собрались", several);
        yield return ("no-chat", One(StepName.Render, StepState.Done, with: r => r with { Chat = "none" }), "Готово: 10 клипов. Чат не скачался, клипы сделаны без него", none);
        yield return ("no-moments", One(StepName.Selection, StepState.Done, with: r => r with { NoClipsReason = "нет подходящих моментов" }), "Готово, подходящих моментов нет", none);
        yield return ("no-speech", One(StepName.Selection, StepState.Done, with: r => r with { NoClipsReason = "в записи нет речи" }), "Готово, речи в записи нет", none);
        yield return ("error", One(StepName.Video, StepState.Failed, "TwitchDownloader (info): нет сети"), "Ошибка: видео не скачалось", "Проверьте интернет и нажмите «Повторить».");
        yield return ("camera", One(StepName.Selection, StepState.WaitsForCamera), "Ждёт отметки камеры", camera);
        yield return ("swear-words", One(StepName.Selection, StepState.WaitsForSwearWords), "Ждёт словаря брани", "Верните файл в папку данных и нажмите «Проверить ещё раз».");
        yield return ("restored", One(StepName.Speech, StepState.WaitsAfterRestore), "Ждёт вас после возврата к копии",
            "Нажмите «Продолжить обработку». Не нужна — откройте запись и снимите её с обработки.");
        yield return ("cancelled", One(StepName.Speech, StepState.Cancelled, with: Cancel), "Вы отменили обработку", none);
        yield return ("cancelled-clips", One(StepName.Render, StepState.Cancelled, with: Cancel), "Вы отменили обработку, 9 клипов готовы", none);
        yield return ("cancelled-no-video", One(StepName.Speech, StepState.Cancelled, with: r => Cancel(r) with { VideoDeleted = true }) is var s
            ? s with { Recordings = s.Recordings with { Items = [s.Recordings.Items[0] with { VideoBytes = null }] } } : null!, "Отменено: видео удалено", none);
        yield return ("deleted", One(StepName.Video, StepState.Unavailable, "запись удалена"), "Недоступна: удалена на Twitch", none);
        yield return ("not-for-all", One(StepName.Video, StepState.Unavailable, "запись только для подписчиков"), "Недоступна: открыта не всем", none);
        yield return ("still-live", One(StepName.Video, StepState.Unavailable, "стрим ещё идёт, или запись не готова"), "Недоступна: стрим ещё идёт", "Когда стрим закончится, нажмите «Проверить ещё раз».");
        yield return ("not-given", One(StepName.Video, StepState.Unavailable, Gone), "Недоступна: Twitch не отдал запись. Она удалена, закрыта или у Twitch сбой; можно повторить", "Можно попробовать ещё раз: нажмите «Повторить».");
        yield return ("file-left", One(StepName.Render, StepState.Done, with: r => r with { VideoDeleted = true }), "Готово: 10 клипов. Видео удалено, но файл остался",
            "Откройте запись и нажмите «Удалить файл ещё раз».");
        yield return ("not-ready", Streams(Stream(StreamState.NotReady)), "Запись не готова: Twitch не закончил её за сутки", "Нажмите «Проверить ещё раз». Не нужна — нажмите «Не обрабатывать эту запись».");
        yield return ("live", Streams(Stream(StreamState.Live)), "Стрим идёт, запись появится после него", none);
        yield return ("waits", Streams(Stream(StreamState.WaitsForRecording)), "Стрим закончился, ждём запись", none);
        yield return ("back-to-waiting", State(Item(StepName.Video, StepState.Queued) with { Stream = Stream(StreamState.WaitsForRecording, recording: Id) }), "Стрим закончился, ждём запись", none);
        yield return ("skipped", Streams(Stream(StreamState.Skipped)), "Пропущена: короче 10 минут", none);
        yield return ("no-recording", Streams(Stream(StreamState.NoRecording)), "Записи нет: Twitch не выложил её за час", none);

        // The going one: the card, there is no button on it.
        yield return ("going", One(StepName.Speech, StepState.Running), "Распознаётся речь: 2 ч 30 мин из 4 ч 12 мин", none);
        yield return ("going-clips", State(Item(StepName.Render, StepState.Running, others: 3)), "Собираются клипы: 3 из 10", none);
        yield return ("going-camera", State(Item(StepName.Speech, StepState.Running) with { NoCamera = true }), "Распознаётся речь: 2 ч 30 мин из 4 ч 12 мин", camera);
        yield return ("going-paused", One(StepName.Speech, StepState.Queued) with { Paused = true }, "На паузе, шаг «Распознать речь»", "Обработка продолжится, когда вы снимете паузу.");

        static RecordingRow Cancel(RecordingRow row) => row with { Steps = [.. row.Steps.Select(s => s.State == StepState.Done ? s : s with { State = StepState.Cancelled })] };
    }

    [TestMethod]
    public void Ovr5_TheLastOneSaysWhetherAnythingIsNeeded()
    {
        foreach (var (name, state, says, needs) in LastOnes())
        {
            var now = Overview.From(state);
            var row = now.Now?.Row ?? now.Past[0];
            Assert.AreEqual((says, needs, name.StartsWith("going")), (row.State, row.Needs, now.Now is not null), name);
            Assert.EndsWith($". {says}. {needs}", row.Aloud);
            if (now.Affairs.Count > 0)
                Assert.AreNotEqual("От вас ничего не нужно", row.Needs, name);
            if (now.Now is null) // a pause promises nothing to what does not go on by itself
                Assert.AreEqual(needs, Overview.From(state with { Paused = true }).Past[0].Needs, name);
        }

        // The others are short, and so are those of an affair and of the queue.
        var several = Overview.From(State([.. Enumerable.Range(1, 3).Select(n => Numbered(n, Item(StepName.Render, StepState.Failed, Error, 3))), Numbered(4, Item(StepName.Video, StepState.Queued))]));
        Assert.AreEqual(("1000000003", "Готово: 9 клипов, 1 не получился"), (several.Past[0].Id, several.Past[0].State));
        foreach (var row in several.Past.Skip(1).Concat(several.Queue).Concat(several.Affairs[0].About))
            Assert.AreEqual("", row.Needs);
        Assert.AreEqual("Ошибка: клип 4 не собрался, остальные готовы", several.Past[1].State);
    }

    /// <summary>INB-9: one button for all the recordings, also without channels; none when nobody waits.</summary>
    [TestMethod]
    public void Inb9_HowManyClipsWait()
    {
        var full = ClipsPageTests.Full();
        Assert.AreEqual("Разобрать клипы: 9", Overview.From(full).Waiting);
        var noChannels = Overview.From(full with { Channels = new([]) });
        Assert.AreEqual((true, "Разобрать клипы: 9"), (noChannels.NoChannels, noChannels.Waiting));
        Assert.AreEqual("", Overview.From(ClipsPageTests.State(ClipsPageTests.Recording(1, "Вечер", "a", full.Recordings.At, ClipsPageTests.Clip(1, ClipState.Unchecked), ClipsPageTests.Clip(2, ClipState.Checking), ClipsPageTests.Clip(3, ClipState.Accepted)))).Waiting);
    }

    /// <summary>OVR-4, DB-8: before the press it is seen what is downloaded again, and that the deleted ones come back.</summary>
    [TestMethod]
    public void Ovr4_WhatContinueDownloadsAgain()
    {
        const string back = " Вернутся в работу и те, что вы потом удалили или отменили.", copy = "Копия не помнит, что было потом, поэтому сама программа не продолжает. ";
        var here = Item(StepName.Speech, StepState.WaitsAfterRestore);
        var (gone, unknown) = (here with { VideoBytes = null }, here with { VideoBytes = null, LengthS = null });
        string Text(params RecordingItem[] items) => Overview.From(State([.. items.Select((item, n) => Numbered(n + 1, item))])).Affairs.Single().Text;
        Assert.AreEqual($"{copy}Видео у всех на месте.{back}", Text(here, here));
        Assert.AreEqual($"{copy}Заново придётся скачать 1 запись из 2: около 10,9 ГБ.{back}", Text(here, gone));
        Assert.AreEqual($"{copy}Заново придётся скачать 3 записи из 4: около 21,8 ГБ и ещё 1 неизвестного размера.{back}", Text(here, gone, gone, unknown));
        Assert.AreEqual($"{copy}Заново придётся скачать 2 записи из 2: сколько это места, неизвестно.{back}", Text(unknown, unknown));
        Assert.EndsWith("Видео нет. Если продолжить, оно скачается заново, около 10,9 ГБ. Если вы потом удалили видео или отменили запись, она всё равно вернётся в работу.", Text(gone));
        Assert.EndsWith("Видео нет. Если продолжить, оно скачается заново. Если вы потом удалили видео или отменили запись, она всё равно вернётся в работу.", Text(unknown));
    }

    /// <summary>DB-8: both were downloaded after the copy, one was deleted then. The file that is here is taken, not downloaded.</summary>
    [TestMethod]
    public async Task Ovr4_AfterARealReturnToACopy()
    {
        using var bench = new Bench();
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        await bench.DoAsync("run");
        await bench.DoAsync($"delete video {Bench.Second} --yes");
        await bench.DoAsync($"restore {copy}");
        var affair = Overview.From(new(bench.Look(RecordingsState.Read))).Affairs.Single();
        Assert.AreEqual(("Ждёт вас после возврата к копии: 2 записи", "Продолжить все"), (affair.Title, affair.DoWords));
        Assert.Contains("Заново придётся скачать 1 запись из 2: сколько это места, неизвестно.", affair.Text);
        foreach (var row in affair.About)
            await bench.DoAsync($"retry {row.Id}");
        await bench.DoAsync("run");
        Assert.AreEqual((1, 2), (bench.Count(StepName.Video), bench.Count(StepName.Video, Bench.Second)));
    }

    /// <summary>OVR-3.</summary>
    [TestMethod]
    public void Ovr3_TheSameIsOneAffair()
    {
        RecordingItem[] Several(int count, RecordingItem item, bool ofOneChannel = true) => [.. Enumerable.Range(1, count).Select(n => Numbered(n, item, ofOneChannel ? "primer_studio" : $"primer_{n}"))];
        var video = Item(StepName.Video, StepState.Failed, "TwitchDownloader (info): нет сети", 3);
        var now = Overview.From(State(Several(12, video)));
        Assert.AreEqual(("Видео не скачалось: 12 записей", "Повторить все", "Показать", 12), (now.Affairs.Single().Title, now.Affairs[0].DoWords, now.Affairs[0].More, now.Affairs[0].About.Count));
        Assert.StartsWith("Связь обрывалась", now.Affairs[0].Text);
        now = Overview.From(State(Several(12, video)), new(Affair: now.Affairs[0].Key));
        Assert.AreEqual((true, "Свернуть"), (now.Affairs[0].IsOpen, now.Affairs[0].More));

        Assert.AreEqual("Продолжить все", Overview.From(State(Several(2, Item(StepName.Speech, StepState.WaitsAfterRestore)))).Affairs.Single().DoWords);
        Assert.AreEqual((ScreenAction.Retry, AffairButton.Folder), Overview.From(State(Item(StepName.Speech, StepState.Failed, "путь python из settings.json не найден", 1))).Affairs.Single() is var path ? (path.Do, path.Button) : default);
        foreach (var (item, title) in new[]
        {
            (Item(StepName.Render, StepState.Failed, Error, 3), "Клипы не собрались: 2 записи"),
            (Item(StepName.Video, StepState.Unavailable, Gone), "Twitch не отдал запись: 2 записи"),
            (Item(StepName.Speech, StepState.WaitsForSpace, "свободно 3 ГиБ, нужно 5 ГиБ"), "Мало места: 2 записи ждут"),
            (Item(StepName.Selection, StepState.WaitsForCamera), "Отметьте камеру: primer_studio"),
        })
            Assert.AreEqual(title, Overview.From(State(Several(2, item))).Affairs.Single().Title);
        Assert.AreEqual("Клипы не собрались: 2 записи", Overview.From(State(Numbered(1, Item(StepName.Render, StepState.Failed, Error, 3)),
            Numbered(2, Item(StepName.Render, StepState.Failed, Error, 3, others: 2)))).Affairs.Single().Title); // whatever clips they are
        Assert.AreEqual(("Запись так и не готова: 2 записи", "Проверить ещё раз", ""), Overview.From(Streams(Stream(StreamState.NotReady, 1), Stream(StreamState.NotReady, 2))).Affairs.Single() is var late
            ? (late.Title, late.DoWords, late.CancelWords) : default); // several are not cancelled by one press
        var camera = Item(StepName.Selection, StepState.WaitsForCamera);
        Assert.HasCount(2, Overview.From(State(Several(2, camera, false))).Affairs);
        var three = Overview.From(State(Several(3, camera, false))).Affairs.Single();
        Assert.AreEqual("Отметьте камеру: 3 канала", three.Title);
        Assert.AreEqual($"Отметить камеру: {State(Several(3, camera, false)).Recordings.Items.First(i => i.Row.Id == three.About[0].Id).Channel}", three.DoWords); // CAM-1: one button opens one screen
        ChannelsState lost = new([.. Enumerable.Range(1, 3).Select(n => new ChannelItem($"primer_{n}", true, false, true))]);
        Assert.AreEqual("Twitch не находит 3 канала", Overview.From(State() with { Channels = lost }).Affairs.Single().Title);
    }

    [TestMethod]
    public void Ovr3_OfMoreThanFourThreeAreSeen()
    {
        List<RecordingItem> items = [Item(StepName.Selection, StepState.WaitsForCamera), Item(StepName.Speech, StepState.WaitsAfterRestore), Item(StepName.Speech, StepState.Failed, Error, 3)];
        items = [.. items.Select((item, n) => Numbered(n + 1, item))];
        var state = State([.. items]) with { Disk = Full };
        var now = Overview.From(state);
        Assert.AreEqual((4, ""), (now.Affairs.Count, now.MoreAffairs));
        now = Overview.From(state with { Key = NoKey });
        CollectionAssert.AreEqual(new[] { "Не найден ключ Twitch", "Речь не распозналась", "Ждёт вас после возврата к копии" }, now.Affairs.Select(a => a.Title).ToList());
        Assert.AreEqual("Показать ещё 2", now.MoreAffairs);
        // What does not stop the work does not hide what does.
        now = Overview.From(state with { Key = Works with { File = KeyFile.Accepted, Check = CheckResult.NoConnection } }, new(Affairs: true));
        CollectionAssert.AreEqual(new[] { "Речь не распозналась", "Ждёт вас после возврата к копии", "Отметьте камеру: primer_studio", "Записи дошли до предела", "Нет связи с Twitch", "Удалите насовсем открытый файл с ключом Twitch" },
            now.Affairs.Select(a => a.Title).ToList());
        now = Overview.From(state with { Key = NoKey }, new(Affairs: true));
        Assert.AreEqual((5, "Свернуть"), (now.Affairs.Count, now.MoreAffairs));
    }

    [TestMethod]
    public void Ovr5_TheGoingRecordingTheQueueAndTheLastOnes()
    {
        var state = State([Numbered(1, Item(StepName.Render, StepState.Done)), Numbered(2, Item(StepName.Speech, StepState.Running)), .. Enumerable.Range(3, 6).Select(n => Numbered(n, Item(StepName.Video, StepState.Queued))),
            .. Enumerable.Range(9, 9).Select(n => Numbered(n, Item(StepName.Render, StepState.Done)) with { LengthS = n * 1000 })]);
        state = state with { Recordings = state.Recordings with { Streams = [new(Stream(StreamState.Skipped, 7), "kofe_i_kod")] } };
        var now = Overview.From(state);
        Assert.AreEqual(("Распознаётся речь: 2 ч 30 мин из 4 ч 12 мин", "шаг 3 из 8", 8, 9000 / 15120.0), (now.Now!.Row.State, now.Now.Step, now.Now.Steps.Count, now.Now.Row.Done));
        CollectionAssert.AreEqual(new[] { "1000000003", "1000000004", "1000000005", "1000000006" }, now.Queue.Select(r => r.Recording).ToList()); // in the order of the work
        Assert.AreEqual("Показать ещё 2", now.MoreQueue);
        Assert.AreEqual(("stream 7", "kofe_i_kod · 26\u00a0декабря,\u00a07:00", "Пропущена: короче 10 минут", ""), (now.Past[0].Id, now.Past[0].Below, now.Past[0].State, now.Past[0].Length)); // the newest on top
        Assert.AreEqual(("1000000017", "Вечер разговоров и шахмат", "primer_studio · 25\u00a0декабря,\u00a016:05", "4 ч 43 мин", 1.0, 10), now.Past[1] is var row ? (row.Id, row.Title, row.Below, row.Length, row.Share, row.Marks.Count) : default);
        Assert.AreEqual(16 / 17.0, now.Past[2].Share, 1e-9);
        Assert.AreEqual((8, "Показать остальные 3", ""), (now.Past.Count, now.MorePast, now.Empty));
        var all = Overview.From(state, new(Queue: true, Past: true));
        Assert.AreEqual((6, "Свернуть", 11, "Свернуть"), (all.Queue.Count, all.MoreQueue, all.Past.Count, all.MorePast));

        // Back to waiting for its recording: not in the queue. A pause: the step that was stopped is still the one.
        var back = Overview.From(State(Item(StepName.Video, StepState.Queued) with { Stream = Stream(StreamState.WaitsForRecording, recording: Id) }));
        Assert.AreEqual((0, "Стрим закончился, ждём запись"), (back.Queue.Count, back.Past.Single().State));
        var paused = Overview.From(State(Numbered(1, Item(StepName.Speech, StepState.Queued, begun: false)), Numbered(2, Item(StepName.Speech, StepState.Queued))) with { Paused = true });
        Assert.AreEqual(("На паузе, шаг «Распознать речь»", 8, "В очереди, начнётся после паузы"), (paused.Now!.Row.State, paused.Now.Steps.Count, paused.Queue.Single().State));
        Assert.AreEqual(("Собираются клипы: 3 из 10", "шаг 7 из 8"), Overview.From(State(Item(StepName.Render, StepState.Running, others: 3))).Now is { } last ? (last.Row.State, last.Step) : default);
        Assert.IsEmpty(Overview.From(State(Item(StepName.Selection, StepState.WaitsForGpu, "видеокарта не отвечает"))).Now!.Steps);

        // One clip has failed: between the steps of the others the recording is still in the work.
        var between = Overview.From(State(Item(StepName.Render, StepState.Failed, Error, 3, others: 2)));
        Assert.AreEqual(("Обработка скоро продолжится", 1, 0, 1), (between.Heading, between.Queue.Count, between.Past.Count, between.Affairs.Count));
        var over = Overview.From(State(Item(StepName.Render, StepState.Failed, Error, 3)));
        Assert.AreEqual(("Работа ждёт вас", 0, 1), (over.Heading, over.Queue.Count, over.Past.Count));
    }

    [TestMethod]
    public void Ovr5_TheDiskAndTheChannels()
    {
        var now = Overview.From(State());
        Assert.AreEqual(new DiskWords(1 - (212 / 931.0), "Свободно 212 ГБ из 931", "Записи занимают 60 ГБ"), now.Disk);
        Assert.AreEqual(new ChannelsWords("1 канал под наблюдением", "Сейчас никто не в эфире", false), now.Channels);
        Assert.AreEqual("Записей пока нет. Первая появится здесь, когда закончится стрим и Twitch выложит запись.", now.Empty);
        foreach (var step in new[] { StepState.Running, StepState.Queued }) // there is one, it is above
            Assert.AreEqual((0, ""), Overview.From(State(Item(StepName.Speech, step))) is var first ? (first.Past.Count, first.Empty) : default);
        ChannelsState channels = new([.. Enumerable.Range(1, 4).Select(n => new ChannelItem($"primer_{n}", true, true, false)), new("primer_5", false, true, false)]);
        Assert.AreEqual(new ChannelsWords("4 канала под наблюдением", "Сейчас в эфире: primer_1, primer_2, primer_3 и ещё 1", true), Overview.From(State() with { Channels = channels }).Channels);
        Assert.AreEqual(new ChannelsWords("4 канала под наблюдением", "Кто в эфире, сейчас не узнать", false), Overview.From(State() with { Channels = channels with { Check = CheckResult.NoConnection } }).Channels);
        var unknown = Overview.From(State() with { Channels = null, Disk = null });
        Assert.AreEqual((null, null, "Записей пока нет."), (unknown.Disk, unknown.Channels, unknown.Empty));
    }

    [TestMethod]
    public async Task Ovr5_TheDiskIsTheRealOne()
    {
        using var bench = new Bench();
        await bench.FillAsync();
        await bench.DoAsync("run");
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        var state = session.Read();
        Assert.AreEqual((1000 * Bench.GiB, new DriveInfo(bench.Folder.Data.Root).TotalSize, new FileInfo(bench.Folder.Data.Video(Bench.First)).Length), (state.Disk!.Free, state.Disk.Total, state.Disk.Recordings));
        Assert.AreEqual(200 * Bench.GiB, state.Disk.Limit);
        Assert.DoesNotContain("предел", Overview.From(state).Heading);
    }

    /// <summary>The loop with imitations: what it really writes. Nothing new is equal, so nothing is redrawn; UI-10: no reason of the program.</summary>
    [TestMethod]
    public async Task Overview_FollowsTheLoop()
    {
        using var bench = new Bench();
        Overview Now() => Overview.From(new(bench.Look(RecordingsState.Read)));
        await bench.SetProfileAsync(Bench.Profile);
        Assert.AreEqual("Проверяем связь с Twitch…", Now().Heading);
        await bench.FillAsync("""{"name": "channel_one", "selection_card": "Выдуманная карточка"}""", Bench.First, Bench.Second);
        Assert.AreEqual(("Обработка скоро продолжится", 2, 0), (Now().Heading, Now().Queue.Count, Now().Affairs.Count));
        Overview? going = null;
        bench.Behaviors[StepName.Speech] = (_, _, _) =>
        {
            going = Now();
            return Task.FromResult<StepResult?>(null);
        };
        await bench.DoAsync("run");
        Assert.AreEqual(("Обрабатывается стрим channel_one", "шаг 3 из 8"), (going!.Heading, going.Now!.Step));
        Assert.AreEqual(("Отметьте камеру: channel_one", 2), (going.Affairs.Single().Title, going.Affairs[0].About.Count)); // at once after the download
        Assert.AreEqual(("Работа ждёт вас", 2), (Now().Heading, Now().Affairs.Single().About.Count));

        await bench.SetProfileAsync(Bench.Profile.Replace("[0, 0, 400, 300]", "[0, 0, 401, 300]"));
        bench.Behaviors[StepName.Render] = (job, start, _) => Task.FromResult<StepResult?>(job.Recording == Bench.Second && start == 2 ? new StepResult.Error("IOException " + Imitation.Bait) : null);
        await bench.DoAsync("run");
        var now = Now();
        Assert.AreEqual("Клип 2 не собрался, остальные готовы", now.Affairs.Single().Title);
        Assert.DoesNotContain(Imitation.Bait, now.ToString() + now.Affairs[0] + now.Past[0]);
        CollectionAssert.AreEquivalent(new[] { "Готово: 2 клипа", "Ошибка: клип 2 не собрался, остальные готовы" }, now.Past.Select(r => r.State).ToList());
        Assert.AreEqual(Now(), now);
        Assert.AreNotEqual(going, now);
    }
}
