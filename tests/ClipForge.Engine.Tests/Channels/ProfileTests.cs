using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Channels;

[TestClass]
public class ProfileTests
{
    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    /// <summary>The least profile with one more field.</summary>
    private static Profile With(string fields) =>
        Profile.Parse($$"""{"name": "channel_one", "selection_card": "карточка", {{fields}}}""");

    [TestMethod]
    public void Ch1_DefaultsAndEveryField()
    {
        var least = Profile.Parse(TestFolder.Profile);
        Assert.AreEqual(("ru", 20, 10), (least.Language, least.MinLength, least.Clips));
        Assert.IsNull(least.Camera);
        Assert.IsTrue(least.Zoom, "ZOOM-6: also in a profile made before the zooms");
        Assert.IsNull(least.Banners, "BAN-1: also in a profile made before the blurs");

        var full = With("""
            "language": "en", "zoom": false, "min_length": 10, "clips": 3, "camera": [[0, 0, 100, 50]], "caption_card": "вторая",
            "words": {"услышано": "Написано"}, "donation_area": [384, 14, 1152, 64], "donation_template": "iVBORw0KGgo="
            """);
        Assert.AreEqual(full.ToJson(), Profile.Parse(full.ToJson()).ToJson());
        Assert.AreEqual(("en", 10, 3), (full.Language, full.MinLength, full.Clips));
        Assert.AreEqual("Написано", full.Words["услышано"]);
        Assert.IsFalse(full.Zoom);
        Assert.AreEqual(new Rect(384, 14, 1152, 64), full.DonationArea);
    }

    [TestMethod]
    [DataRow("\"min_length\": 9")]
    [DataRow("\"min_length\": 181")]
    [DataRow("\"min_length\": \"20\"")]
    [DataRow("\"min_length\": 20, \"min_length\": 30")]
    [DataRow("\"clips\": 0")]
    [DataRow("\"language\": \"русский\"")]
    [DataRow("\"language\": null")]
    [DataRow("\"zoom\": \"да\"")]
    [DataRow("\"min_lenght\": 20")]
    [DataRow("\"camera\": []")]
    [DataRow("\"camera\": [null]")]
    [DataRow("\"camera\": \"other\"")]
    [DataRow("\"camera\": [[0, 0, 10]]")]
    [DataRow("\"camera\": [[1900, 0, 100, 50]]")]
    [DataRow("\"camera\": [[2147483647, 0, 2147483647, 50]]")]
    [DataRow("\"donation_area\": [0, 0, 0, 5]")]
    [DataRow("\"donation_template\": \"AAAA\"")]
    [DataRow("\"words\": {\"a\": null}")]
    [DataRow("\"words\": {\"a\": \"x\", \"A\": \"y\"}")]
    [DataRow("\"caption_card\": \"---\\nзаметки\"")]
    public void Ch1_AWrongFieldIsRefused(string field) => Assert.ThrowsExactly<RefusedException>(() => With(field));

    [TestMethod]
    public void Ch6_PlacesOfBannersInEveryKindOfScene()
    {
        const string text = "\"camera\": [[0, 0, 100, 50]], \"banners\": {\"face\": [[1500, 0, 400, 200], [0, 900, 100, 180]], \"screen\": [], \"screen_cam0\": [[2, 4, 6, 8]]}";
        var banners = Profile.Parse(With(text).ToJson()).Banners!;
        CollectionAssert.AreEqual(new Rect[] { new(1500, 0, 400, 200), new(0, 900, 100, 180) }, banners["face"].ToArray());
        Assert.AreEqual(new Rect(2, 4, 6, 8), banners["screen_cam0"].Single());
        Assert.IsEmpty(banners["screen"]);
    }

    [TestMethod]
    [DataRow("{\"other\": []}")]
    [DataRow("{\"screen_cam1\": []}")] // there is one window
    [DataRow("{\"face\": null}")]
    [DataRow("{\"face\": [null]}")]
    [DataRow("{\"face\": [[0, 0, 10]]}")]
    [DataRow("{\"face\": [[0, 0, 10, 0]]}")]
    [DataRow("{\"face\": [[1900, 0, 100, 50]]}")]
    [DataRow("{\"face\": [[0, 0, \"nickname\", 1]]}")]
    [DataRow("{\"face\": [], \"face\": []}")]
    [DataRow("[[0, 0, 10, 10]]")]
    public void Ch6_AWrongPlaceIsRefused(string banners)
    {
        var message = Assert.ThrowsExactly<RefusedException>(() => With($"\"camera\": [[0, 0, 100, 50]], \"banners\": {banners}")).Message;
        Assert.Contains("banners", message);
        Assert.DoesNotContain("nick", message);
    }

