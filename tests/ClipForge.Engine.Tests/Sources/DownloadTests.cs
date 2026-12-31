using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Sources;
using ClipForge.Engine.Tests.Montage;
using ClipForge.Engine.Tests.Pipeline;

namespace ClipForge.Engine.Tests.Sources;

/// <summary>The steps "video" and "chat" in the real loop; the program is an imitation, ffprobe is real, the network is not asked.</summary>
[TestClass]
public sealed class DownloadTests : IDisposable
{
    private const string Bait = Imitation.Bait;
    private const string Message = $"[0:00:05] {Bait}: {Bait}\n";

    private static readonly string Drawn = Directory.CreateTempSubdirectory("clipforge-test-").FullName;
    private static readonly string Whole = Path.Combine(Drawn, "whole.mp4"), Cut = Path.Combine(Drawn, "cut.mp4"),
        Higher = Path.Combine(Drawn, "higher.mp4"), Slower = Path.Combine(Drawn, "slower.mp4"), SoundOnly = Path.Combine(Drawn, "sound.mp4"),
        Chat = Path.Combine(Drawn, "chat.txt"), Empty = Path.Combine(Drawn, "empty.txt");

    private const string Gone = "Twitch не отдал запись: удалена, закрыта или сбой";
    private const string NoAnswer = "{\"data\":{\"video\":null},\"extensions\":null}\nnull\n";

    private readonly Bench bench = new();

    private DataFolder Data => bench.Folder.Data;

    /// <summary>`info -f Raw` about a recording of 20 seconds that ended an hour before the clock of the tests.</summary>
    internal static string Answer(int seconds = 20, string created = "2026-12-26T10:59:40Z", string status = "RECORDED", string? playlist = null,
        bool details = true) =>
        (!details ? "{\"data\":{\"video\":null}}" : $$$"""{"data":{"video":{"title":"{{{Bait}}} vod_manifest_restricted","createdAt":"{{{created}}}","lengthSeconds":{{{seconds}}},"owner":{"login":"{{{Bait}}}"},"status":"{{{status}}}"} } }""")
        + "\n{\"data\":null}\n" + (playlist ?? "#EXTM3U\n" + TwitchAnswerTests.Stream("160p30", "284x160", "30.000", bandwidth: 300000));

    /// <summary>An exception as .NET prints it, with the request that failed in the stack.</summary>
    private static Act Refused(int code, string request) => new(Code: -532462766, Error:
        $"Unhandled exception. System.Net.Http.HttpRequestException: Response status code does not indicate success: {code} (Reason).\n"
        + "   at System.Net.Http.HttpResponseMessage.EnsureSuccessStatusCode()\n"
        + $"   at TwitchDownloaderCore.TwitchHelper.{request}(Int64 videoId, String {Bait}) in C:\\{Bait}\\TwitchHelper.cs:line 92\n");

    [ClassInitialize]
    public static async Task Draw(TestContext _)
    {
        await Make(Whole, "284x160", 30, 20, 20);
        await Make(Cut, "284x160", 30, 12, 12);
        await Make(Higher, "426x240", 30, 20, 20);
        await Make(Slower, "284x160", 25, 20, 20);
        await Make(SoundOnly, "284x160", 30, 12, 20);
        File.WriteAllText(Chat, Message);
        File.WriteAllText(Empty, "");

        static Task Make(string file, string size, int fps, int picture, int sound) =>
            DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-f", "lavfi", "-t", $"{picture}", "-i", $"testsrc2=size={size}:rate={fps}",
                "-f", "lavfi", "-t", $"{sound}", "-i", "sine", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", file], default);
    }

    [ClassCleanup]
    public static void Clean() => Directory.Delete(Drawn, recursive: true);

    public void Dispose() => bench.Dispose();

    private void Prepare(Act[] info, Act[] video, params Act[] chat) =>
        FakeTwitchDownloader.Prepare(Data, ("info", info), ("videodownload", video), ("chatdownload", chat.Length > 0 ? chat : [new Act(File: Chat)]));

    private async Task<(int Code, string Output)> RunAsync(CancellationToken cancel = default, HangLimit? probeHang = null)
    {
        using var output = new StringWriter();
        var code = await Commands.RunAsync(["run"], Data.Root, output, cancel, bench.Around with
        {
            Steps = [new VideoStep { ProbeHang = probeHang ?? HangLimit.Ffmpeg }, new ChatStep(), .. bench.Around.Steps.Skip(2)],
        });
        return (code, output.ToString());
    }

    private string Starts(string? command = null) =>
        string.Join(' ', FakeTwitchDownloader.Started(Data).Select(s => s[0]).Where(s => command is null || s == command));

    private int Count(string command) => FakeTwitchDownloader.Started(Data).Count(s => s[0] == command);

    private string Saved(string column) =>
        bench.Look(d => d.Connection.Scalar<object>($"SELECT {column} FROM recordings WHERE id = '{Bench.First}'"))?.ToString() ?? "NULL";

    private (StepState State, long Attempts, string? Reason) Step(StepName name) =>
        (bench.Step(name).State, bench.Step(name).Attempts, bench.Step(name).Reason);

    private void NothingIsLeft()
    {
        Assert.IsEmpty(Directory.GetFiles(Data.Recording(Bench.First)));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
    }

