using System.Text;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Sources;
using ClipForge.Engine.Tests.Data;
using TwitchDownloaderCore.Models;

namespace ClipForge.Engine.Tests.Sources;

/// <summary>What is read from the answers of Twitch, and what may be asked. All answers are made up.</summary>
[TestClass]
public sealed class TwitchAnswerTests
{
    internal static string Stream(string id, string size, string? rate = "60.000", string? folder = null, int bandwidth = 6000000, string more = "") =>
        $"#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},CODECS=\"avc1.64002A,mp4a.40.2\"{(size == "" ? "" : $",RESOLUTION={size}")}"
        + $"{(rate is null ? "" : $",FRAME-RATE={rate}")},STABLE-VARIANT-ID=\"{id}\",IVS-NAME=\"{id}\"{more}\n"
        + $"https://video.invalid/abc/{folder ?? id}/index-dvr.m3u8\n";

    private static readonly string P1440 = Stream("1440p60", "2560x1440"), P1080 = Stream("1080p60", "1920x1080", folder: "chunked"),
        P1080Slow = Stream("1080p30", "1920x1080", "30.000"), P720 = Stream("720p60", "1280x720", "59.940"), P480 = Stream("480p30", "852x480", "30.000"),
        Audio = Stream("audio_only", "", null);

    /// <summary>The tool itself has to find the same quality by the name: its own code is asked.</summary>
    [TestMethod]
    [DynamicData(nameof(Playlists))]
    public void Src3_BestQualityWithAnExactName(string what, string[] streams, string? expected)
    {
        var playlist = "#EXTM3U\n" + string.Concat(streams);
        var best = Quality.Best(playlist.Split('\n'));
        Assert.AreEqual(expected, best?.Name, what);
        if (best is null)
            return;
        var found = VideoQualities.FromM3U8(M3U8.Parse(playlist)).GetQuality(best.Name)!;
        Assert.AreEqual((best.Name, best.Height), (found.Name, (int)found.Resolution.Height), what);
        Assert.AreEqual(best.Fps, (double)found.Framerate, 0.01, what);
    }

    public static IEnumerable<object?[]> Playlists =>
    [
        ["not above 1080p", new[] { P1440, P1080, P720, P480, Audio }, "1080p60"],
        ["more frames at the same height", new[] { P1080Slow, P1080 }, "1080p60"],
        ["30 frames when there is nothing better", new[] { P1080Slow, P480 }, "1080p30"],
        ["the order does not matter", new[] { P480, P720, P1080 }, "1080p60"],
        ["two of one name", new[] { P1080, Stream("1080p60", "1920x1080", folder: "other"), P720 }, "720p60"],
        ["a name the tool would make for another", new[] { P1080, Stream("chunked", "1920x1080"), P720 }, "720p60"],
        ["a folder of this name, and no height", new[] { P720, Stream("other", "", "30.000", folder: "720p60"), P480 }, "480p30"],
        ["the same height and no frame rate", new[] { P1080, Stream("other", "1920x1080", null), P720 }, "720p60"],
        ["the same height and nearly the same frame rate", new[] { P1080, Stream("other", "1920x1080", "50.100"), P720 }, "720p60"],
        ["the same height and another frame rate", new[] { P1080, Stream("other", "1920x1080", "50.000"), P720 }, "1080p60"],
        ["only key words", new[] { Stream("chunked", "1920x1080"), Audio }, null],
        ["only above 1080p", new[] { P1440 }, null],
        ["portrait", new[] { Stream("720p60", "720x1280", more: ",IVS-GROUPS=\"portrait\""), P480 }, "480p30"],
        ["no streams", Array.Empty<string>(), null],
    ];

    [TestMethod]
    public void Step8_SizeBeforeTheDownload()
    {
        var hour = new RecordingInfo(default, 3600, new Quality("1080p60", 1080, 60, 8_000_000));
        Assert.AreEqual(3_600_000_000, hour.Bytes);
        Assert.AreEqual((long)(2.6 * (1L << 30)), (hour with { Best = hour.Best! with { Bandwidth = 0 } }).Bytes);
    }

