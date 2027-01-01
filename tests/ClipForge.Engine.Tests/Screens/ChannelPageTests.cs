using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Tests.Screens;

[TestClass]
public class ChannelPageTests
{
    private const string Id = "channel-1", NewOne = "После следующего стрима программа скачает запись, попросит отметить камеру и сделает клипы.";

    private static readonly LastOffer Offer = new("2000000001", RecordingPageTests.Now.AddDays(-1), 15000, 11L << 30);

    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    internal static ChannelProfile Of(string name, string profile = "", bool watched = true, bool gone = false, string? id = null) =>
        new(new(id ?? name, name, watched, null, gone, null, false, null, null), Profile.Parse($$"""{"name": "{{name}}"{{profile}}}"""));

    private static ScreenState State(ChannelProfile channel, params RecordingItem[] items) =>
        OverviewTests.State([.. items.Select((item, n) => OverviewTests.Numbered(n + 1, item))]) with { Profiles = [channel], ClipLength = new(180, []) };

    private static ChannelProfile One(string profile = "", bool watched = true, bool gone = false) => Of("primer_studio", profile, watched, gone, Id);

    private static ChannelPage Page(ScreenState state, ChannelOpen? open = null) => ChannelPage.Of(state, Id, open ?? new())!;

    private static RecordingItem Done => RecordingPageTests.Item(StepName.Render, StepState.Done);

    [TestMethod]
    public void Chn2_WhatTheListSays()
    {
        var state = State(One(), Done);
        Live("Не в эфире", Mark.Nothing, state);
        Live("В эфире", Mark.Live, state with { Channels = new([new("primer_studio", true, true, false)]) });
        Live("Не в эфире", Mark.Nothing, state with { Channels = new([new("primer_dva", true, true, false)]) });
        Live("Проверяем связь с Twitch…", Mark.Waits, state with { Channels = null });
        Live("Нет связи с Twitch", Mark.Held, state with { Channels = state.Channels! with { Check = CheckResult.NoConnection } });
        Live("Не найден ключ Twitch", Mark.Error, state with { Key = OverviewTests.NoKey, Channels = null });
        Live("Twitch не находит канал", Mark.Error, state with { Profiles = [One(gone: true)] });
        Live("Не следим", Mark.Nothing, state with { Profiles = [One(watched: false, gone: true)], Channels = new([new("primer_studio", false, true, false)]) });

        Camera("Камера не отмечена", Mark.NeedsYou, "");
        Camera("Камера отмечена: 2 места", Mark.Done, """, "camera": [[0, 0, 400, 300], [500, 0, 400, 300]]""");
        Camera("Окошка нет: лицо в клипе крупно, экран целиком", Mark.Done, """, "camera": "no_window" """);
        Camera("Камеры нет: в клипе экран целиком", Mark.Done, """, "camera": "no_camera" """);

        var row = ChannelPage.List(State(One())).Single();
        Assert.AreEqual(("", "Записей ещё не было"), (row.Day, row.Last.Text));
        row = ChannelPage.List(State(One(), Done, RecordingPageTests.Item(StepName.Speech, StepState.Running))).Single();
        Assert.StartsWith("Последняя запись, ", row.Day);
        Assert.AreEqual(Mark.Works, row.Last.Mark);
        Assert.AreEqual($"primer_studio. Не в эфире. Камера не отмечена. {row.Day}. {row.Last.Text}", row.Aloud);
        Assert.AreEqual("", ChannelPage.List(State(Of("primer_dva"), Done)).Single().Day); // not of another channel
        Assert.IsEmpty(ChannelPage.List(State(One()) with { Profiles = [] }));

        // A stream that has no recording yet is newer than the recordings.
        var waiting = State(One(), Done);
        waiting = waiting with { Recordings = waiting.Recordings with { Streams = [new(RecordingPageTests.Stream(StreamState.WaitsForRecording) with { StartedAt = RecordingPageTests.Now, Id = 7 }, "primer_studio")] } };
        Assert.AreEqual(RecordingWords.Of(waiting.Recordings, waiting.Recordings.Streams[0]).Line, ChannelPage.List(waiting).Single().Last.Text);
        Assert.HasCount(2, Page(waiting).Records);

        static void Live(string words, Mark mark, ScreenState state) => Assert.AreEqual(new MarkedWords(words, mark), ChannelPage.List(state).Single().Live);

        static void Camera(string words, Mark mark, string profile) => Assert.AreEqual(new MarkedWords(words, mark), ChannelPage.List(State(One(profile))).Single().Camera);
    }