    /// <summary>SRC-3 of stage 3: a recording with a stream in the table is asked about once more after the download, before its file gets the name.</summary>
    [TestMethod]
    [DataRow("longer by 5 s", true)]
    [DataRow("longer by 6 s", false)]
    [DataRow("grew before", false)]
    [DataRow("live", false)]
    [DataRow("live before", false)]
    [DataRow("for subscribers", true)]
    [DataRow("no answer", true)]
    [DataRow("failure", true)]
    [DataRow("without a stream", true)]
    [DataRow("without a stream, live before", false)]
    public async Task Src3_TheSecondQuestionAfterTheDownload(string what, bool taken)
    {
        var (hasStream, before) = (!what.StartsWith("without"), what.EndsWith("live before"));
        await bench.FillAsync();
        if (hasStream)
            using (var database = bench.Folder.Open())
                database.Write(t => WatchedStream.Add(t, new(WatchedChannel.Read(database.Connection)[0].Id, "7", bench.Folder.Clock.Time, StreamState.Queued)
                {
                    RecordingId = Bench.First,
                    WaitSince = bench.Folder.Clock.Time,
                }));
        var second = what switch
        {
            "longer by 5 s" => new Act(Answer(25)),
            "for subscribers" => new Act(Answer(playlist: "vod_manifest_restricted")),
            "no answer" => new Act(NoAnswer),
            "failure" => new Act(Code: 1),
            "live" => new Act(Answer(status: "RECORDING")),
            _ => new Act(Answer(26)),
        };
        Prepare(before ? [new Act(Answer(status: "RECORDING"))] : [new Act(Answer(what == "grew before" ? 10 : 20)), second, new Act(Answer())], [new Act(File: Whole)]);
        var (_, output) = await RunAsync();
        Assert.AreEqual(taken, File.Exists(Data.Video(Bench.First)), output);
        Assert.AreEqual(before ? 0 : 1, Count("videodownload"));
        Assert.AreEqual(before ? "info" : "info videodownload" + (hasStream ? " info" : ""), string.Join(' ', Starts().Split(' ').TakeWhile(c => c != "chatdownload").Take(before ? 1 : hasStream ? 3 : 2)));
        if (taken)
        {
            Assert.AreEqual("20", Saved("length_s")); // what the file was compared with
            return;
        }

        NothingIsLeft();
        Assert.AreEqual(hasStream ? (StepState.Queued, 0L, null) : (StepState.Unavailable, 0L, "стрим ещё идёт, или запись не готова"), Step(StepName.Video));
        if (hasStream)
            Assert.AreEqual((StreamState.WaitsForRecording, before ? 0 : 1), bench.Look(d => WatchedStream.Read(d.Connection)).Single() is var row ? (row.State, row.Rejected) : default);
    }

