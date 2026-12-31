using System.Text;
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;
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
    private string SwearWords => Path.Combine(Data.Root, "words.tsv");
    private string Marked => string.Join(' ', marked.Where(w => w.Donation).Select(w => w.Start));

    public void Dispose()
    {
        bench.Dispose();
        fake.Dispose();
    }

    private void Settings(string model, string? projectorFile = null) => File.WriteAllText(Path.Combine(Data.Root, "settings.json"), JsonSerializer.Serialize(new
    {
        llama_server = fake.Program,
        donation_model = model,
        donation_projector = projectorFile ?? projector,
        selection_model = fake.Model,
        swear_words = SwearWords,
        ffmpeg = "ffmpeg",
        python = File.Exists(WorkerPython) ? WorkerPython
            : Environment.GetEnvironmentVariable("PATH")!.Split(';').Select(f => Path.Combine(f, "python.exe")).First(File.Exists),
    }));

    private static string Picture(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    private static string Reply(string header, string text) => $$"""{"header": "{{header}}", "text": "{{text}}"}""";

    private Task<string> RunAsync(IStep step, int code = 0) => DoAsync("run", code, step);

    private async Task<string> DoAsync(string command, int code, params IStep[] real)
    {
        using var output = new StringWriter();
        var around = bench.Around with { Steps = [.. bench.Around.Steps.Select(s => real.FirstOrDefault(r => r.Name == s.Name) ?? s)] };
        Assert.AreEqual(code, await Commands.RunAsync([command], Data.Root, output, TestContext.CancellationToken, around), output.ToString());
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
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task Step6_AnswersOfAnotherModelAreNotTakenForNoDonations(bool isModel, bool isReturned)
    {
        fake.Answer("header", Reply("ИМЯ - 250 RUB", $"вторая {Bait}"));
        await bench.FillAsync(Profile);
        File.WriteAllText(SwearWords, "mat\tбяка");
        var other = Path.Combine(Data.Root, "another.gguf");
        bench.OnFiles = () => // the texts are read, the selection has not begun
        {
            if (bench.Step(StepName.AlertTexts).State == StepState.Done)
                Settings(isModel ? other : fake.Model, isModel ? null : other);
        };
        await DoAsync("run", 1, new AlertTextsStep(), new SelectionStep { MarkDonations = AlertTextsStep.Mark });
        var failed = bench.Step(StepName.Selection);
        Assert.AreEqual((StepState.Failed, 1L), (failed.State, failed.Attempts)); // the same at every attempt
        Assert.Contains("нет ответов о тексте донатов; выполните retry", failed.Reason!);

        // The former model has its answers, the new one is asked.
        bench.OnFiles = null;
        File.WriteAllText(other, "");
        Settings(isReturned ? fake.Model : other);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        await RunAsync(new AlertTextsStep());
        Assert.AreEqual("24 25", Marked);
        Assert.HasCount(isReturned ? 2 : 4, fake.Requests());
    }

    /// <summary>The texts are done, but what the selection needs is not in answers.jsonl: `retry` asks for it, and only for it.</summary>
    [TestMethod]
    [DataRow("answers.jsonl is lost", 2 + 2)]
    [DataRow("a window is made anew", 2 + 1)]
    [DataRow("an answer is not readable", 2 + 1)]
    [DataRow("nothing is lost", 2)]
    [DataRow("only the model is lost", 2)]
    public async Task Step6_RetryBringsBackTheMissingTexts(string what, int questions)
    {
        fake.Answer("header", Reply("ИМЯ - 5 USD", $"первая {Bait}"), has: Picture("one")).Answer("header", Reply("ИМЯ - 250 RUB", $"вторая {Bait}"));
        await bench.FillAsync(Profile);
        var select = bench.Behaviors[StepName.Selection];
        bench.Behaviors[StepName.Selection] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
        await RunAsync(new AlertTextsStep(), code: 1);
        bench.Behaviors[StepName.Selection] = select;
        if (what == "answers.jsonl is lost")
            File.Delete(Data.Answers(Bench.First));
        else if (what == "a window is made anew")
            File.WriteAllText(Path.Combine(Data.AlertFrames(Bench.First), "20.jpg"), "three");
        else if (what == "an answer is not readable")
        {
            var saved = File.ReadAllText(Data.Answers(Bench.First));
            var at = saved.IndexOf("\"readable\":true", StringComparison.Ordinal);
            File.WriteAllText(Data.Answers(Bench.First), saved[..at] + "\"readable\":false" + saved[(at + "\"readable\":true".Length)..]);
        }
        else if (what == "only the model is lost") // it has nothing to answer
            foreach (var file in new[] { fake.Program, fake.Model, projector })
                File.Delete(file);

        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        await RunAsync(new AlertTextsStep());
        Assert.AreEqual("12 13 24 25", Marked);
        Assert.HasCount(questions, fake.Requests());
        Assert.AreEqual(1, bench.Count(StepName.Speech)); // the rest of what is done stays done
    }

    [TestMethod]
    public async Task Gpu2_TheTextsAreUnderTheGuardOfTheCard()
    {
        fake.Answer("header", Reply("ИМЯ - 5 USD", $"первая {Bait}"), has: Picture("one")).Answer("header", Reply("ИМЯ", ""), seconds: 3);
        await bench.FillAsync(Profile);
        var hot = 0;
        bench.Card = () =>
        {
            if (hot > 0 || !File.Exists(Data.Answers(Bench.First)) || new FileInfo(Data.Answers(Bench.First)).Length == 0)
                return new(900, 45);
            hot++;
            return new(CardGuard.StopMiB, 45);
        };
        var output = await RunAsync(new AlertTextsStep());
        Assert.Contains("ждёт видеопамяти: остановлен: занято 11900 МиБ", output);
        Assert.AreEqual((1, 1L), (hot, bench.Step(StepName.AlertTexts).Attempts));
    }

    [TestMethod]
    [DataRow("", false, "донаты не помечаются: в профиле канала нет области донатов (donation_area)")]
    [DataRow("", true, "донаты не помечаются: в профиле канала нет области донатов (donation_area)")]
    [DataRow(""", "donation_area": [300, 8, 1320, 260]""", false, "донаты не помечаются: в профиле канала нет шаблона (donation_template)")]
    [DataRow(""", "donation_area": [300, 8, 1320, 260]""", true, null)]
    [DataRow(""", "donation_template": "iVBORw0KGgo=", "donation_area": [300, 8, 1320, 260]""", false, null)]
    public async Task Don1_StatusSaysThatDonationsAreNotMarked(string donations, bool anyCurrency, string? said)
    {
        await bench.FillAsync(Bench.Profile.Replace("}", donations + "}"));
        var status = await DoAsync("status", 0, new AlertWindowsStep { AnyCurrency = anyCurrency });
        if (said is null)
            Assert.DoesNotContain("донаты не помечаются", status);
        else
            Assert.Contains(said, status);
    }

    /// <summary>DON-6 is not passed, the search is on by the decision of the user of 30.12.2026: only another one changes this test.</summary>
    [TestMethod]
    public void Don2_TheProductLooksForAnyCurrency() =>
        Assert.IsTrue(new Surroundings().Steps.OfType<AlertWindowsStep>().Single().AnyCurrency);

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
        await RunDrawnAsync();
        AssertDrawnWindow();
    }

    /// <summary>The search for any currency is off: only a template that has come to the worker finds the three boxes after the dash.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Don2_TheTemplateOfTheProfileGoesToTheWorker()
    {
        using var drawn = new DrawnVideo();
        var template = drawn.PathOf("template.png");
        await DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=black:s=88x32,format=gray"
            + string.Concat(new[] { 4, 34, 64 }.Select(x => $",drawbox={x}:4:20:24:white:fill")), "-frames:v", "1", template], TestContext.CancellationToken);
        await RunDrawnAsync(new AlertWindowsStep { AnyCurrency = false },
            Profile.Replace("}", $", \"donation_template\": \"{Convert.ToBase64String(File.ReadAllBytes(template))}\"}}"));
        AssertDrawnWindow();
    }

    /// <summary>The first file has its ready name, the folder has not; the step begins anew and the other half does not stay.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Step5_KilledBetweenAlertsJsonAndTheFolderOfPictures()
    {
        var windows = await RunDrawnAsync();
        var (frames, part) = (Data.AlertFrames(Bench.First), ReadyFile.Part(Data.AlertFrames(Bench.First)));
        Directory.Move(frames, part);
        File.WriteAllText(Path.Combine(part, "000002.jpg"), "a picture of the interrupted attempt");
        using (var database = Database.Open(Data, bench.Folder.Clock))
            database.Write(_ => database.Connection.Execute("UPDATE steps SET state = 'Running', begun = 1, finished_at = NULL WHERE name = 'AlertWindows'"));

        await RunAsync(windows);
        Assert.AreEqual(StepState.Done, bench.Step(StepName.AlertWindows).State);
        AssertDrawnWindow();
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Recording(Bench.First)).Where(f => f.Contains(".part") || f.Contains(".unknown")));
    }

    private void AssertDrawnWindow()
    {
        Assert.AreEqual("""[{"start": 4, "end": 8, "frame": "000004.jpg"}]""", File.ReadAllText(Data.Alerts(Bench.First)));
        Assert.AreEqual("000004.jpg", Path.GetFileName(Directory.GetFiles(Data.AlertFrames(Bench.First)).Single()));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
    }

    private async Task<AlertWindowsStep> RunDrawnAsync(AlertWindowsStep? step = null, string profile = Profile)
    {
        // Letters are drawn as boxes 24 points high with a dash before the last three; shown from 4 s to 8 s.
        var line = string.Concat(new[] { 800, 830, 860, 890, 990, 1020, 1050, 1080 }.Select(x => $",drawbox={x}:36:20:24:white:fill:enable='between(t,4,7.99)'"))
            + ",drawbox=940:46:11:4:white:fill:enable='between(t,4,7.99)'";
        using var drawn = new DrawnVideo();
        var video = drawn.PathOf("source.mp4");
        await DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-f", "lavfi", "-i", $"color=c=0x202020:s=1920x1080:r=10:d=14{line}",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "20", "-pix_fmt", "yuv420p", video], TestContext.CancellationToken);
        bench.Behaviors.Remove(StepName.Selection);
        var windows = step ?? new AlertWindowsStep();
        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            File.Copy(video, job.Folder.Video(job.Recording), overwrite: true); // the imitation of the video step left a text there
            return Task.FromResult<StepResult?>(null);
        };
        await bench.FillAsync(profile);
        await RunAsync(windows);
        return windows;
    }

    /// <summary>The answers that cannot be read are halves of a smiley: valid JSON, but not a string.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Step7_NoReadableTextOfADonationIsAFailure(bool isOneReadable)
    {
        bench.Behaviors[StepName.AlertWindows] = (job, _, _) =>
        {
            var frames = ReadyFile.Part(job.Folder.AlertFrames(job.Recording));
            Directory.CreateDirectory(frames);
            foreach (var at in new[] { 10, 20, 30 })
                File.WriteAllText(Path.Combine(frames, $"{at}.jpg"), $"picture {at}");
            File.WriteAllText(ReadyFile.Part(job.Folder.Alerts(job.Recording)), JsonSerializer.Serialize(
                new[] { 10, 20, 30 }.Select(at => new { start = at, end = at + 4, frame = $"{at}.jpg" })));
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        if (isOneReadable)
            fake.Answer("header", Reply("ИМЯ - 250 RUB", $"вторая {Bait}"), has: Picture("picture 20"));
        fake.Answer("header", Reply("ИМЯ - 250 RUB", $"первая {Bait} \\ud83d"));
        await bench.FillAsync(Profile);

        await RunAsync(new AlertTextsStep(), code: isOneReadable ? 0 : 1);

        var step = bench.Step(StepName.AlertTexts);
        Assert.AreEqual(isOneReadable ? (StepState.Done, 1L) : (StepState.Failed, 3L), (step.State, step.Attempts));
        if (isOneReadable)
            Assert.AreEqual("24 25", Marked);
        else
            Assert.Contains("окна доната — 3 из 3", step.Reason!);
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
