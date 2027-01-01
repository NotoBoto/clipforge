using System.Globalization;
using System.Text.Json;
using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Tests.Montage;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>TECH-1, TECH-2, TECH-3, TECH-5: the real check of the file with the real ffmpeg, the other parts as they are in the program now; the speech has nothing to say.</summary>
[TestClass]
public sealed class FileCheckTests : IDisposable
{
    private const string Picture = "testsrc2=s=1080x1920:r=30", Sound = "sine=frequency=300:sample_rate=48000";
    private const string NotChecked = "Не проверено: субтитры, донаты на экране, кадры. Посмотрите и послушайте сами";

    private readonly Bench bench = new();
    private readonly DrawnVideo drawn = new();

    public void Dispose()
    {
        bench.Dispose();
        drawn.Dispose();
    }

    /// <summary>UPD-1 too: these are clips made before the update. A clip goes to the user in any case, and he may accept whatever has a file (INB-4).</summary>
    [TestMethod]
    [Timeout(120_000)]
    [DataRow("whole", "Doubt", NotChecked)]
    [DataRow("shorter", "Doubt", NotChecked)] // the recording has ended 3 s before the end of the list
    [DataRow("black", "Refused", "Чёрный кадр, 0:04–0:07; " + NotChecked)]
    [DataRow("frozen", "Doubt", NotChecked + "; Картинка долго не меняется, 0:02–0:15; ")]
    [DataRow("silent", "Refused", "Нет звука, 0:04–0:10; " + NotChecked)]
    [DataRow("quiet", "Refused", "Почти не слышно; " + NotChecked)]
    [DataRow("cut", "Refused", "Слово обрезано в начале; Слово обрезано в конце; " + NotChecked)]
    [DataRow("no sound", "Refused", "Файл клипа повреждён")]
    [DataRow("small", "Refused", "Файл клипа повреждён")]
    [DataRow("broken", "Refused", "Файл клипа повреждён")]
    [DataRow("spoiled", "Refused", "Файл клипа повреждён")]
    [DataRow("short and still", "Doubt", NotChecked)] // 7 s to the end of the file, 10 s to the end of the list
    [DataRow("missing", "Refused", "Файла клипа нет")]
    public async Task Tech_TheFileIsChecked(string kind, string state, string words)
    {
        var clip = await FillAsync(kind);
        var checks = CheckStep.All(new FileCheck(), new SubtitlesCheck(), new FramesCheck(), new DonationsCheck(), new ImitationCheck(CheckPart.Speech, bench));
        var around = bench.Around with { Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep), .. checks] };
        using var output = new StringWriter();
        Assert.AreEqual(0, await Commands.RunAsync(["run"], bench.Folder.Data.Root, output, CancellationToken.None, around), output.ToString());

        var found = bench.Look(d => ClipStates.Find(d.Connection, clip));
        var verdict = found.Verdict!;
        Assert.AreEqual(state, $"{found.State}");
        var frozen = verdict.Notes.Where(n => n.Category == FindingCategory.FrozenPicture).Select(n => Engine.Screens.ClipWords.Of(n) + "; ");
        Assert.AreEqual(words, string.Join("; ", verdict.Reasons.Select(Engine.Screens.ClipWords.Of)) + string.Concat(frozen.Select(f => "; " + f)));

        void Accept()
        {
            using var database = bench.Folder.Open();
            ClipStates.Accept(database, ClipStates.Find(database.Connection, clip));
        }

        if (verdict.HasNoFile)
            Assert.ThrowsExactly<RefusedException>(Accept);
        else
            Accept();
        Assert.AreEqual(verdict.HasNoFile ? state : "Accepted", $"{bench.Look(d => ClipStates.Find(d.Connection, clip)).State}");
    }

    /// <summary>CHK-6: a file another program holds from the comparing on is not a broken one; a repeat helps.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Chk6_ABusyFileIsNotBroken()
    {
        var clip = await FillAsync("whole");
        FileStream? held = null;
        var real = new FileCheck();
        var around = bench.Around with
        {
            Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep), .. CheckStep.All([new Held(real, () => held = new(bench.Folder.Data.Clip(clip), FileMode.Open, FileAccess.Read, FileShare.None)),
                .. new ICheck[] { new SubtitlesCheck(), new FramesCheck(), new DonationsCheck(), new ImitationCheck(CheckPart.Speech, bench) }])],
        };
        using var output = new StringWriter();
        Assert.AreEqual(1, await Commands.RunAsync(["run"], bench.Folder.Data.Root, output, CancellationToken.None, around));
        held!.Dispose();
        Assert.AreEqual(ClipState.Checking, bench.Look(d => ClipStates.Find(d.Connection, clip)).State);
        Assert.AreEqual("файл клипа занят другой программой", bench.Row().CheckErrors.Single().Reason);
        foreach (var command in new[] { $"retry {Bench.First}", "run" })
            await Commands.RunAsync(command.Split(' '), bench.Folder.Data.Root, output, CancellationToken.None, bench.Around with { Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep), .. CheckStep.All(new FileCheck(), new SubtitlesCheck(), new FramesCheck(), new DonationsCheck(), new ImitationCheck(CheckPart.Speech, bench))] });
        Assert.AreEqual(ClipState.Doubt, bench.Look(d => ClipStates.Find(d.Connection, clip)).State);
    }

    private sealed class Held(ICheck real, Action hold) : ICheck
    {
        public CheckPart Part => real.Part;
        public string Version(DataFolder folder) => real.Version(folder);
        public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel)
        {
            hold();
            return real.RunAsync(run, cancel);
        }
    }

    /// <summary>CHK-6: a part that is made cannot call its failure a doubt.</summary>
    [TestMethod]
    public async Task Chk6_APartThatIsMadeIsNotUnchecked()
    {
        await bench.FillAsync();
        var around = bench.Around with { Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep), .. CheckStep.All(new Made())] };
        using var output = new StringWriter();
        Assert.AreEqual(1, await Commands.RunAsync(["run"], bench.Folder.Data.Root, output, CancellationToken.None, around));
        Assert.HasCount(2, bench.Row().CheckErrors);
    }

    private sealed class Made : ICheck
    {
        public CheckPart Part => CheckPart.File;
        public string Version(DataFolder folder) => "1";
        public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => run.NotMade();
    }

    [TestMethod]
    public void Tech2_Tech3_OnTheThresholdAndNearIt()
    {
        static string Found(string said, double volume = -20) => string.Join(' ', FileCheck.Findings(
            $"{said}\n[Parsed_volumedetect_1 @ 0x1] mean_volume: {volume.ToString("0.0", CultureInfo.InvariantCulture)} dB", 20).Select(f => $"{f.Category}:{f.Kind}:{f.From}-{f.To}"));
        static string Span(string name, double from, double to) => string.Create(CultureInfo.InvariantCulture, $"[x @ 0x1] {name}_start: {from}\n[x @ 0x1] {name}_end: {to}\n");

        Assert.AreEqual("", Found(""));
        Assert.AreEqual("BlackFrame:Refusal:1-3", Found("[blackdetect @ 0x1] black_start:1 black_end:3 black_duration:2"));
        Assert.AreEqual("", Found("[blackdetect @ 0x1] black_start:1 black_end:2.9 black_duration:1.9"));
        Assert.AreEqual("NoSound:Refusal:0-5", Found(Span("silence", -0.01, 5)));
        Assert.AreEqual("", Found(Span("silence", 1, 5.9)));
        Assert.AreEqual("NoSound:Refusal:14-20", Found("[x @ 0x1] silence_start: 14"));
        Assert.AreEqual("FrozenPicture:Note:1-11", Found(Span("lavfi.freezedetect.freeze", 1, 5) + Span("lavfi.freezedetect.freeze", 5.1, 11)));
        Assert.AreEqual("", Found(Span("lavfi.freezedetect.freeze", 1, 5) + Span("lavfi.freezedetect.freeze", 5.2, 11)));
        Assert.AreEqual("FrozenPicture:Note:1-20", Found(Span("lavfi.freezedetect.freeze", 1, 5) + "[x @ 0x1] lavfi.freezedetect.freeze_start: 5.1"));
        Assert.AreEqual("", Found("", -40));
        Assert.AreEqual("TooQuiet:Refusal:-", Found("", -40.1));
        Assert.ThrowsExactly<InvalidDataException>(() => FileCheck.Findings("", 20).ToList());
    }

    /// <summary>TECH-6: inside a word, at its edge and in a pause.</summary>
    [TestMethod]
    [DataRow(10.5, 20.5, "WordCutAtStart WordCutAtEnd")]
    [DataRow(10.14, 20.86, "")]
    [DataRow(10.16, 20.84, "WordCutAtStart WordCutAtEnd")]
    [DataRow(10.0, 21.0, "")]
    [DataRow(9.0, 22.0, "")]
    public void Tech5_AWordIsCut(double start, double end, string found) =>
        Assert.AreEqual(found, string.Join(' ', FileCheck.CutWords([new(10, 11, "слово"), new(20, 21, "слово")], start, end).Select(f => f.Category)));

    /// <summary>A recording with one clip of 15 seconds, from 1:00 on, which the former version made.</summary>
    private async Task<Guid> FillAsync(string kind)
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        var data = bench.Folder.Data;
        Guid clip;
        using (var database = bench.Folder.Open())
        {
            var clips = database.Connection.Query("SELECT id FROM clips ORDER BY rowid", r => r.GetGuid(0));
            clip = clips[0];
            ClipStates.Decline(database, ClipStates.Find(database.Connection, clips[1]));
            database.Connection.Execute("UPDATE clips SET state = 'Unchecked', safety = 'not_checked', sha256 = NULL WHERE id = $id", ("$id", clip.ToString()));
            database.Connection.Execute("DELETE FROM checks");
            ClipStates.AskCheck(database, Bench.First);
        }

        File.WriteAllText(data.Sheet(Bench.First, clip), new EditList(1, clip, 60, 75, [new(60, 75, SceneKind.Screen)], [], Style.Load()).ToJson());
        var (start, end) = kind == "cut" ? (59.5, 75.5) : (60, 75);
        File.WriteAllText(data.Transcript(Bench.First), JsonSerializer.Serialize(new { words = new[] { new { s = start, e = start + 1, w = "слово" }, new { s = end - 1, e = end, w = "слово" } } }) + "\n");

        File.WriteAllText(Path.Combine(data.Root, "settings.json"), """{"ffmpeg": "ffmpeg", "ffprobe": "ffprobe"}""");
        var file = data.Clip(clip);
        if (kind is "broken" or "missing")
        {
            File.WriteAllText(file, "не видео");
            if (kind == "missing")
                File.Delete(file);
            return clip;
        }

        var picture = kind switch
        {
            "black" => $"{Picture},drawbox=color=black:t=fill:enable='between(t,4,6.99)'",
            "frozen" => $"{Picture},trim=duration=2.1,tpad=stop_mode=clone:stop_duration=12.9,drawbox=x=300:y=1050:w=480:h=180:color=white:t=fill:enable='lt(mod(t,0.5),0.25)'", // the subtitles change
            "short and still" => $"{Picture},trim=duration=5,tpad=stop_mode=clone:stop_duration=7",
            "small" => "testsrc2=s=720x1280:r=30",
            _ => Picture,
        };
        var sound = kind switch
        {
            "silent" => $"{Sound},volume=0:enable='between(t,4,10)'",
            "quiet" => $"{Sound},volume=-25dB",
            _ => Sound,
        };
        List<string> arguments = ["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", picture, "-f", "lavfi", "-i", sound, "-t", kind.StartsWith("short", StringComparison.Ordinal) ? "12" : "15",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", .. kind == "no sound" ? new[] { "-an" } : [], file];
        await DrawnVideo.Run("ffmpeg", arguments, CancellationToken.None);
        if (kind == "spoiled")
        {
            using var middle = File.OpenWrite(file);
            middle.Position = middle.Length / 3;
            middle.Write(new byte[middle.Length / 3]);
        }

        return clip;
    }
}