    [TestMethod]
    public void Chn3_ANewChannel()
    {
        Assert.AreEqual(new ChannelBox("", NewOne, Mark.Waits, ChannelButton.None, ""), Page(State(One())).Boxes.Single()); // neither the second sentence nor the button
        var day = Russian.Day(Offer.StartedAt, RecordingPageTests.Now);
        var offered = Page(State(One()), new(Last: Offer)).Boxes.Single();
        Assert.AreEqual(new ChannelBox("", $"{NewOne} Можно не ждать и взять последнюю запись: {day}, 4 ч 10 мин, скачать нужно около 11 ГБ.", Mark.Waits, ChannelButton.Last, "Обработать последнюю запись"), offered);
        Assert.EndsWith(" Программа на паузе: запись встанет в очередь, а скачивание начнётся, когда вы снимете паузу.", Page(State(One()) with { Paused = true }, new(Last: Offer)).Boxes.Single().Text);
        Assert.AreEqual("Проверяем…", Page(State(One()), new(Last: Offer, Busy: true)).Boxes.Single().ButtonWords);

        // Not a new one; not watched: no promise about the next stream.
        Assert.IsEmpty(Page(State(One(), Done)).Boxes);
        Assert.StartsWith($"Можно взять последнюю запись с Twitch: {day}", Page(State(One(), Done), new(Last: Offer)).Boxes.Single().Text);
        Assert.StartsWith("Можно взять последнюю запись с Twitch: ", Page(State(One(watched: false)), new(Last: Offer)).Boxes[^1].Text);
        Assert.DoesNotContain("попросит отметить", Page(State(One(""", "camera": "no_camera" """))).Boxes.Single().Text);

        // The program has taken it by itself meanwhile, as a recording or as a stream that was skipped.
        var taken = State(One(), Done);
        Assert.IsEmpty(Page(taken, new(Last: Offer with { Id = taken.Recordings.Items[0].Row.Id })).Boxes);
        taken = taken with { Recordings = taken.Recordings with { Streams = [new(RecordingPageTests.Stream(StreamState.Skipped, recording: Offer.Id), "primer_studio")] } };
        Assert.IsEmpty(Page(taken, new(Last: Offer)).Boxes);
    }

    [TestMethod]
    public void Chn4_TheCameraAndTheBanners()
    {
        const string camera = """, "camera": [[0, 0, 400, 300]]""", offer = "Не отмечены: реклама на экране стримера будет видна в клипах. Отмечать не обязательно.",
            marked = "Камера отмечена: 1 место. Если стример поменял оформление, отметьте заново: сама программа этого не заметит.";
        var video = Done with { VideoBytes = 1, LengthS = 100 };
        Says("Камера не отмечена. Без отметки клипы с этого канала не делаются.", "", "Отметить камеру||", "", video);
        Says("Камера не отмечена. Отметить можно будет, как только скачается запись: программа напомнит.", "", "||", "", video with { VideoBytes = null });
        Says(marked, offer, "Изменить отметку||Отметить баннеры", camera, video);
        Says("Камеры нет: в клипе экран целиком.", offer, "Изменить ответ||Отметить баннеры", """, "camera": "no_camera" """ + """, "banners": {"screen": []}""", video);
        Says("Окошка нет: лицо в клипе крупно, экран целиком.", offer, "Изменить ответ||Отметить баннеры", """, "camera": "no_window" """, video);
        Says(marked, "Размыто: 3 места. Реклама на новом месте останется видна: добавьте его сами.", "Изменить отметку||Изменить баннеры",
            camera + """, "banners": {"face": [[0, 0, 60, 40]], "screen_cam0": [[0, 0, 60, 40], [100, 0, 60, 40]]}""", video);

        // CAM-3: there is nothing to take the frames of.
        Says($"{marked} Кадров пока нет. Они появятся, как только скачается первая запись канала.", offer, "||", camera);
        Says($"{marked} Кадров нет: видео этой записи удалено. Отметить камеру можно будет на следующей записи канала.", offer, "||", camera, video with { Row = video.Row with { VideoDeleted = true } });

        // CAM-12: a draft instead of all of these buttons.
        var draft = new CameraDraft("1000000001", []).ToJson();
        var begun = One(camera) with { Channel = One().Channel with { Draft = draft } };
        Check($"{marked} Есть отметка, которую вы не сохранили.", offer, "Продолжить отметку|Отменить изменения|", State(begun, video));
        Check($"{marked} Есть отметка, которую вы не сохранили. Кадров нет: видео этой записи удалено.", offer, "|Отменить изменения|", State(begun, video with { Row = video.Row with { VideoDeleted = true } }, video));

        // CHN-5: the place of the donations is drawn on the newest recording that has its video.
        var three = State(One(), video, video, video with { VideoBytes = null });
        Assert.AreEqual(three.Recordings.Items[1].Row.Id, ChannelPage.Newest(three, "primer_studio")!.Row.Id);
        Assert.AreEqual("Отметить место", Page(three).DonationButton);
        Assert.AreEqual("Изменить место", Page(three with { Profiles = [One(""", "donation_area": [0, 0, 400, 300]""")] }).DonationButton);
        Assert.AreEqual("", Page(State(One())).DonationButton);

        static void Says(string camera, string banners, string buttons, string profile, params RecordingItem[] items) => Check(camera, banners, buttons, State(One(profile), items));

        static void Check(string camera, string banners, string buttons, ScreenState state) =>
            Assert.AreEqual((camera, banners, buttons), Page(state) is var page ? (page.Camera.Text, page.Banners, $"{page.CameraButton}|{page.GiveUp}|{page.BannerButton}") : default);
    }