    [TestMethod]
    [DataRow("{\"selection_card\": \"карточка\"}")]
    [DataRow("{\"name\": \"channel_one\"}")]
    [DataRow("{\"name\": \"../x\", \"selection_card\": \"карточка\"}")]
    [DataRow("{\"name\": \"channel_one\", \"selection_card\": \"карточка")]
    [DataRow("null")]
    public void Ch1_AWrongFileIsRefusedWithoutQuotingIt(string json) =>
        Assert.DoesNotContain("карточка", Assert.ThrowsExactly<RefusedException>(() => Profile.Parse(json)).Message);

    [TestMethod]
    [DataRow("\"words\": {\"nickname\": 5}", "поле words")]
    [DataRow("\"words\": {\"nick name\": 5}", "поле words")]
    [DataRow("\"camera\": [[0, 0, \"nickname\", 1]]", "поле camera")]
    [DataRow("\"min_length\": \"nickname\"", "поле min_length")]
    [DataRow("\"nickname\": 5", "неизвестное поле")]
    public void Ch1_TheMessageNamesOnlyOurOwnFields(string field, string expected)
    {
        var message = Assert.ThrowsExactly<RefusedException>(() => With(field)).Message;
        StringAssert.Contains(message, expected);
        Assert.DoesNotContain("nick", message);
    }

    [TestMethod]
    [DataRow(10)]
    [DataRow(180)]
    public void Ch1_TheEdgesOfTheShortestClipAreAccepted(int length) =>
        Assert.AreEqual(length, With($"\"min_length\": {length}").MinLength);

    [TestMethod]
    public void Ch1_FormerAndNewValuesAreInTheJournal()
    {
        using var database = folder.Open();
        Assert.IsTrue(Channel.Set(database, With("\"min_length\": 20")));
        Assert.IsFalse(Channel.Set(database, With("\"min_length\": 20")));
        Assert.IsTrue(Channel.Set(database, With("\"min_length\": 15")));
        Assert.IsTrue(Channel.Set(database, With("\"min_length\": 15, \"camera\": \"no_camera\"")));

        CollectionAssert.AreEqual(new[] { "ChannelAdded", "ProfileChanged", "ProfileChanged", "CameraChanged" }, TestFolder.Events(database));
        Assert.AreEqual("20→15", database.Connection.Scalar<string>("""
            SELECT json_extract(details, '$.before.min_length') || '→' || json_extract(details, '$.after.min_length')
            FROM journal WHERE id = 2 AND actor = 'User' AND channel_id IS NOT NULL
            """));
        Assert.AreEqual(1L, TestFolder.Count(database,
            "journal WHERE id = 4 AND json_extract(details, '$.before') IS NULL AND json_extract(details, '$.after') = 'no_camera'"));
        Assert.AreEqual(1L, TestFolder.Count(database, "channels"));
    }

    [TestMethod]
    [DataRow(180, null, 20)]
    [DataRow(20, null, 20)]
    [DataRow(15, null, 15)]
    [DataRow(15, 15, 15)]
    [DataRow(15, 16, null)]
    [DataRow(15, 20, null)]
    public void Ch1_TheShortestClipIsNotLongerThanTheCommonLongestOne(int longest, int? given, int? written)
    {
        using var database = folder.OpenFilled();
        database.Write(t => CommonSettings.Change(t, folder.Clock, s => s with { MaxLength = longest }));
        var (rows, before) = (TestFolder.Events(database).Count, Channel.Current(database, TestFolder.Recording).ToJson());

        var profile = Profile.Parse($$"""{"name": "channel_one", "selection_card": "новая"{{(given is null ? "" : $", \"min_length\": {given}")}}}""");
        if (written is null)
        {
            Assert.Contains($"min_length — не больше {longest}", Assert.ThrowsExactly<RefusedException>(() => Channel.Set(database, profile)).Message);
            Assert.AreEqual((rows, before), (TestFolder.Events(database).Count, Channel.Current(database, TestFolder.Recording).ToJson()));
            return;
        }

        Assert.IsTrue(Channel.Set(database, profile));
        Assert.AreEqual((long)written, database.Connection.Scalar<long>("SELECT json_extract(profile, '$.min_length') FROM channels"));
        Assert.IsFalse(Channel.Set(database, profile));
    }