    [TestMethod]
    [DataRow("RECORDED", "#EXTM3U", null)]
    [DataRow("RECORDING", "#EXTM3U", "стрим ещё идёт, или запись не готова")]
    [DataRow("RECORDED", """[{"error":"Manifest is restricted","error_code":"vod_manifest_restricted"}]""", "запись только для подписчиков")]
    [DataRow("RECORDED", "unauthorized_entitlements", "запись только для подписчиков")]
    [DataRow(null, "unauthorized_entitlements", "запись только для подписчиков")] // the details failed, the refusal is still clear
    public void Src3_ClosedRecording(string? status, string playlist, string? gone)
    {
        var answer = DownloadTests.Answer(status: status ?? "", playlist: playlist, details: status is not null).Split('\n');
        if (gone is null)
            Assert.AreEqual(20, TwitchDownloader.Parse(answer).Seconds);
        else
        {
            var e = Assert.ThrowsExactly<RecordingGoneException>(() => TwitchDownloader.Parse(answer));
            Assert.AreEqual((gone, true), (e.Message, e.Sure));
        }
    }

    [TestMethod]
    public void Src3_DeletedRecordingOrAFailure() =>
        Assert.IsFalse(Assert.ThrowsExactly<RecordingGoneException>(() =>
            TwitchDownloader.Parse(["""{"data":{"video":null},"extensions":null}""", "null", ""])).Sure);

    /// <summary>Not a clear answer: an attempt, not "unavailable".</summary>
    [TestMethod]
    [DataRow("")]
    [DataRow("not json")]
    [DataRow("""{"data":null}""")]
    [DataRow("""{"data":{"video":{"status":null}}}""")]
    [DataRow("""{"data":{"video":{"status":"RECORDED","lengthSeconds":20,"createdAt":"2026-12-26T10:00:00Z"}}}""")] // no playlist
    [DataRow("{\"data\":{\"video\":{\"status\":\"RECORDED\",\"lengthSeconds\":0,\"createdAt\":\"2026-12-26T10:00:00Z\"}}}\nnull\n#EXTM3U")]
    [DataRow("{\"data\":{\"video\":")]
    [DataRow("{\"data\":{\"video\":null}}\n{\"data\":null}\n#EXTM3U")]
    [DataRow("{\"data\":{\"video\":null}}\n{\"data\":null}\n")]
    [DataRow("{\"data\":{\"video\":null}}\nnull\nsomething else")]
    [DataRow("{\"data\":{\"video\":null}}")]
    public void Src3_UnclearAnswer(string answer) =>
        Assert.ThrowsExactly<RefusedException>(() => TwitchDownloader.Parse(answer.Split('\n')));

    [TestMethod]
    [DataRow("Failed to redownload 1 parts, using stubs instead", 1)]
    [DataRow("The following parts could not be downloaded and will be missing from the finalized video: 5-muted.ts", 1)]
    [DataRow("Failed to emit part stubs: disk", 1)]
    [DataRow("Error while downloading 7.ts: x", 0)] // the second pass repairs it
    [DataRow("Error while downloading 7.ts: x|1 parts were missing or corrupt and will be redownloaded.|Successfully redownloaded missing parts", 0)]
    [DataRow("1 parts were missing or corrupt and will be redownloaded.|Error while downloading 7.ts: x|Successfully redownloaded missing parts", 1)]
    public void Src7_LostChunks(string log, int lost)
    {
        var notes = new DownloadNotes();
        foreach (var line in log.Split('|'))
            notes.Take(line);
        Assert.AreEqual(lost, notes.Lost);
    }

    [TestMethod]
    [DataRow(95, 95, 58, null)]
    [DataRow(105, 105, 62, null)]
    [DataRow(94.9, 100, 60, "длина 95 с")]
    [DataRow(105.1, 100, 60, "длина 105 с")]
    [DataRow(100, 94.9, 60, "длина картинки 95 с")]
    [DataRow(100, 100, 57.9, "кадров в секунду 57.9")]
    [DataRow(100, 100, 62.1, "кадров в секунду 62.1")]
    public void File3_LimitsOfTheCheck(double whole, double picture, double fps, string? wrong)
    {
        var problem = new VideoCheck(picture, whole, 1080, fps).Problem(100, new Quality("1080p60", 1080, 60, 0));
        if (wrong is null)
            Assert.IsNull(problem);
        else
            Assert.StartsWith(wrong + ",", problem!);
    }