    /// <summary>CHN-6: a channel from before stage 3 and one that is switched off look the same.</summary>
    [TestMethod]
    public void Chn6_Chn8_NotWatchedAndLost()
    {
        var page = Page(State(One(watched: false), Done));
        Assert.AreEqual(new ChannelBox("Программа не следит за этим каналом: новые стримы она не заметит.", "", Mark.NeedsYou, ChannelButton.Watch, "Следить"), page.Boxes.Single());
        Assert.IsFalse(page.Watched);
        Assert.AreEqual("Записи, которые уже в очереди, обработаются до конца.", Page(State(One(watched: false), RecordingPageTests.Item(StepName.Speech, StepState.Queued))).Boxes.Single().Text);
        Assert.IsTrue(Page(State(One(), Done)).Watched);

        Assert.AreEqual(new ChannelBox("Twitch больше не находит этот канал", "Его могли переименовать или удалить. Готовые записи и клипы на месте.", Mark.Error, ChannelButton.Unwatch, "Перестать следить за каналом") { AddWords = "Добавить под новым именем" },
            Page(State(One(gone: true))).Boxes.Single());
        Assert.AreEqual(ChannelButton.Watch, Page(State(One(watched: false, gone: true))).Boxes.Single().Button);
        Assert.IsNull(ChannelPage.Of(State(One()), "other", new()));
    }

    [TestMethod]
    public void Chn5_TheRestOfThePage()
    {
        var state = State(One(""", "min_length": 161, "clips": 7, "selection_card": "а", "caption_card": "б", "donation_area": [0, 0, 400, 300]"""), [.. Enumerable.Repeat(Done, 8)]);
        var page = Page(state);
        Assert.AreEqual((161, 7, "а", "б", "Место отмечено.", "Язык речи: русский"), (page.MinLength, page.ClipCount, page.SelectionCard, page.CaptionCard, page.Donations, page.Language));
        Assert.AreEqual("Между самым коротким и самым длинным клипом меньше 20 секунд: клипов может почти не быть.", page.Near);
        Assert.AreEqual("", Page(state with { ClipLength = new(181, []) }).Near);
        Assert.AreEqual((6, "Показать остальные 2"), (page.Records.Count, page.More));
        Assert.DoesNotContain("primer_studio", page.Records[0].Below);
        page = Page(state, new(All: true));
        Assert.AreEqual((8, "Свернуть"), (page.Records.Count, page.More));
        Assert.AreEqual(state.Recordings.Items[^1].Row.Id, page.Records[0].Id); // the newest first
        Assert.AreEqual(page, Page(state, new(All: true))); // nothing is redrawn while nothing is new
    }

    private const string Full = """{"name": "channel_one", "selection_card": "а", "caption_card": "б", "zoom": false, "donation_template": "iVBORw0KGgo=", "words": {"ладъя": "ладья"}, "camera": [[0, 0, 400, 300]], "banners": {"face": [[0, 0, 60, 40]]}}""";

    private (Database Database, string Channel) Base()
    {
        var database = folder.Open();
        Channel.Set(database, Profile.Parse(Full));
        database.Write(_ => database.Connection.Execute("UPDATE channels SET scenes = '{}'"));
        return (database, WatchedChannel.Read(database.Connection).Single().Id);
    }

    private static Profile Now(Database database) => ChannelProfile.Read(database.Connection).Single().Profile;

