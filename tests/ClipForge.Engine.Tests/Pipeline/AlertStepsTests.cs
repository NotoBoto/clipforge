using System.Text;
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Selection;
using ClipForge.Engine.Tests.Llm;
using ClipForge.Engine.Tests.Montage;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>The real steps "alerts" and "alert texts" in the real loop; only the server of the model is an imitation.</summary>
[TestClass]
public sealed class AlertStepsTests : IDisposable
{
    private const string Bait = Imitation.Bait;
    private const string Profile = """
        {"name": "channel_one", "selection_card": "Выдуманная карточка", "camera": [[0, 0, 400, 300]], "donation_area": [300, 8, 1320, 260]}
        """;
    // On the PC of the developer the libraries are only in the environment of the worker (CI-6).
    private const string WorkerPython = @"C:\dev\clipforge-data\tools\worker-venv\Scripts\python.exe";

    private readonly Bench bench = new();
    private readonly FakeLlama fake = new();
    private readonly string projector;
    private List<Word> marked = [];
    private string? unreadable;

    public AlertStepsTests()
    {
        projector = fake.Model + ".mmproj";
        File.WriteAllText(projector, "");
        Settings(fake.Model);
        // Two windows, 10 s apart; the words of the first text are said at 12 s, of the second at 24 s.
        bench.Behaviors[StepName.AlertWindows] = (job, _, _) =>
        {
            var frames = ReadyFile.Part(job.Folder.AlertFrames(job.Recording));
            Directory.CreateDirectory(frames);
            File.WriteAllText(Path.Combine(frames, "10.jpg"), "one");
            File.WriteAllText(Path.Combine(frames, "20.jpg"), "two");
            File.WriteAllText(ReadyFile.Part(job.Folder.Alerts(job.Recording)),
                """[{"start": 10, "end": 14, "frame": "10.jpg"}, {"start": 20, "end": 24, "frame": "20.jpg"}]""");
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            File.WriteAllLines(ReadyFile.Part(job.Folder.Transcript(job.Recording)), new[] { (12, "первая"), (13, Bait), (24, "вторая"), (25, Bait), (60, "конец") }
                .Select(w => $$"""{"words": [{"s": {{w.Item1}}, "e": {{w.Item1 + 1}}, "w": " {{w.Item2}}"}]}"""));
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        bench.Behaviors[StepName.Selection] = (job, _, _) =>
        {
            marked = AlertTextsStep.Mark(job, Transcript.Read(job.Folder.Transcript(job.Recording)));
            unreadable = Answers.Unreadable(job.Folder.Answers(job.Recording)); // as `status` shows it
            return Task.FromResult<StepResult?>(null);
        };
    }

    public TestContext TestContext { get; set; } = null!;
    private DataFolder Data => bench.Folder.Data;
    private string Marked => string.Join(' ', marked.Where(w => w.Donation).Select(w => w.Start));

    public void Dispose()
    {
        bench.Dispose();
        fake.Dispose();
    }

    private void Settings(string model) => File.WriteAllText(Path.Combine(Data.Root, "settings.json"), JsonSerializer.Serialize(new
    {
        llama_server = fake.Program,
        donation_model = model,
        donation_projector = projector,
        ffmpeg = "ffmpeg",
        python = File.Exists(WorkerPython) ? WorkerPython
            : Environment.GetEnvironmentVariable("PATH")!.Split(';').Select(f => Path.Combine(f, "python.exe")).First(File.Exists),
    }));

    private static string Picture(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    private static string Reply(string header, string text) => $$"""{"header": "{{header}}", "text": "{{text}}"}""";

    private async Task<string> RunAsync(IStep step, int code = 0)
    {
        using var output = new StringWriter();
        var around = bench.Around with { Steps = [.. bench.Around.Steps.Select(s => s.Name == step.Name ? step : s)] };
        Assert.AreEqual(code, await Commands.RunAsync(["run"], Data.Root, output, TestContext.CancellationToken, around), output.ToString());
        return output.ToString();
    }

    [TestMethod]
    public async Task Don3_Don5_FromThePictureToTheMarks()
    {
        fake.Answer("header", Reply($"{Bait} - 5 USD", $"Первая {Bait}!"), has: Picture("one"))
            .Answer("header", Reply($"{Bait}", $"вторая {Bait}")); // DON-4: no sum
        await bench.FillAsync(Profile);
        var output = await RunAsync(new AlertTextsStep());

        Assert.AreEqual("12 13", Marked);
        Assert.HasCount(5, marked);
        var asked = fake.Requests();
        Assert.HasCount(2, asked);
        var body = asked[0].GetProperty("body");
        Assert.AreEqual((400, 0.0), (body.GetProperty("max_tokens").GetInt32(), body.GetProperty("temperature").GetDouble()));
        var message = body.GetProperty("messages").EnumerateArray().Single(); // as in stage 1: no system message
        Assert.AreEqual("Это полоса из кадра стрима с оповещением о донате. Перепиши дословно: header — строка «имя - сумма валюта», text — весь текст "
            + "сообщения под ней, без переносов строк. Текста нет — пустая строка. Ничего не исправляй и не добавляй.",
            message.GetProperty("content")[0].GetProperty("text").GetString());
        CollectionAssert.IsSubsetOf(new[] { "--mmproj", projector, "--image-max-tokens", "1024" }, fake.Arguments);
        Assert.IsTrue(fake.IsClosed); // RUN-6
        // LOG-2
        var logs = Path.Combine(Data.Root, "logs");
        foreach (var text in Directory.EnumerateFiles(logs, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Append(output))
            Assert.DoesNotContain(Bait, text, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task Step7_AnUnreadableAnswerMarksNothing()
    {
        fake.Answer("header", FakeLlama.Bad, has: Picture("one")).Answer("header", Reply("ИМЯ - 250 RUB", $"вторая {Bait}"));
        await bench.FillAsync(Profile);
        await RunAsync(new AlertTextsStep());
        Assert.AreEqual("24 25", Marked);
        Assert.HasCount(2, fake.Requests()); // the selection asks nothing
        Assert.AreEqual("окна доната — 1 из 2", unreadable);
    }

    [TestMethod]
    public async Task Step6_AnswersOfAnotherModelAreNotTakenForNoDonations()
    {
        fake.Answer("header", Reply("ИМЯ - 250 RUB", $"вторая {Bait}"));
        await bench.FillAsync(Profile);
        var select = bench.Behaviors[StepName.Selection];
        bench.Behaviors[StepName.Selection] = (job, start, cancel) =>
        {
            Settings(Path.Combine(Data.Root, "another.gguf"));
            return select(job, start, cancel);
        };
        await RunAsync(new AlertTextsStep(), code: 1);
        Assert.AreEqual(StepState.Failed, bench.Step(StepName.Selection).State);
    }

    [TestMethod]
    public async Task Don1_NoAreaInTheProfileNoMarks()
    {
        await bench.FillAsync(); // the profile of the bench has no area
        await RunAsync(new AlertWindowsStep());
        Assert.AreEqual("[]", File.ReadAllText(Data.Alerts(Bench.First)));
        Assert.IsTrue(Directory.Exists(Data.AlertFrames(Bench.First)));
        await RunAsync(new AlertTextsStep());
        Assert.IsEmpty(fake.Requests());
        Assert.HasCount(5, marked);
        Assert.AreEqual("", Marked);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Don1_WindowsOfADrawnVideo()
    {
        // Letters are drawn as boxes 24 points high with a dash before the last three; shown from 4 s to 8 s.
        var line = string.Concat(new[] { 800, 830, 860, 890, 990, 1020, 1050, 1080 }.Select(x => $",drawbox={x}:36:20:24:white:fill:enable='between(t,4,7.99)'"))
            + ",drawbox=940:46:11:4:white:fill:enable='between(t,4,7.99)'";
        using var drawn = new DrawnVideo();
        var video = drawn.PathOf("source.mp4");
        await DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-f", "lavfi", "-i", $"color=c=0x202020:s=1920x1080:r=10:d=14{line}",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "20", "-pix_fmt", "yuv420p", video], TestContext.CancellationToken);
        bench.Behaviors.Remove(StepName.Selection);
        var windows = new AlertWindowsStep();
        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            File.Copy(video, job.Folder.Video(job.Recording), overwrite: true); // the imitation of the video step left a text there
            return Task.FromResult<StepResult?>(null);
        };
        await bench.FillAsync(Profile);
        await RunAsync(windows);
        Assert.AreEqual("""[{"start": 4, "end": 8, "frame": "000004.jpg"}]""", File.ReadAllText(Data.Alerts(Bench.First)));
        Assert.AreEqual("000004.jpg", Path.GetFileName(Directory.GetFiles(Data.AlertFrames(Bench.First)).Single()));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
    }

    [TestMethod]
    [DataRow("""[{"start": 10, "end": 14, "frame": "10.jpg"}]""", true)]
    [DataRow("""[{"start": 14, "end": 14, "frame": "10.jpg"}]""", false)]
    [DataRow("""[{"start": 10, "end": 14, "frame": "..\\10.jpg"}]""", false)]
    [DataRow("""[{"start": 10, "end": 14}]""", false)]
    [DataRow("[null]", false)]
    [DataRow("{}", false)]
    public void File3_AlertsJson(string text, bool isGood)
    {
        var file = Path.Combine(Data.Root, "alerts.json");
        File.WriteAllText(file, text);
        Assert.AreEqual(isGood, AlertWindowsStep.Read(file) is not null);
    }

    [TestMethod]
    public void Don5_TheSelectionOfTheProductGetsTheMarks() =>
        Assert.AreEqual(AlertTextsStep.Mark, new Surroundings().Steps.OfType<SelectionStep>().Single().MarkDonations);
}
