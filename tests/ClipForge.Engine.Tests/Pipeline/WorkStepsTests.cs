using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Montage;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>
/// The real steps "speech", "layout" and "render" in the real loop: the worker, ffmpeg and the renderer are real, only
/// faster_whisper and mediapipe are the imitations of worker/tests/stubs (a face is what is red).
/// </summary>
[TestClass]
public sealed class WorkStepsTests : IDisposable
{
    // On the PC of the developer the libraries are only in the environment of the worker (CI-6).
    private const string WorkerPython = @"C:\dev\clipforge-data\tools\worker-venv\Scripts\python.exe";
    private const string Profile = """
        {"name": "channel_one", "selection_card": "Выдуманная карточка", "camera": [[0, 0, 448, 312]], "words": {"СЛОВО": "замена"}}
        """;

    private readonly Bench bench = new();
    private readonly DrawnVideo drawn = new();

    private DataFolder Data => bench.Folder.Data;
    private string Model => Path.Combine(Data.Root, "model");

    public void Dispose()
    {
        bench.Dispose();
        drawn.Dispose();
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task Edl1_FromAVideoToAClip()
    {
        // 1280x720, the places of the profile are for 1920x1080 (CH-3). A face goes across the frame, at 5 s a screen comes.
        const string face = "color=c=0x202060:s=1280x720:r=30[b];color=c=red:s=160x160:r=30[f];[b][f]overlay=x='80+80*t':y=200:eval=frame";
        const string screen = "color=c=0x101010:s=1280x720:r=30,drawbox=0:0:299:208:0x808080:fill,drawbox=100:66:66:66:red:fill,drawbox=700:0:200:720:blue:fill";
        await FillAsync($"{face},trim=duration=5[p];{screen},trim=duration=4[q];[p][q]concat",
            Profile.Replace("\"name\"", "\"banners\": {\"face\": [[1500, 900, 301, 100]], \"screen_cam0\": [[1500, 900, 301, 100], [600, 900, 90, 90]]}, \"name\""));

        var (code, output) = await RunAsync();
        Assert.AreEqual(0, code, output + Log());

        // ASR-2, FILE-1
        var (model, settings, path) = bench.Look(d => d.Connection.Query("SELECT model, settings, path FROM transcripts WHERE kind = 'first'",
            r => (r.GetString(0), r.GetString(1), r.GetString(2)))).Single();
        Assert.AreEqual((Model, """{"compute":"float16","batch":8,"language":"ru"}"""), (model, settings));
        Assert.AreEqual(Data.Transcript(Bench.First), Path.Combine(Data.Root, path));
        Assert.Contains($"{JsonEncodedText.Encode(Model)}|float16|8|ru|9", File.ReadAllText(Data.Transcript(Bench.First)));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));

        var clip = Guid.Parse(bench.Look(d => d.Connection.Scalar<string>("SELECT id FROM clips"))!);
        var sheet = EditList.Parse(File.ReadAllText(Data.Sheet(Bench.First, clip)));
        Assert.AreEqual((clip, 1.0, 8.0), (sheet.Clip, sheet.Start, sheet.End));
        CollectionAssert.AreEqual(new[] { SceneKind.Face, SceneKind.ScreenCam }, sheet.Scenes.Select(s => s.Kind).ToArray());
        Assert.AreEqual(5, sheet.Scenes[1].Start, 1.01 / 30); // LAY-4
        Assert.AreEqual(new Crop(0, 0, 292, 208), sheet.Scenes[1].CamCrop); // the place on this frame, not on 1920x1080
        Assert.IsGreaterThan(1, sheet.Scenes[0].Path!.Count);
        Assert.IsEmpty(sheet.Zooms!); // ZOOM-6: on, but a phrase of half a second has none
        Assert.AreEqual(Style.Load(), sheet.Style);
        // BAN-2: on this frame; the first place is in both scenes, the second comes 1.1 s before its own
        CollectionAssert.AreEqual(new Blur[]
        {
            new(new(1000, 600, 202, 68), 1, 8, 20), new(new(400, 600, 60, 60), Math.Round(sheet.Scenes[1].Start - 1.1, 3), 8, 20),
        }, sheet.Blurs!.ToArray());
        Assert.AreEqual(new Word(2, 2.5, "замена,"), sheet.Words.Single()); // SUB-7; the word at 30 s is not of this clip
        Assert.Contains("ЗАМЕНА", File.ReadAllText(Data.Subtitles(Bench.First, clip)));