    [TestMethod]
    public void Ch2_OnlyThePartAboveTheLineGoesToAModel()
    {
        var one = With("\"caption_card\": \"x\"");
        Assert.AreEqual("x", one.CaptionCardForModel);
        Assert.AreEqual("карточка", one.SelectionCardForModel);

        var notes = Profile.Parse("""{"name": "channel_one", "selection_card": "Кто стример\r\nсловарик\r\n---\r\nзаметки"}""");
        Assert.AreEqual("Кто стример\nсловарик", notes.SelectionCardForModel);
        Assert.AreEqual(notes.SelectionCardForModel, notes.CaptionCardForModel); // no second card: the first one
    }

    [TestMethod]
    public void Ch3_ThreeKindsOfAnswer()
    {
        Assert.AreEqual(new Rect(1500, 700, 400, 300), With("\"camera\": [[1500, 700, 400, 300]]").Camera!.Places.Single());
        Assert.AreEqual(CameraKind.NoWindow, With("\"camera\": \"no_window\"").Camera!.Kind);
        Assert.AreEqual(CameraKind.None, With("\"camera\": \"no_camera\"").Camera!.Kind);
    }

    [TestMethod]
    public void Ch3_PlacesFitAnotherFrame()
    {
        Assert.AreEqual(new Rect(1000, 467, 267, 200), new Rect(1500, 700, 400, 300).On(1280, 720));
        var edge = new Rect(1, 1, 1919, 1079).On(853, 480);
        Assert.AreEqual((853, 480), (edge.X + edge.Width, edge.Y + edge.Height));
    }

    [TestMethod]
    public void Ch5_EveryPartIsFixedAtItsOwnMoment()
    {
        using var database = folder.OpenFilled();
        Channel.Set(database, With("\"donation_area\": [0, 0, 100, 50]"));
        Channel.FixForSpeech(database, TestFolder.Recording);

        // Between speech and the donation windows: language and area stay, the card and the camera are still taken.
        Channel.Set(database, Profile.Parse("""
            {"name": "channel_one", "selection_card": "новая", "language": "en", "donation_area": [5, 5, 10, 10], "camera": [[0, 0, 9, 9]]}
            """));
        var profile = Channel.Current(database, TestFolder.Recording);
        Assert.AreEqual(("ru", new Rect(0, 0, 100, 50), "новая"), (profile.Language, profile.DonationArea, profile.SelectionCard));

        // Between the selection and the layout: nothing changes any more, even when a step is repeated.
        Channel.FixForSelection(database, TestFolder.Recording);
        var fixedNow = Channel.Current(database, TestFolder.Recording).ToJson();
        Channel.Set(database, With("\"camera\": [[7, 7, 7, 7]], \"banners\": {\"face\": [[7, 7, 7, 7]]}, \"min_length\": 99, \"language\": \"de\""));
        Channel.FixForSpeech(database, TestFolder.Recording);
        Channel.FixForSelection(database, TestFolder.Recording);
        Assert.AreEqual(fixedNow, Channel.Current(database, TestFolder.Recording).ToJson());

        Channel.AddRecording(database, "Channel_One", "3000000003"); // the next recording takes the new profile
        Assert.AreEqual(99, Channel.Current(database, "3000000003").MinLength);
    }

    [TestMethod]
    public void Ch5_AnUnansweredCameraIsNotFixed()
    {
        using var database = folder.OpenFilled();
        Assert.ThrowsExactly<InvalidOperationException>(() => Channel.FixForSelection(database, TestFolder.Recording));
        Channel.Set(database, With("\"camera\": \"no_window\""));
        Channel.FixForSelection(database, TestFolder.Recording);
        Assert.AreEqual(CameraKind.NoWindow, Channel.Current(database, TestFolder.Recording).Camera!.Kind);
    }

    [TestMethod]
    public void AddingARecordingTwiceAddsItOnce()
    {
        using var database = folder.OpenFilled();
        Assert.IsFalse(Channel.AddRecording(database, "channel_one", TestFolder.Recording));
        Assert.AreEqual(1L, TestFolder.Count(database, "recordings"));
        Assert.AreEqual(6L, TestFolder.Count(database, "steps"));
        Assert.ThrowsExactly<RefusedException>(() => Channel.AddRecording(database, "nobody", "5"));
    }
}