    [TestMethod]
    public void Chn5_OnlyTheFieldChanges()
    {
        var (database, channel) = Base();
        using var _ = database;
        CommonSettings("60");
        Assert.AreEqual(new Saved(60, 20, "Сохранено"), ChannelFields.MinLength(database, channel, "60")); // equal to the maximum
        Assert.AreEqual(new Saved(60, null, "Можно от 10 до 60. Сохранено: 60"), ChannelFields.MinLength(database, channel, "61"));
        Assert.AreEqual(new Saved(10, 60, "Можно от 10 до 60. Сохранено: 10"), ChannelFields.MinLength(database, channel, "9"));
        Assert.AreEqual(new Saved(1, 10, "Можно от 1 до 50. Сохранено: 1"), ChannelFields.Clips(database, channel, "0"));
        Assert.AreEqual(new Saved(50, 1, "Можно от 1 до 50. Сохранено: 50"), ChannelFields.Clips(database, channel, "51"));
        Assert.AreEqual(new Saved(50, null, "Можно от 1 до 50. Сохранено: 50"), ChannelFields.Clips(database, channel, "много"));
        Assert.AreEqual(new Saved(0, 0, "Сохранено"), ChannelFields.SelectionCard(database, channel, " \r\n"));
        Assert.AreEqual(new Saved(0, 0, "Сохранено"), ChannelFields.CaptionCard(database, channel, ""));
        Assert.AreEqual(new Saved(0, null, "Сохранено"), ChannelFields.CaptionCard(database, channel, " "));
        Assert.AreEqual(Profile.Parse(Full.Replace("\"selection_card\": \"а\", \"caption_card\": \"б\", ", "\"min_length\": 10, \"clips\": 50, ")).ToJson(), Now(database).ToJson()); // zoom and the template too
        Assert.AreEqual("{}", WatchedChannel.Read(database.Connection).Single().Scenes); // CH-6: the camera is the same
        ChannelFields.SelectionCard(database, channel, "в");
        Assert.AreEqual(("в", null), (Now(database).SelectionCard, Now(database).CaptionCard));
        Assert.HasCount(1 + 1 + 1 + 3 + 2 + 1, TestFolder.Events(database).FindAll(e => e != "CameraChanged")); // DB-6: only what has changed

        void CommonSettings(string longest) => ClipLengthBlock.Save(database, longest);
    }

    [TestMethod]
    public void Chn5_HalfOfAWordDoesNothing()
    {
        var (database, channel) = Base();
        using var _ = database;
        List<WordRow> rows = [.. ChannelFields.Rows(Now(database)), new() { Heard = "прим ер" }, new() { Written = "x" }, new() { Heard = " Ладъя ", Written = "ещё раз" }, new()];
        Assert.AreEqual(new Saved(0, null, "Сохранено"), ChannelFields.Words(database, channel, rows));
        CollectionAssert.AreEqual(new[] { "", "Заработает, когда заполнены обе части", "Заработает, когда заполнены обе части", "Не действует: это слово уже есть выше", "" }, rows.ConvertAll(r => r.Hint));
        rows[1].Written = " пример ";
        Assert.AreEqual(0, ChannelFields.Words(database, channel, rows).Before);
        Assert.AreEqual("", rows[1].Hint);
        CollectionAssert.AreEqual(new[] { "ладъя=ладья", "прим ер=пример" }, Now(database).Words.Select(w => $"{w.Key}={w.Value}").ToList());
        rows[0].Written = ""; // the second line of the same word takes its place
        ChannelFields.Words(database, channel, rows);
        CollectionAssert.AreEquivalent(new[] { "Ладъя=ещё раз", "прим ер=пример" }, Now(database).Words.Select(w => $"{w.Key}={w.Value}").ToList());
        ChannelFields.Words(database, channel, []);
        Assert.IsEmpty(Now(database).Words);
    }

    [TestMethod]
    public void Ovr4_ALostChannelIsOpenedFromTheOverview()
    {
        ChannelItem Lost(int n) => new($"primer_{n}", true, false, true);
        var affair = Overview.From(OverviewTests.State() with { Channels = new([Lost(1)]) }).Affairs.Single();
        Assert.AreEqual(("Открыть канал", "primer_1"), (affair.ButtonWords, affair.Channel));
        affair = Overview.From(OverviewTests.State() with { Channels = new([Lost(1), Lost(2), Lost(3)]) }).Affairs.Single();
        Assert.AreEqual(("Открыть каналы", null), (affair.ButtonWords, affair.Channel));
    }
}