    /// <summary>The limit itself and the look at the files have their tests in Processes.</summary>
    [TestMethod]
    public void Run3_DownloadsAreWatched()
    {
        using var folder = new TestFolder();
        var tool = new TwitchDownloader(folder.Data, null);
        var video = tool.Start("x", tool.VideoArguments("1", new Quality("1080p60", 1080, 60, 0), "video.part", "ffmpeg"));
        var chat = tool.Start("x", tool.ChatArguments("1", "chat.part"));
        var info = tool.Start("x", TwitchDownloader.InfoArguments("1"));
        foreach (var start in new[] { video, chat, info })
            Assert.AreEqual(new HangLimit(TimeSpan.FromMinutes(10)), start.Hang);
        CollectionAssert.AreEqual(new[] { folder.Data.Temp, "video.part" }, video.Growing.ToArray());
        CollectionAssert.AreEqual(new[] { folder.Data.Temp, "chat.part" }, chat.Growing.ToArray());
    }

    [TestMethod]
    [DataRow("Unhandled exception. System.Net.Http.HttpRequestException: x| ---> System.Net.Sockets.SocketException (11001): x", ": нет связи с Twitch")]
    [DataRow("Unhandled exception. System.Exception: Failed to finalize video. The download cache x", ": ffmpeg не собрал файл")]
    [DataRow("Unhandled exception. System.Exception: Too many parts are missing or corrupt (9/10), aborting.", ": не скачалось слишком много кусков")]
    [DataRow("Unhandled exception. System.Exception: Twitch kept limiting chat requests and x", ": Twitch ограничивает частоту запросов чата")]
    [DataRow("ERROR(S):|  Option 'x' is unknown.", ": программа не приняла параметры запуска")]
    [DataRow("Unhandled exception. System.NullReferenceException: x|   at System.Bait.BaitException()", ": System.NullReferenceException")]
    [DataRow("something x", "")]
    public void Src5_ReasonOfAFailure(string errors, string reason)
    {
        var trouble = new Trouble();
        foreach (var line in errors.Split('|'))
            trouble.Take(line);
        Assert.AreEqual(reason, trouble.ToString());
    }

    [TestMethod]
    public async Task Src4_OnlyThreeCommandsAreEverStarted()
    {
        CollectionAssert.AreEqual(new[] { "info", "videodownload", "chatdownload" }, TwitchDownloader.Commands.ToArray());
        using var folder = new TestFolder();
        FakeTwitchDownloader.Prepare(folder.Data);
        foreach (var other in new[] { "update", "cache", "clipdownload", "chatupdate", "INFO", "" })
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                new TwitchDownloader(folder.Data, null).RunAsync([other], null, null, default));
        Assert.IsEmpty(FakeTwitchDownloader.Started(folder.Data));
    }

    /// <summary>The program is known in one place only, and nothing there signs in.</summary>
    [TestMethod]
    public void Src4_SourcesOfTheEngineDoNotSignIn()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ClipForge.slnx")))
            root = root.Parent!;
        var sources = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\")).ToDictionary(f => Path.GetFileName(f)!, File.ReadAllText, StringComparer.Ordinal);
        Assert.IsGreaterThan(30, sources.Count);
        Assert.AreEqual("", string.Join(", ", sources.Where(s => s.Value.Contains("--oauth", StringComparison.OrdinalIgnoreCase)).Select(s => s.Key)));
        Assert.AreEqual("TwitchDownloader.cs", string.Join(", ", sources.Where(s => s.Value.Contains("\"twitch_downloader\"")).Select(s => s.Key)));
    }

    /// <summary>The original takes more than a viewer gets.</summary>
    [TestMethod]
    public async Task Src2_TheOriginalIsNotStarted()
    {
        using var folder = new TestFolder();
        FakeTwitchDownloader.Prepare(folder.Data, ("info", [new Act(DownloadTests.Answer())]));
        var program = Path.Combine(folder.Data.Root, "TwitchDownloaderCLI.exe");
        File.WriteAllText(program, "");
        File.WriteAllText(Path.Combine(folder.Data.Root, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { twitch_downloader = program }));
        var core = Path.Combine(folder.Data.Root, "TwitchDownloaderCore.dll");
        Task<SettingsException> Refused() =>
            Assert.ThrowsExactlyAsync<SettingsException>(() => new TwitchDownloader(folder.Data, null).AskAsync(TestFolder.Recording, default));
        Assert.AreEqual("рядом с программой twitch_downloader из settings.json нет TwitchDownloaderCore.dll", (await Refused()).Message);
        File.WriteAllBytes(core, [1, .. Encoding.Unicode.GetBytes("&include_unavailable=true"), 2]);
        Assert.Contains("нужна своя копия", (await Refused()).Message);
    }
}