        // LAY-9: 160 of 404 pixels of the crop are 428 of 1080 of the clip; the red row is whole in every frame of the first scene.
        var frames = await drawn.Frames(Data.Clip(clip), 108, 192);
        Assert.HasCount(210, frames);
        for (var n = 0; n < 118; n++)
        {
            var row = string.Concat(Enumerable.Range(0, 108).Select(x => frames[n].Color(x, 60)));
            Assert.IsGreaterThan(38, row.Count(c => c == 'r'), $"frame {n}: {row}");
            Assert.IsTrue(row[0] != 'r' && row[^1] != 'r', $"frame {n}: {row}");
        }
    }

    [TestMethod]
    [Timeout(180_000)]
    [DataRow("no_window", SceneKind.Face, SceneKind.Screen)]
    [DataRow("no_camera", SceneKind.Screen)]
    public async Task Lay7_AChannelWithoutAWindow(string camera, params SceneKind[] kinds)
    {
        const string face = "color=c=0x202060:s=1280x720:r=30,drawbox=500:200:160:160:red:fill,trim=duration=5";
        const string screen = "color=c=white:s=1280x720:r=30,drawbox=0:0:80:720:blue:fill,drawbox=1200:0:80:720:blue:fill,trim=duration=4";
        await FillAsync($"{face}[p];{screen}[q];[p][q]concat", Profile.Replace("[[0, 0, 448, 312]]", $"\"{camera}\""));
        var (code, output) = await RunAsync();
        Assert.AreEqual(0, code, output + Log());

        var clip = Guid.Parse(bench.Look(d => d.Connection.Scalar<string>("SELECT id FROM clips"))!);
        CollectionAssert.AreEqual(kinds, EditList.Parse(File.ReadAllText(Data.Sheet(Bench.First, clip))).Scenes.Select(s => s.Kind).ToArray());
        // The clip: the face is 43 of 108 pixels wide in the crop, 14 on the whole screen; the screen is there from edge to edge.
        var frames = await drawn.Frames(Data.Clip(clip), 108, 192);
        Assert.AreEqual(kinds[0] == SceneKind.Face ? 43 : 14, Enumerable.Range(0, 108).Count(x => frames[60].Color(x, 88) == 'r'), 3);
        Assert.AreEqual(('b', 'b'), (frames[180].Color(2, 96), frames[180].Color(105, 96)));
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task Step4_ABadSheetIsAFailedAttempt()
    {
        await FillAsync("color=c=0x202060:s=1280x720:r=30,trim=duration=9");
        // A worker of another version: the sheet has no scenes.
        File.WriteAllText(Path.Combine(Data.Root, "stubs", "sitecustomize.py"),
            "import os, sys\nsys.path.insert(0, os.getcwd())\nimport clipforge_worker.layout as layout\nlayout.lay_out = lambda *_: []\n");
        var (code, _) = await RunAsync();
        Assert.AreEqual(1, code);
        var step = bench.Step(StepName.Layout);
        Assert.AreEqual((StepState.Failed, 3L), (step.State, step.Attempts));
        Assert.Contains("не лист монтажа", step.Reason!);
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(Data.Recording(Bench.First), "sheets")));
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task Cmd4_StoppedInTheMiddleOfARealStep()
    {
        await FillAsync("color=c=0x202060:s=1280x720:r=30,trim=duration=9");
        var (custom, begun) = (Path.Combine(Data.Root, "stubs", "sitecustomize.py"), Path.Combine(Data.Root, "stubs", "begun"));
        File.WriteAllText(custom, $"""
            import os, sys, time
            sys.path.insert(0, os.getcwd())
            import clipforge_worker.layout as layout
            layout.look = lambda *_: (open({JsonSerializer.Serialize(begun)}, "w").close(), time.sleep(170))
            """);
        using var stop = new CancellationTokenSource();
        var run = RunAsync(cancel: stop.Token);
        while (!File.Exists(begun) && !run.IsCompleted)
            await Task.Delay(50);
        using (var job = JsonDocument.Parse(File.ReadAllText(Path.Combine(Data.Temp, "layout.json"))))
            Assert.AreEqual("замена,", job.RootElement.GetProperty("sheet").GetProperty("words")[0].GetProperty("text").GetString());
        await stop.CancelAsync();

        Assert.AreEqual(4, (await run).Code);
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(Data.Recording(Bench.First), "sheets")));
        Assert.AreEqual(0, bench.Step(StepName.Layout).Attempts);

        File.Delete(custom);
        var (code, output) = await RunAsync();
        Assert.AreEqual(0, code, output + Log());
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task Gpu2_SpeechIsUnderTheGuardOfTheCard_AndRun5_TheLayoutTakesHalfOfTheCores()
    {
        await FillAsync("color=c=0x202060:s=1280x720:r=30,trim=duration=9");
        var stubs = Path.Combine(Data.Root, "stubs");
        // Every step writes down its cores; the first speech hangs, and without the guard it ends as a failed attempt.
        File.WriteAllText(Path.Combine(stubs, "sitecustomize.py"), $"""
            import ctypes, os, sys, time
            from ctypes import wintypes
            stubs, step = {JsonSerializer.Serialize(stubs)}, sys.orig_argv[3]
            kernel, mine, all = ctypes.WinDLL("kernel32"), ctypes.c_size_t(), ctypes.c_size_t()
            kernel.GetCurrentProcess.restype = wintypes.HANDLE
            kernel.GetProcessAffinityMask.argtypes = [wintypes.HANDLE, ctypes.c_void_p, ctypes.c_void_p]
            assert kernel.GetProcessAffinityMask(kernel.GetCurrentProcess(), ctypes.byref(mine), ctypes.byref(all))
            first = not os.path.exists(os.path.join(stubs, step))
            with open(os.path.join(stubs, step), "w") as file:
                file.write(str(mine.value))
            if step == "speech" and first:
                time.sleep(20)
                os._exit(1)
            """);
        var full = false;
        bench.Card = () =>
        {
            if (full || !File.Exists(Path.Combine(stubs, "speech")))
                return new(900, 45);
            full = true;
            return new(11900, 45);
        };

        var (code, output) = await RunAsync();
        Assert.AreEqual(0, code, output + Log());
        Assert.Contains("остановлен: занято 11900 МиБ", output);
        Assert.AreEqual(1L, bench.Step(StepName.Speech).Attempts);

        // Not the cores of this process: another test that starts a program halves them for a moment.
        var all = (nint)((1UL << Environment.ProcessorCount) - 1);
        string Cores(string step) => File.ReadAllText(Path.Combine(stubs, step));
        Assert.AreEqual(RunningProgram.UpperHalf(all).ToString(), Cores("layout"));
        Assert.AreEqual(all.ToString(), Cores("speech"));
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task Step10_AHeldJobFileDoesNotSpoilTheStepAndIsRemovedLater()
    {
        await FillAsync("color=c=0x202060:s=1280x720:r=30,trim=duration=9");
        var (file, held) = (Path.Combine(Data.Temp, "layout.json"), Path.Combine(Data.Root, "stubs", "held"));
        // The step does not end before the test holds the file.
        File.WriteAllText(Path.Combine(Data.Root, "stubs", "sitecustomize.py"), $"""
            import os, sys, time
            while sys.orig_argv[3] == "layout" and not os.path.exists({JsonSerializer.Serialize(held)}):
                time.sleep(0.05)
            """);
        var run = RunAsync();
        while (!File.Exists(file) && !run.IsCompleted)
            await Task.Delay(50);
        if (run.IsCompleted)
            Assert.Fail((await run).Output + Log());
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) // not to be deleted
        {
            File.WriteAllText(held, "");
            var (code, output) = await run;
            Assert.AreEqual(0, code, output + Log());
            Assert.AreEqual((StepState.Done, 1L), (bench.Step(StepName.Layout).State, bench.Step(StepName.Layout).Attempts));
            Assert.IsTrue(File.Exists(file));
        }

        Assert.AreEqual(0, (await RunAsync()).Code);
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task Edl1_AClipWithoutWords_AndRun1_AnErrorOfFfmpegIsNamed()
    {
        await FillAsync("color=c=0x202060:s=1280x720:r=30,trim=duration=9", Profile.Replace("\"name\"", "\"zoom\": false, \"name\""));
        var (code, output) = await RunAsync(from: 3);
        Assert.AreEqual(0, code, output + Log());
        var clip = Guid.Parse(bench.Look(d => d.Connection.Scalar<string>("SELECT id FROM clips"))!);
        var sheet = EditList.Parse(File.ReadAllText(Data.Sheet(Bench.First, clip)));
        Assert.IsEmpty(sheet.Words);
        Assert.IsNull(sheet.Zooms); // ZOOM-6: switched off in the profile
        Assert.DoesNotContain("Dialogue:", File.ReadAllText(Data.Subtitles(Bench.First, clip)));
        var made = bench.Look(d => ClipStates.Find(d.Connection, clip));
        Assert.AreEqual((ClipState.Waiting, ClipStates.Sha256(Data.Clip(clip))), (made.State, made.Sha256)); // CLIP-3: of the file under its ready name
        Assert.IsNotNull(made.Sha256);

        // EDL-3: the data are of the render, not of the layout; a sheet made before them gives the same clip and gets them
        var file = Data.Sheet(Bench.First, clip);
        var text = File.ReadAllText(file);
        Assert.AreEqual(FfmpegClipRenderer.Rebuild(sheet.Style).ToJsonString(), sheet.Rebuild!.ToJsonString());
        Assert.DoesNotContain(Path.GetFileName(Data.Root), text);
        var old = (sheet with { Rebuild = null }).ToJson();
        File.WriteAllText(file, old);
        Assert.IsInstanceOfType<StepResult.Done>(await StepAsync(StepName.Render));
        Assert.AreEqual(text, File.ReadAllText(file));
        Assert.AreEqual(made.Sha256, ClipStates.Sha256(ReadyFile.Part(Data.Clip(clip))));
        Assert.IsInstanceOfType<StepResult.Done>(await StepAsync(StepName.Render)); // again, by a sheet that has them
        Assert.AreEqual(text, File.ReadAllText(file));
        Assert.AreEqual(made.Sha256, ClipStates.Sha256(ReadyFile.Part(Data.Clip(clip))));
        File.WriteAllText(file, old);

        var broken = Path.Combine(Data.Root, "ffmpeg.cmd");
        File.WriteAllText(broken, "@exit /b 7");
        Set("ffmpeg", broken);
        Assert.AreEqual(new StepResult.Failed("программа закончилась с кодом 7"), await StepAsync(StepName.Render));
        Assert.AreEqual(old, File.ReadAllText(file)); // EDL-3: nothing was rendered
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task File3_ABrokenClipGetsNoReadyName()
    {
        await FillAsync("color=c=0x202060:s=1280x720:r=30,trim=duration=9");
        // The file says nine seconds and has about six; ffmpeg makes a short clip of it without an error.
        using (var file = File.OpenWrite(drawn.PathOf("source.mkv")))
            file.SetLength(file.Length * 2 / 3);
        var (code, output) = await RunAsync();
        Assert.AreEqual(1, code, output);
        Assert.AreEqual(StepState.Done, bench.Step(StepName.Layout).State);
        Assert.AreEqual(StepState.Failed, bench.Step(StepName.Render).State);
        Assert.Contains("InvalidDataException", bench.Step(StepName.Render).Reason!);
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Clips));
    }

    [TestMethod]
    [DataRow(StepName.Speech, "python")]
    [DataRow(StepName.Speech, "ffmpeg")]
    [DataRow(StepName.Speech, "whisper")]
    [DataRow(StepName.Layout, "python")]
    [DataRow(StepName.Layout, "ffmpeg")]
    [DataRow(StepName.Layout, "ffprobe")]
    [DataRow(StepName.Render, "ffmpeg")]
    [DataRow(StepName.Render, "ffprobe")]
    public async Task Step3_AWrongPathInTheSettingsIsAnErrorBeforeTheStart(StepName step, string name)
    {
        await FillAsync();
        // The last one is of the wrong kind: a file for the model, a folder for a program.
        var other = name == "whisper" ? Path.Combine(Data.Root, "settings.json") : Data.Root;
        foreach (var path in new[] { Path.Combine(Data.Root, "no", "such"), "no-such-name", @"tools\python.exe", other })
        {
            Set(name, path);
            Assert.AreEqual(new StepResult.Error(name == "whisper" && !Path.IsPathRooted(path) ? "нужен полный путь к whisper в settings.json"
                : $"путь {name} из settings.json не найден"), await StepAsync(step), path);
        }
        Set(name, null);
        Assert.AreEqual(new StepResult.Error($"в settings.json нет пути {name}"), await StepAsync(step));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Run3_FfprobeOfTheLayoutThatHangsIsClosed()
    {
        await FillAsync();
        await bench.DoAsync("run"); // with imitations, for a clip
        File.WriteAllText(Data.Transcript(Bench.First), "");
        Set("ffprobe", Sources.FakeTwitchDownloader.Program); // hangs in the place of ffprobe
        Assert.AreEqual(new StepResult.Failed("программа зависла и закрыта"),
            await StepAsync(StepName.Layout, new LayoutStep { ProbeHang = new(TimeSpan.FromSeconds(2)) }));
    }

    [TestMethod]
    public async Task Step3_AWrongPathSpendsNoThreeAttempts()
    {
        await FillAsync();
        Set("whisper", Path.Combine(Data.Root, "no such folder"));
        Assert.AreEqual(1, (await RunAsync()).Code);
        var step = bench.Step(StepName.Speech);
        Assert.AreEqual((StepState.Failed, 1L, "путь whisper из settings.json не найден"), (step.State, step.Attempts, step.Reason));
    }

    private void Set(string name, string? path)
    {
        var file = Path.Combine(Data.Root, "settings.json");
        var settings = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file))!;
        settings.Remove(name);
        if (path is not null)
            settings[name] = path;
        File.WriteAllText(file, JsonSerializer.Serialize(settings));
    }

    /// <summary>One step without the loop.</summary>
    private async Task<StepResult> StepAsync(StepName name, IStep? given = null)
    {
        using var database = Database.OpenToRead(Data, bench.Folder.Clock)!;
        var steps = Queue.Read(database, Bench.First).Single().Steps;
        var step = given ?? name switch { StepName.Speech => (IStep)new SpeechStep(), StepName.Layout => new LayoutStep(), _ => new RenderStep() };
        return await step.RunAsync(new StepJob(database, steps.FirstOrDefault(s => s.Name == name) ?? steps[0] with { Clip = Guid.NewGuid() }), default);
    }

    /// <param name="picture">Null: an empty file, for a step that does not come to the video.</param>
    private async Task FillAsync(string? picture = null, string profile = Profile)
    {
        await bench.FillAsync(profile);
        if (picture is null)
            File.WriteAllText(drawn.PathOf("source.mkv"), "");
        else
            await drawn.Draw(picture, DrawnVideo.Silence, 9);

        var stubs = Directory.CreateDirectory(Path.Combine(Data.Root, "stubs")).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(FakeStep.Worker, "tests", "stubs"), "*.py"))
            File.Copy(file, Path.Combine(stubs, Path.GetFileName(file)));
        var python = Path.Combine(Data.Root, "python.cmd");
        File.WriteAllText(python, $"""
            @set PYTHONPATH={stubs}
            @"{(File.Exists(WorkerPython) ? WorkerPython : FakeStep.Python)}" %*
            """);
        File.WriteAllText(Path.Combine(Data.Root, "settings.json"),
            JsonSerializer.Serialize(new { python, ffmpeg = "ffmpeg", ffprobe = "ffprobe", whisper = Directory.CreateDirectory(Model).FullName }));
    }

    private async Task<(int Code, string Output)> RunAsync(double from = 1, CancellationToken cancel = default)
    {
        using var output = new StringWriter();
        var code = await Commands.RunAsync(["run"], Data.Root, output, cancel, bench.Around with
        {
            Steps =
            [
                new Given(StepName.Video, job =>
                {
                    Directory.CreateDirectory(job.Folder.Recording(job.Recording));
                    File.Copy(drawn.PathOf("source.mkv"), job.Folder.Video(job.Recording));
                }),
                new Imitation(StepName.Chat, bench), new SpeechStep(), new Imitation(StepName.AlertWindows, bench), new Imitation(StepName.AlertTexts, bench),
                new Given(StepName.Selection, job => SelectionResult.Save(job.Database, job.StepId,
                    [TestFolder.Clip(1) with { Start = from, End = 8 }], TestFolder.Settings)),
                new LayoutStep(), new RenderStep(), .. bench.Checks,
            ],
        });
        return (code, output.ToString());
    }

    private string Log() => string.Join('\n', Directory.GetFiles(Data.Logs).Select(File.ReadAllText));

    /// <summary>A step whose work is one action.</summary>
    private sealed class Given(StepName name, Action<StepJob> work) : IStep
    {
        public StepName Name => name;

        public IReadOnlyList<StepFile> Files(StepJob job) => [];

        public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
        {
            work(job);
            return Task.FromResult<StepResult>(new StepResult.Done());
        }
    }
}