    [TestMethod]
    public async Task Src1_VideoAndChatAreDownloaded()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())],
            [new Act($"[STATUS] - Downloading 0% [2/4]\r[STATUS] - Downloading 9% [2/4]\n[VERBOSE] - Received 403: Forbidden when trying to unmute 5-muted.ts. {Bait}\n"
                + $"[VERBOSE] - Received 403: Forbidden when trying to unmute 6.ts. Disabling TryUnmute.\n[INFO] - {Bait} https://video.invalid/?token={Bait}\n",
                Error: Bait, File: Whole)],
            new Act($"[VERBOSE] - Exception '{Bait}'\n", Error: Bait, File: Chat));
        var (code, output) = await RunAsync();
        Assert.AreEqual(0, code, output);
        Assert.AreEqual("info videodownload info chatdownload", Starts());
        CollectionAssert.AreEqual(File.ReadAllBytes(Whole), File.ReadAllBytes(Data.Video(Bench.First)));
        Assert.AreEqual(Message, File.ReadAllText(Data.Chat(Bench.First)));
        Assert.AreEqual("2026-12-26T10:59:40.000Z 20 3600 1 yes", $"{Saved("stream_started_at")} {Saved("length_s")} {Saved("download_age_s")} {Saved("silent_chunks")} {Saved("chat")}");
        Assert.AreEqual((Data.Relative(Data.Video(Bench.First)), Data.Relative(Data.Chat(Bench.First))), (Saved("video_path"), Saved("chat_path")));
        Assert.AreNotEqual("NULL", Saved("downloaded_at"));

        // SRC-4: the whole line, nothing more
        var started = FakeTwitchDownloader.Started(Data);
        CollectionAssert.AreEqual(new[] { "info", "-u", Bench.First, "-f", "Raw", "--banner", "false", "--log-level", "None" }, started[0]);
        CollectionAssert.AreEqual(new[]
        {
            "videodownload", "-u", Bench.First, "-o", ReadyFile.Part(Data.Video(Bench.First)), "-q", "160p30", "-t", "1", "--collision", "Overwrite", "--temp-path",
            Data.Temp, "--ffmpeg-path", FakeTwitchDownloader.Program, "--banner", "false", "--log-level", "Status,Info,Warning,Error,Verbose",
        }, started[1]);
        CollectionAssert.AreEqual(new[]
        {
            "chatdownload", "-u", Bench.First, "-o", ReadyFile.Part(Data.Chat(Bench.First)), "-t", "1", "--timestamp-format", "Relative", "--collision", "Overwrite",
            "--temp-path", Data.Temp, "--banner", "false", "--log-level", "Status,Info,Warning,Error,Verbose",
        }, started[3]);

        // LOG-2
        var logs = string.Concat(Directory.GetFiles(Data.Logs).Select(File.ReadAllText));
        Assert.Contains("refused with sound 1", logs);
        Assert.DoesNotContain(Bait, logs + output + (await bench.DoAsync("status")).Output);
        Assert.DoesNotContain("video.invalid", logs);
    }

    /// <summary>The baits are where a failure could carry them out.</summary>
    [TestMethod]
    public async Task Log2_NoBaitAfterFailures()
    {
        await bench.FillAsync();
        Prepare([new Act($"{{\"data\": {Bait}"), new Act(Bait, $"Unhandled exception. {Bait}: 503 (Service Unavailable)", 1), new Act(Answer())],
            [new Act($"[ERROR] - {Bait}\n[ERROR] - Failed to finalize video (code -22), retrying in 5 seconds...\n",
                $"Unhandled exception. System.IO.IOException: {Bait} https://video.invalid/{Bait}\n ---> System.InvalidOperationException: {Bait}\n   at {Bait}Exception", 1)]);
        var (code, output) = await RunAsync();
        Assert.AreEqual(1, code);
        Assert.AreEqual((StepState.Failed, 3L, "TwitchDownloader (videodownload): программа закончилась с кодом 1: System.IO.IOException, System.InvalidOperationException"),
            Step(StepName.Video));
        var logs = string.Concat(Directory.GetFiles(Data.Logs).Select(File.ReadAllText));
        Assert.Contains("Twitch ответил кодом 503", logs);
        Assert.Contains("errors 2, warnings 0, second pass no, stubs 0, given up 0, refused with sound 0, ffmpeg code -22", logs); // although it failed
        Assert.DoesNotContain(Bait, logs + output + (await bench.DoAsync("status")).Output);
        Assert.DoesNotContain("video.invalid", logs + output);
    }

    [TestMethod]
    [DataRow("cut", "длина 12 с, а у записи 20 с")]
    [DataRow("sound", "длина картинки 12 с, а у записи 20 с")]
    [DataRow("higher", "высота 240, а заказана 160")]
    [DataRow("slower", "кадров в секунду 25, а заказано 30")]
    [DataRow("chat", "не читается как видео")]
    public async Task File3_WrongVideoIsAFailedAttempt(string file, string wrong)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Path.Combine(Drawn, file == "chat" ? "chat.txt" : $"{file}.mp4"))]);
        Assert.AreEqual(1, (await RunAsync()).Code);
        Assert.AreEqual((StepState.Failed, 3L, $"video.mp4: {wrong}"), Step(StepName.Video));
        Assert.AreEqual((3, 3), (Count("info"), Count("videodownload"))); // SRC-3: asked before every attempt
        Assert.AreEqual("NULL", Saved("length_s")); // FILE-2: only of a video that passed
        NothingIsLeft();
    }

    /// <summary>The recording disappears during the download: the length is known from before it.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task File3_VideoOfARecordingGoneMeanwhileIsCompared(bool cut)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer()), new Act(NoAnswer)], [new Act(File: cut ? Cut : Whole)]);
        Assert.AreEqual(cut ? 3 : 0, (await RunAsync()).Code);
        Assert.AreEqual(1, Count("videodownload"));
        if (cut)
        {
            Assert.AreEqual((StepState.Unavailable, 1L, $"{Gone}; можно повторить"), Step(StepName.Video));
            NothingIsLeft();
        }
        else
        {
            Assert.IsTrue(File.Exists(Data.Video(Bench.First)));
            Assert.AreEqual(("none", 0, 4), (bench.Row().Chat, Count("chatdownload"), Count("info"))); // SRC-6: after three attempts
            Assert.AreEqual(TimeSpan.FromMinutes(11), bench.Waited);
        }
    }

    [TestMethod]
    public async Task Src5_BreakInTheMiddleIsRepeated()
    {
        await bench.FillAsync();
        Prepare([new Act(Error: "no network", Code: 1), new Act(Answer())],
            [new Act(File: Whole, Share: 0.5, Code: 1), new Act(File: Whole)]);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual("info info videodownload info videodownload info chatdownload", Starts());
        CollectionAssert.AreEqual(File.ReadAllBytes(Whole), File.ReadAllBytes(Data.Video(Bench.First)));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
        Assert.AreEqual(TimeSpan.FromMinutes(11), bench.Waited);
    }

    /// <summary>The code is 0, but the file has a hole.</summary>
    [TestMethod]
    public async Task Src7_StubsAreAFailedAttempt()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act("[WARNING] - Failed to redownload 1 parts, using stubs instead\n", File: Whole), new Act(File: Whole)]);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual((2, "0"), (Count("videodownload"), Saved("silent_chunks")));
    }

    /// <summary>Of an old recording the tool does not ask for the sound: a zero would be a lie.</summary>
    [TestMethod]
    public async Task Src7_OldRecordingHasNoCountOfMutedChunks()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer(created: "2026-12-20T00:00:00Z"))], [new Act(File: Whole)]);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual("NULL", Saved("silent_chunks"));
    }

    [TestMethod]
    [DataRow(403, "GetVideoPlaylist", true)]
    [DataRow(404, "GetVideoPlaylist", true)]
    [DataRow(429, "GetVideoPlaylist", false)]
    [DataRow(503, "GetVideoPlaylist", false)]
    [DataRow(403, "GetVideoInfo", false)]
    [DataRow(404, "GetVideoToken", false)]
    [DataRow(403, "GetVideoChapters", false)]
    public async Task Src3_RefusalIsNotAFailureOfTheServer(int http, string request, bool gone)
    {
        await bench.FillAsync();
        Prepare([Refused(http, request)], []);
        Assert.AreEqual(gone ? 3 : 1, (await RunAsync()).Code);
        Assert.AreEqual((gone ? StepState.Unavailable : StepState.Failed, gone ? 0L : 3L), (Step(StepName.Video).State, Step(StepName.Video).Attempts));
        Assert.AreEqual(gone ? $"{Gone}; можно повторить" : $"TwitchDownloader (info): программа закончилась с кодом -532462766: Twitch ответил кодом {http}",
            Step(StepName.Video).Reason);
        Assert.AreEqual(gone ? 1 : 3, Count("info"));
    }

    /// <summary>No details, but the playlist is there: one request failed, the recording is not gone.</summary>
    [TestMethod]
    public async Task Src3_NoDetailsButAPlaylistIsAFailedAttempt()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer(details: false)), new Act(Answer())], [new Act(File: Whole)]);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual("info info videodownload info chatdownload", Starts());
    }

    /// <summary>SRC-6: one answer that may be a failure does not cost the recording its chat.</summary>
    [TestMethod]
    [DataRow("nothing")]
    [DataRow("no details")]
    [DataRow("playlist refused")]
    [DataRow("details refused")]
    public async Task Src3_ChatIsAskedAgainAfterAnUnclearAnswer(string what)
    {
        await bench.FillAsync();
        var answer = what switch
        {
            "nothing" => new Act(NoAnswer),
            "no details" => new Act(Answer(details: false)),
            "playlist refused" => Refused(404, "GetVideoPlaylist"),
            _ => Refused(403, "GetVideoInfo"),
        };
        Prepare([new Act(Answer()), answer, answer, new Act(Answer())], [new Act(File: Whole)]);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual(("yes", 4, 1), (bench.Row().Chat, Count("info"), Count("chatdownload")));
        Assert.AreEqual(TimeSpan.FromMinutes(11), bench.Waited);
    }

    /// <summary>A clear answer: asking again is of no use.</summary>
    [TestMethod]
    public async Task Src6_ClosedRecordingHasNoChatAtOnce()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer()), new Act(Answer(playlist: "vod_manifest_restricted"))], [new Act(File: Whole)]);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual(("none", 2, 0), (bench.Row().Chat, Count("info"), Count("chatdownload")));
    }

    /// <summary>The video is there, then settings.json goes wrong before the attempt after so many ordinary failures.</summary>
    [TestMethod]
    [DataRow(0, "path", "путь twitch_downloader из settings.json не найден")]
    [DataRow(1, "path", "путь twitch_downloader из settings.json не найден")]
    [DataRow(2, "path", "путь twitch_downloader из settings.json не найден")]
    [DataRow(2, "name only", "нужен полный путь к twitch_downloader в settings.json")]
    [DataRow(2, "no path", "в settings.json нет пути twitch_downloader")]
    [DataRow(2, "no core", "рядом с программой twitch_downloader из settings.json нет TwitchDownloaderCore.dll")]
    [DataRow(2, "core is held", "TwitchDownloaderCore.dll рядом с программой twitch_downloader из settings.json не читается")]
    [DataRow(2, "the original", "путь twitch_downloader в settings.json ведёт к чужому TwitchDownloader, а нужна своя копия")]
    [DataRow(2, "not a program", "не удалось запустить программу по пути twitch_downloader из settings.json")]
    [DataRow(2, "no settings", "settings.json нет или он не читается")]
    [DataRow(2, "broken settings", "settings.json нет или он не читается")]
    [DataRow(2, "closed settings", "settings.json нет или он не читается")]
    public async Task Src6_AWrongSettingDoesNotCostTheChat(int failures, string what, string reason)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        using var stop = new CancellationTokenSource();
        bench.Behaviors[StepName.Chat] = (_, start, cancel) =>
        {
            if (start > failures)
                stop.Cancel();
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult<StepResult?>(new StepResult.Failed("обрыв"));
        };
        using (var output = new StringWriter())
            Assert.AreEqual(4, await Commands.RunAsync(["run"], Data.Root, output, stop.Token,
                bench.Around with { Steps = [new VideoStep(), .. bench.Around.Steps.Skip(1)] }));
        Assert.AreEqual((StepState.Queued, (long)failures), (Step(StepName.Chat).State, Step(StepName.Chat).Attempts));

        var settings = Path.Combine(Data.Root, "settings.json");
        var program = Path.Combine(Data.Root, "TwitchDownloaderCLI.exe");
        var core = Path.Combine(Data.Root, "TwitchDownloaderCore.dll");
        File.WriteAllText(program, "");
        if (what != "no core")
            File.WriteAllText(core, "&include_unavailable=true", what == "the original" ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8);
        FakeTwitchDownloader.Settings(Data, "twitch_downloader", what switch
        {
            "path" => Path.Combine(Data.Root, "none.exe"),
            "name only" => "TwitchDownloaderCLI.exe",
            "no path" => null,
            _ => program,
        });
        if (what.EndsWith("settings"))
            File.Delete(settings);
        if (what == "broken settings")
            File.WriteAllText(settings, $"{{{Bait}");
        if (what == "closed settings")
            Directory.CreateDirectory(settings); // refuses to be read as a file without rights does
        using (what == "core is held" ? new FileStream(core, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            Assert.AreEqual(1, (await RunAsync()).Code);
        Assert.AreEqual((StepState.Failed, failures + 1L, reason), Step(StepName.Chat));
        Assert.AreEqual(("NULL", 0), (Saved("chat"), bench.Count(StepName.Selection)));
        Assert.Contains(reason, (await bench.DoAsync("status")).Output);

        // The cause is in the log, without its text (LOG-2).
        var logs = string.Concat(Directory.GetFiles(Data.Logs).Select(File.ReadAllText));
        Assert.Contains("the step: SettingsException", logs);
        if (what == "not a program")
            Assert.Contains("the step: Win32Exception", logs);
        Assert.DoesNotContain(Bait, logs);
        Assert.DoesNotContain(Data.Root, logs);

        if (what == "closed settings")
            Directory.Delete(settings);
        FakeTwitchDownloader.Settings(Data);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual(("yes", 1, 1), (Saved("chat"), Count("videodownload"), bench.Count(StepName.Selection)));
    }

    [TestMethod]
    [DataRow("twitch_downloader")]
    [DataRow("ffmpeg")]
    [DataRow("ffprobe")]
    public async Task Src4_WrongPathIsAnErrorBeforeAnythingIsStarted(string name)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        foreach (var path in new[] { null, name, Path.Combine(Data.Root, "none.exe"), Data.Root })
        {
            FakeTwitchDownloader.Settings(Data, name, path);
            Assert.AreEqual(1, (await RunAsync()).Code);
            Assert.AreEqual((StepState.Failed, 1L), (Step(StepName.Video).State, Step(StepName.Video).Attempts));
            Assert.AreEqual(path is null ? $"в settings.json нет пути {name}"
                : path == name ? $"нужен полный путь к {name} в settings.json" : $"путь {name} из settings.json не найден", Step(StepName.Video).Reason);
            Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        }

        Assert.IsEmpty(FakeTwitchDownloader.Started(Data));
    }

    /// <summary>The video is not downloaded again because of a program of ours.</summary>
    [TestMethod]
    [DataRow(true, "ffprobe завис на проверке видео и закрыт")]
    [DataRow(false, "не удалось запустить программу по пути ffprobe из settings.json")]
    public async Task Run3_FfprobeThatDoesNotWorkIsAnErrorAtOnce(bool hangs, string reason)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        FakeTwitchDownloader.Settings(Data, "ffprobe", hangs ? FakeTwitchDownloader.Program : Chat);
        Assert.AreEqual(1, (await RunAsync(probeHang: new HangLimit(TimeSpan.FromSeconds(2)))).Code);
        Assert.AreEqual((StepState.Failed, 1L, reason), Step(StepName.Video));
        Assert.AreEqual(1, Count("videodownload"));
    }

    /// <summary>settings.json goes wrong during the download: the video stays, only the chat waits for `retry`.</summary>
    [TestMethod]
    public async Task Src4_SettingsBrokenMeanwhileDoNotCostTheVideo()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole, Breaks: true)]);
        Assert.AreEqual(1, (await RunAsync()).Code);
        Assert.AreEqual((StepState.Done, StepState.Failed), (Step(StepName.Video).State, Step(StepName.Chat).State));

        FakeTwitchDownloader.Settings(Data);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual((1, "yes"), (Count("videodownload"), Saved("chat")));
    }

    /// <summary>Here the check is outside the step "video" itself: the kind of the exception decides.</summary>
    [TestMethod]
    public async Task Step3_FfprobeThatDoesNotStartOnAStrangersVideoIsAnErrorAtOnce()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        FakeTwitchDownloader.Settings(Data, "ffprobe", Chat);
        Directory.CreateDirectory(Data.Recording(Bench.First));
        File.Copy(Whole, Data.Video(Bench.First));
        Assert.AreEqual(1, (await RunAsync()).Code);
        Assert.AreEqual((StepState.Failed, 1L, "не удалось запустить программу по пути ffprobe из settings.json"), Step(StepName.Video));
        Assert.IsTrue(File.Exists(Data.Video(Bench.First)));
        Assert.IsEmpty(FakeTwitchDownloader.Started(Data));
    }

    [TestMethod]
    public async Task Src4_NoExactNameIsAnErrorWithoutADownload()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer(playlist: "#EXTM3U\n" + TwitchAnswerTests.Stream("chunked", "1920x1080")))], []);
        Assert.AreEqual(1, (await RunAsync()).Code);
        Assert.AreEqual((StepState.Failed, 1L), (Step(StepName.Video).State, Step(StepName.Video).Attempts));
        Assert.AreEqual("info", Starts());
    }

    [TestMethod]
    public async Task Step8_NoRoomForThisRecording()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer(seconds: 36000, playlist: "#EXTM3U\n" + TwitchAnswerTests.Stream("1080p60", "1920x1080", bandwidth: 8_000_000)))], []);
        bench.Free = () => 80 * Bench.GiB; // the recording takes 33.5: twice that and 20 more is 87
        using var stop = new CancellationTokenSource();
        bench.OnWait = stop.Cancel;
        Assert.AreEqual(4, (await RunAsync(stop.Token)).Code);
        Assert.AreEqual((StepState.WaitsForSpace, 0L, "свободно 80 ГиБ, нужно 87.1 ГиБ"), Step(StepName.Video));
        Assert.AreEqual("info", Starts());
    }

    [TestMethod]
    [DataRow("videodownload")]
    [DataRow("chatdownload")]
    public async Task Cmd5_StopInTheMiddleOfADownload(string command)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole, Hang: command == "videodownload")], new Act(File: Chat, Hang: true));
        using var stop = new CancellationTokenSource();
        var run = RunAsync(stop.Token);
        var part = ReadyFile.Part(command == "videodownload" ? Data.Video(Bench.First) : Data.Chat(Bench.First));
        await Processes.FakeStep.Until(() => run.IsCompleted || File.Exists(part), "the download has not begun");
        await stop.CancelAsync();
        Assert.AreEqual(4, (await run).Code);
        var step = Step(command == "videodownload" ? StepName.Video : StepName.Chat);
        Assert.AreEqual((StepState.Queued, 0L), (step.State, step.Attempts));
        Assert.IsFalse(File.Exists(part)); // the program is closed, or its file could not be deleted
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
    }

    [TestMethod]
    public async Task Src6_EmptyChatIsNotAnError()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)], new Act(File: Empty));
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual(("empty", 1), (bench.Row().Chat, Count("chatdownload")));
        Assert.Contains("чат пуст", (await bench.DoAsync("status")).Output);
    }

    [TestMethod]
    public async Task File3_WhatIsNotAChatIsAFailedAttempt()
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)], new Act(File: Slower), new Act(File: Chat));
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual(("yes", 2), (bench.Row().Chat, Count("chatdownload")));
    }

    /// <summary>FILE-2: after a return to a copy of the base. A whole file is not downloaded again.</summary>
    [TestMethod]
    [DataRow("whole", "20 NULL NULL", 0)]
    [DataRow("cut", "20 3600 0", 1)]
    [DataRow("higher", "20 3600 0", 1)]
    public async Task File2_StrangersFiles(string video, string saved, int downloads)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        Directory.CreateDirectory(Data.Recording(Bench.First));
        File.Copy(Path.Combine(Drawn, $"{video}.mp4"), Data.Video(Bench.First));
        File.Copy(downloads == 0 ? Chat : Empty, Data.Chat(Bench.First));
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual((downloads, downloads), (Count("videodownload"), Count("chatdownload")));
        Assert.AreEqual(saved, $"{Saved("length_s")} {Saved("download_age_s")} {Saved("silent_chunks")}");
        Assert.AreEqual((downloads == 0, "yes"), (Saved("downloaded_at") == "NULL", bench.Row().Chat));
        var aside = Directory.GetFiles(Data.Recording(Bench.First), "*.unknown-*");
        Assert.HasCount(2 * downloads, aside);
        if (downloads > 0)
            CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(Drawn, $"{video}.mp4")), File.ReadAllBytes(aside.Single(f => f.Contains("video"))));
    }

    [TestMethod]
    public async Task File2_StrangersVideoOfAGoneRecordingStays()
    {
        await bench.FillAsync();
        Prepare([new Act(NoAnswer)], []);
        Directory.CreateDirectory(Data.Recording(Bench.First));
        File.Copy(Whole, Data.Video(Bench.First));
        Assert.AreEqual(3, (await RunAsync()).Code);
        Assert.AreEqual((StepState.Unavailable, 0L, $"{Gone}; можно повторить"), Step(StepName.Video));
        CollectionAssert.AreEqual(new[] { Data.Video(Bench.First) }, Directory.GetFiles(Data.Recording(Bench.First)));
    }

    /// <summary>A crash between the rename and the mark, and Twitch has nothing any more: what was checked and is here is taken.</summary>
    [TestMethod]
    [DataRow(StepName.Video, true)]
    [DataRow(StepName.Video, false)]
    [DataRow(StepName.Chat, true)]
    public async Task File2_OwnFileWithoutTheMarkIsTaken(StepName name, bool whole)
    {
        await bench.FillAsync();
        Prepare(name == StepName.Video ? [new Act(Answer()), new Act(NoAnswer)] : [new Act(Answer()), new Act(Answer()), new Act(NoAnswer)], [new Act(File: Whole)]);
        using var stop = new CancellationTokenSource();
        bench.OnWait = stop.Cancel; // the pause after the attempt; what is remembered in memory is gone with this `run`
        IStep[] steps = [new VideoStep(), new ChatStep()];
        using (var output = new StringWriter())
            Assert.AreEqual(4, await Commands.RunAsync(["run"], Data.Root, output, stop.Token, bench.Around with
            {
                Steps = [.. steps.Select(s => s.Name == name ? new WithoutMark(s) : s), .. bench.Around.Steps.Skip(2)],
            }), output.ToString());
        bench.OnWait = null;
        Assert.AreEqual(StepState.Queued, Step(name).State);
        Assert.IsTrue(File.Exists(name == StepName.Video ? Data.Video(Bench.First) : Data.Chat(Bench.First)));
        if (!whole)
            File.Copy(Cut, Data.Video(Bench.First), overwrite: true);

        Assert.AreEqual(whole ? 0 : 3, (await RunAsync()).Code);
        Assert.AreEqual(whole ? StepState.Done : StepState.Unavailable, Step(name).State);
        Assert.AreEqual((1, name == StepName.Video ? 0 : 1), (Count("videodownload"), Count("chatdownload")));
        Assert.AreEqual("2026-12-26T10:59:40.000Z 20 3600 0", $"{Saved("stream_started_at")} {Saved("length_s")} {Saved("download_age_s")} {Saved("silent_chunks")}");
        Assert.AreNotEqual("NULL", Saved("downloaded_at"));
        if (name == StepName.Chat)
            Assert.AreEqual("yes", Saved("chat"));
    }

    /// <summary>A crash after the rename on the third attempt: the file is looked at once more, nothing is downloaded a fourth time.</summary>
    [TestMethod]
    [DataRow(StepName.Chat, "chat.txt", "Done yes")]
    [DataRow(StepName.Chat, "empty.txt", "Done empty")]
    [DataRow(StepName.Chat, "slower.mp4", "Done none")]
    [DataRow(StepName.Video, "whole.mp4", "Done yes")]
    [DataRow(StepName.Video, "higher.mp4", "Failed NULL")]
    public async Task File2_OwnFileOfTheLastAttemptIsLookedAt(StepName name, string file, string ends)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        PutOwn(name, file, "state = 'Running', attempts = 3");
        bench.Free = () => bench.Waited < TimeSpan.FromMinutes(3) ? Bench.GiB : 1000 * Bench.GiB; // the wait writes a reason of its own
        await RunAsync();
        Assert.AreEqual(ends, $"{Step(name).State} {Saved("chat")}");
        Assert.AreEqual(0, Count(name == StepName.Video ? "videodownload" : "chatdownload"));
        if (ends == "Failed NULL")
            Assert.AreEqual("video.mp4: высота 240, а заказана 160; попытки кончились", Step(name).Reason);
    }

    /// <summary>The same when only the mark failed, not the program; a mark that always fails is not tried for ever.</summary>
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(StepName.Chat, false, "Done yes")]
    [DataRow(StepName.Chat, true, "Done none")]
    [DataRow(StepName.Video, false, "Done yes")]
    [DataRow(StepName.Video, true, "Failed NULL")]
    public async Task File2_TheMarkFailsOnTheLastAttempt(StepName name, bool always, string ends)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        Change($"UPDATE steps SET attempts = 2 WHERE name = '{name}'");
        IStep[] steps = [new VideoStep(), new ChatStep()];
        await Commands.RunAsync(["run"], Data.Root, TextWriter.Null, default, bench.Around with
        {
            Steps = [.. steps.Select(s => s.Name == name ? new WithoutMark(s, always: always) : s), .. bench.Around.Steps.Skip(2)],
        });
        Assert.AreEqual(ends, $"{Step(name).State} {Saved("chat")}");
        Assert.AreEqual(1, Count(name == StepName.Video ? "videodownload" : "chatdownload"));
    }

    /// <summary>An own video that was rejected must not pass later by the length of another download.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task File2_RejectedOwnVideoIsNotTakenLater(bool brokenBeforeTheRename)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: brokenBeforeTheRename ? Whole : Cut), new Act(File: Whole)]);
        PutOwn(StepName.Video, "higher.mp4", "attempts = 1");
        using var stop = new CancellationTokenSource();
        bench.OnWait = stop.Cancel; // after one attempt
        IStep video = new VideoStep();
        Assert.AreEqual(4, await Commands.RunAsync(["run"], Data.Root, TextWriter.Null, stop.Token, bench.Around with
        {
            Steps = [brokenBeforeTheRename ? new WithoutMark(video, beforeTheRename: true) : video, .. bench.Around.Steps.Skip(1)],
        }));
        bench.OnWait = null;
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual(2, Count("videodownload"));
        CollectionAssert.AreEqual(File.ReadAllBytes(Whole), File.ReadAllBytes(Data.Video(Bench.First)));
    }

    /// <summary>
    /// The new video does not get its place and Twitch has nothing any more: the rejected one, whole in both cases, is still here,
    /// and it is not taken by the length of the new one.
    /// </summary>
    [TestMethod]
    [DataRow("whole.mp4", "20", "put aside", StepState.Done)]
    [DataRow("whole.mp4", "20", "save", StepState.Unavailable)]
    [DataRow("whole.mp4", "20", "flush", StepState.Unavailable)]
    [DataRow("whole.mp4", "20", "rename", StepState.Unavailable)]
    [DataRow("higher.mp4", "NULL", "put aside", StepState.Unavailable)]
    [DataRow("higher.mp4", "NULL", "save", StepState.Unavailable)]
    [DataRow("higher.mp4", "NULL", "flush", StepState.Unavailable)]
    [DataRow("higher.mp4", "NULL", "rename", StepState.Unavailable)]
    public async Task File2_RejectedOwnVideoIsNotLost(string file, string length, string fails, StepState ends)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        PutOwn(StepName.Video, file, "attempts = 1");
        Change($"UPDATE recordings SET length_s = {length}");
        if (fails == "save")
            Change("CREATE TRIGGER broken BEFORE UPDATE OF length_s ON recordings BEGIN SELECT RAISE(ABORT, 'x'); END");
        var (video, part) = (Data.Video(Bench.First), ReadyFile.Part(Data.Video(Bench.First)));
        // Another program holds the ready file during the check, so ffprobe cannot read it; and then whatever has to be renamed.
        FileStream? held = new(video, FileMode.Open, FileAccess.Read, FileShare.None);
        using var stop = new CancellationTokenSource();
        bench.OnWait = stop.Cancel; // after one attempt
        try
        {
            Assert.AreEqual(4, await Commands.RunAsync(["run"], Data.Root, TextWriter.Null, stop.Token, bench.Around with
            {
                Steps = [new Between(new VideoStep(), before: () =>
                {
                    if (fails != "put aside")
                        held.Dispose();
                }, after: () =>
                {
                    if (fails is "flush" or "rename")
                        held = new(part, FileMode.Open, FileAccess.Read, fails == "flush" ? FileShare.Read : FileShare.ReadWrite);
                }), .. bench.Around.Steps.Skip(1)],
            }));
        }
        finally
        {
            held.Dispose();
        }

        bench.OnWait = null;
        Assert.AreEqual((StepState.Queued, 2L, 1), (Step(StepName.Video).State, Step(StepName.Video).Attempts, Count("videodownload")));
        Assert.AreEqual(fails is "flush" or "rename" ? "20" : length, Saved("length_s"));
        if (fails == "save")
            Change("DROP TRIGGER broken");

        Prepare([new Act(NoAnswer)], []);
        await RunAsync();
        Assert.AreEqual(ends, Step(StepName.Video).State);
        var left = Directory.GetFiles(Data.Recording(Bench.First), "video*").Single();
        CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(Drawn, file)), File.ReadAllBytes(left));
        Assert.AreEqual(fails == "put aside", left == video);
        if (left != video)
            Assert.Contains($"файлов, которых база не знает: 1; программа их не меняет и не удаляет{Environment.NewLine}  {Data.Relative(left)}",
                (await bench.DoAsync("status")).Output);
    }

    /// <summary>The saved length alone is enough only for an own video; without it an own video is checked as a stranger's.</summary>
    [TestMethod]
    [DataRow(false, 20, "higher.mp4", 1)]
    [DataRow(true, null, "whole.mp4", 0)]
    [DataRow(true, null, "higher.mp4", 1)]
    public async Task File2_WhenTheLengthAloneIsNotEnough(bool own, int? length, string file, int downloads)
    {
        await bench.FillAsync();
        Prepare([new Act(Answer())], [new Act(File: Whole)]);
        PutOwn(StepName.Video, file, $"begun = {(own ? 1 : 0)}");
        Change($"UPDATE recordings SET length_s = {length?.ToString() ?? "NULL"}");
        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.AreEqual((downloads, downloads), (Count("videodownload"), Directory.GetFiles(Data.Recording(Bench.First), "*.unknown-*").Length));
        Assert.AreEqual(downloads == 0 ? "20 NULL NULL" : "20 3600 0", $"{Saved("length_s")} {Saved("download_age_s")} {Saved("silent_chunks")}");
    }

    private void Change(string sql)
    {
        using var database = bench.Folder.Open();
        database.Write(_ => database.Connection.Execute(sql));
    }

    /// <summary>A file under the ready name of a step that has begun here.</summary>
    private void PutOwn(StepName name, string file, string set)
    {
        Directory.CreateDirectory(Data.Recording(Bench.First));
        File.Copy(Path.Combine(Drawn, file), name == StepName.Video ? Data.Video(Bench.First) : Data.Chat(Bench.First));
        Change($"UPDATE steps SET begun = 1 WHERE name = '{name}'");
        Change($"UPDATE steps SET {set} WHERE name = '{name}'");
    }

    /// <summary>Everything as the step does it, but the mark in the base fails, or the work breaks off before the rename.</summary>
    private sealed class WithoutMark(IStep step, bool beforeTheRename = false, bool always = false) : IStep
    {
        public StepName Name => step.Name;
        public bool TakesWholeFiles => step.TakesWholeFiles;
        public IReadOnlyList<StepFile> Files(StepJob job) => step.Files(job);

        public void SaveTaken(Microsoft.Data.Sqlite.SqliteTransaction transaction, StepJob job)
        {
            if (always)
                throw new InvalidOperationException();
            step.SaveTaken(transaction, job);
        }

        public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
            await step.RunAsync(job, cancel) is StepResult.Done && !beforeTheRename ? new StepResult.Done(_ => throw new InvalidOperationException()) : throw new InvalidOperationException();
    }

    /// <summary>The step as it is, with something happening right before and right after its work.</summary>
    private sealed class Between(IStep step, Action before, Action after) : IStep
    {
        public StepName Name => step.Name;
        public bool TakesWholeFiles => step.TakesWholeFiles;
        public IReadOnlyList<StepFile> Files(StepJob job) => step.Files(job);
        public void SaveTaken(Microsoft.Data.Sqlite.SqliteTransaction transaction, StepJob job) => step.SaveTaken(transaction, job);

        public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
        {
            before();
            var result = await step.RunAsync(job, cancel);
            after();
            return result;
        }
    }

    /// <summary>One object of the step serves all recordings: every video is compared with its own.</summary>
    [TestMethod]
    public async Task File3_EveryRecordingIsComparedWithItsOwnAnswer()
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        FakeTwitchDownloader.Prepare(Data);
        using var database = bench.Folder.Open();
        var step = new VideoStep(_ => new TwoLengths());
        var jobs = Queue.Read(database).Select(r => new StepJob(database, r.Steps[0])).ToList();
        foreach (var job in jobs)
        {
            Directory.CreateDirectory(Data.Recording(job.Recording));
            Assert.IsInstanceOfType<StepResult.Done>(await step.RunAsync(job, default));
        }

        var said = new List<string?>();
        foreach (var file in jobs.SelectMany(step.Files))
            said.Add(await file.Check!(ReadyFile.Part(file.Path), default));
        CollectionAssert.AreEqual(new[] { null, "длина 20 с, а у записи 100 с" }, said);
    }

    private sealed class TwoLengths : IRecordingSource
    {
        public Task<RecordingInfo> AskAsync(string recording, CancellationToken cancel) =>
            Task.FromResult(new RecordingInfo(default, recording == Bench.First ? 20 : 100, new Quality("160p30", 160, 30, 1)));

        public Task<int> VideoAsync(string recording, Quality quality, string file, CancellationToken cancel)
        {
            File.Copy(Whole, file);
            return Task.FromResult(0);
        }

        public Task ChatAsync(string recording, string file, CancellationToken cancel) => throw new NotSupportedException();
    }
}
