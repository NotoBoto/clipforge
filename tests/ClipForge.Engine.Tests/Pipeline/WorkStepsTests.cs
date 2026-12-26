using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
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
        await FillAsync($"{face},trim=duration=5[p];{screen},trim=duration=4[q];[p][q]concat");

        var (code, output) = await RunAsync();
        Assert.AreEqual(0, code, output + Log());

        // ASR-2, FILE-1
        var (model, settings, path) = bench.Look(d => d.Connection.Query("SELECT model, settings, path FROM transcripts WHERE kind = 'first'",
            r => (r.GetString(0), r.GetString(1), r.GetString(2)))).Single();
        Assert.AreEqual(("the model", """{"compute":"float16","batch":8,"language":"ru"}"""), (model, settings));
        Assert.AreEqual(Data.Transcript(Bench.First), Path.Combine(Data.Root, path));
        Assert.Contains("the model|float16|8|ru|9", File.ReadAllText(Data.Transcript(Bench.First)));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));

        var clip = Guid.Parse(bench.Look(d => d.Connection.Scalar<string>("SELECT id FROM clips"))!);
        var sheet = EditList.Parse(File.ReadAllText(Data.Sheet(Bench.First, clip)));
        Assert.AreEqual((clip, 1.0, 8.0), (sheet.Clip, sheet.Start, sheet.End));
        CollectionAssert.AreEqual(new[] { SceneKind.Face, SceneKind.ScreenCam }, sheet.Scenes.Select(s => s.Kind).ToArray());
        Assert.AreEqual(5, sheet.Scenes[1].Start, 1.01 / 30); // LAY-4
        Assert.AreEqual(new Crop(0, 0, 292, 208), sheet.Scenes[1].CamCrop); // the place on this frame, not on 1920x1080
        Assert.IsGreaterThan(1, sheet.Scenes[0].Path!.Count);
        Assert.AreEqual(Style.Load(), sheet.Style);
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

    private async Task FillAsync(string picture)
    {
        await bench.FillAsync(Profile);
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
            JsonSerializer.Serialize(new { python, ffmpeg = "ffmpeg", ffprobe = "ffprobe", whisper = "the model" }));
    }

    private async Task<(int Code, string Output)> RunAsync()
    {
        using var output = new StringWriter();
        var code = await Commands.RunAsync(["run"], Data.Root, output, default, bench.Around with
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
                    [TestFolder.Clip(1) with { Start = 1, End = 8 }], TestFolder.Settings)),
                new LayoutStep(), new RenderStep(),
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
