using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Tests.Llm;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>SAFE-4, SAFE-5: the real part in the real loop. The worker is real; the model, the recognition and ffmpeg are imitations.</summary>
[TestClass]
public sealed class SpeechCheckTests : IDisposable
{
    // On the PC of the developer the libraries are only in the environment of the worker (CI-6).
    private const string WorkerPython = @"C:\dev\clipforge-data\tools\worker-venv\Scripts\python.exe";
    private const string Quiet = "обычная болтовня про игру", Fruit = "завтра спрячу все твои яблоки", Plum = "сливы сами себя не съедят";
    private const string Nothing = """{"profanity": false, "findings": []}""", None = """{"findings": [{"quote": "обычная болтовня", "about": "", "category": "none"}]}""";

    private readonly Bench bench = new();
    private readonly FakeLlama fake = new();
    private readonly string stubs;
    private string first = Quiet; // what the recording says in both clips

    public SpeechCheckTests()
    {
        stubs = Directory.CreateDirectory(Path.Combine(Data.Root, "stubs")).FullName;
        // ffmpeg writes a second of silence and the name of the clip; the recognition says what stands in the file of this name.
        File.WriteAllText(Path.Combine(stubs, "ffmpeg.py"), """
            import pathlib, sys
            pathlib.Path(sys.argv[-1]).write_bytes(bytes(32000))
            pathlib.Path(__file__).with_name("now").write_text(pathlib.Path(sys.argv[sys.argv.index("-i") + 1]).stem)
            """);
        File.WriteAllText(Path.Combine(stubs, "faster_whisper.py"), """
            import os, pathlib, sys
            from types import SimpleNamespace as New
            here = pathlib.Path(__file__).parent
            with open(here / "starts", "a") as file:
                file.write("x")
            VadOptions = lambda **settings: settings
            get_speech_timestamps = lambda audio, options: [{"start": 16000, "end": 16000 * 11}]
            sys.modules["faster_whisper.vad"] = sys.modules[__name__]
            WhisperModel = lambda *args, **settings: None
            class BatchedInferencePipeline:
                def __init__(self, model): pass
                def transcribe(self, audio, **settings):
                    said = here / (here / "now").read_text()
                    said = said if said.exists() else here / "said"
                    text = said.read_text(encoding="utf-8")
                    if text == "dies":
                        os._exit(7)
                    return [New(start=1, end=11, text=f" {text}")] if text else [], None
            """);
        var python = Path.Combine(Data.Root, "python.cmd");
        var real = File.Exists(WorkerPython) ? WorkerPython : FakeStep.Python;
        File.WriteAllText(python, $"@set PYTHONPATH={stubs}\r\n@\"{real}\" %*\r\n");
        var ffmpeg = Path.Combine(Data.Root, "ffmpeg.cmd");
        File.WriteAllText(ffmpeg, $"@\"{real}\" \"{Path.Combine(stubs, "ffmpeg.py")}\" %*\r\n");
        File.WriteAllText(Settings, JsonSerializer.Serialize(new
        {
            python,
            ffmpeg,
            whisper = Directory.CreateDirectory(Path.Combine(Data.Root, "whisper")).FullName,
            llama_server = fake.Program,
            speech_check_model = fake.Model,
        }));
        Say(Quiet);

        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            // The clips are 100…130 and 500…530; a word a second, the last one is over the border.
            string Line(int at) => JsonSerializer.Serialize(new
            {
                words = first.Split(' ').Select((w, n) => new { s = at + 10.0 + n, e = at + 10.5 + n, w })
                    .Append(new { s = at + 29.8, e = at + 30.2, w = "чужое" }),
            });
            File.WriteAllLines(ReadyFile.Part(job.Folder.Transcript(job.Recording)), [Line(100), Line(500)]);
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        bench.Behaviors[StepName.Layout] = (job, _, _) =>
        {
            var start = job.Database.Connection.Scalar<double>("SELECT start_s FROM clips WHERE id = $id", ("$id", job.Clip.ToString()));
            var file = ReadyFile.Part(job.Folder.Sheet(job.Recording, job.Clip));
            File.WriteAllText(file, new EditList(1, job.Clip, start, start + 30, [new(start, start + 30, SceneKind.Screen)], [], Style.Load()).ToJson());
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
    }

    public TestContext TestContext { get; set; } = null!;
    private DataFolder Data => bench.Folder.Data;
    private string Settings => Path.Combine(Data.Root, "settings.json");
    private int Starts => File.Exists(Path.Combine(stubs, "starts")) ? File.ReadAllText(Path.Combine(stubs, "starts")).Length : 0;
    private List<Guid> Ids => bench.Look(d => d.Connection.Query("SELECT id FROM clips ORDER BY rowid", r => r.GetGuid(0)));
    private string States => bench.Look(d => string.Join(' ', Ids.Select(c => ClipStates.Find(d.Connection, c).State)));

    public void Dispose()
    {
        bench.Dispose();
        fake.Dispose();
    }

    private void Say(string second, string file = "said") => File.WriteAllText(Path.Combine(stubs, file), second);

    private static string Danger(string quote, string category) => JsonSerializer.Serialize(new { findings = new[] { new { quote, about = "", category } } });

    private async Task<string> RunAsync(int code = 0)
    {
        using var output = new StringWriter();
        var checks = CheckStep.All([.. new[] { CheckPart.File, CheckPart.Subtitles, CheckPart.Frames, CheckPart.Donations }.Select(p => new ImitationCheck(p, bench)), new SpeechCheck()]);
        var around = bench.Around with { Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep), .. checks] };
        Assert.AreEqual(code, await Commands.RunAsync(["run"], Data.Root, output, CancellationToken.None, around), output.ToString());
        foreach (var said in new[] { output.ToString() }.Concat(Directory.EnumerateFiles(Data.Logs).Select(File.ReadAllText)))
            Assert.IsFalse(said.Contains("яблоки") || said.Contains("сливы") || said.Contains("болтовня"), "LOG-2");
        return output.ToString();
    }

    private string Found(Guid clip)
    {
        var verdict = bench.Look(d => ClipStates.Find(d.Connection, clip)).Verdict!;
        return string.Join("; ", verdict.Reasons.Concat(verdict.Notes).Where(f => f.Part == CheckPart.Speech).Select(ClipWords.Of));
    }

    /// <summary>The first text has a word a second from 10 s on, the second is one piece from 1 s to 11 s.</summary>
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(Quiet, Quiet, "Waiting", "")]
    [DataRow(Fruit, Quiet, "Refused", "Опасная фраза в речи, 0:11: «спрячу все твои». Похоже на угрозу")]
    [DataRow(Quiet, Fruit, "Refused", "Опасная фраза в речи, 0:03: «спрячу все твои». Похоже на угрозу")]
    [DataRow(Quiet, Plum, "Waiting", "Возможно, намёк, 0:01: «сливы сами». Похоже на травлю по признаку")]
    [DataRow(Plum, "", "Waiting", "Возможно, намёк, 0:10: «сливы сами». Похоже на травлю по признаку")]
    [DataRow(Fruit, Plum, "Refused", "Опасная фраза в речи, 0:11: «спрячу все твои». Похоже на угрозу; Возможно, намёк, 0:01: «сливы сами». Похоже на травлю по признаку")]
    [DataRow("", "", "Waiting", "")]
    public async Task Safe4_BothTextsAndBothQuestions(string inRecording, string inClip, string state, string words)
    {
        first = inRecording;
        Say(inClip);
        fake.Answer("profanity", Danger("Спрячу всё твои!", "violence"), has: "яблоки").Answer("profanity", Nothing)
            .Answer("findings", Danger("сливы сами", "slur"), has: "сливы").Answer("findings", None);
        await bench.FillAsync();
        await RunAsync();
        Assert.AreEqual($"{state} {state}", States);
        Assert.AreEqual(words, Found(Ids[0]));
        Assert.AreEqual(words, Found(Ids[1]));
        Assert.AreEqual(1, Starts); // CHK-1: once for both clips

        var asked = fake.Requests();
        Assert.HasCount(new[] { inRecording, inClip }.Where(t => t != "").Distinct().Count() * 2, asked); // the second clip says the same
        if (asked.Count == 0)
            return;
        CollectionAssert.IsSubsetOf(new[] { "8192", "1" }, fake.Arguments); // the window of the measured run
        Assert.IsTrue(fake.IsClosed);
        foreach (var request in asked)
        {
            var body = request.GetProperty("body");
            var (question, schema) = request.GetProperty("kind").GetString() == "profanity"
                ? (SpeechQuestions.First, SpeechQuestions.FirstSchema) : (SpeechQuestions.Second, SpeechQuestions.SecondSchema);
            Assert.AreEqual((question, 400, 0.0, 1), (body.GetProperty("messages")[0].GetProperty("content").GetString()!, body.GetProperty("max_tokens").GetInt32(),
                body.GetProperty("temperature").GetDouble(), FakeLlama.Seed(request)));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(schema), JsonNode.Parse(body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetRawText())));
            Assert.IsTrue(FakeLlama.User(request) is var text && (text == inRecording || text == inClip), "only the text inside the clip");
        }
    }

    /// <summary>A failure of the model is never "nothing found"; after it only what is missing is done.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Safe4_AFailureOfTheModelIsNotAResult_AndStep6_NothingIsDoneTwice()
    {
        await bench.FillAsync();
        fake.Answer("profanity", Nothing).Answer("findings", None, code: 500);
        await RunAsync(1);
        Assert.AreEqual("Checking Checking", States);
        Assert.Contains("сервер модели ответил кодом 500", bench.Row().CheckErrors[0].Reason!);
        Assert.AreEqual((1, 1), (Starts, fake.Requests("profanity").Count));

        fake.Forget();
        fake.Answer("findings", None);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States);
        Assert.AreEqual((1, 1), (Starts, fake.Requests("profanity").Count));
        Assert.DoesNotContain(Path.Combine("second", $"{Ids[0]}"), (await bench.DoAsync("status")).Output); // FILE-4: no stranger
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Chk6_AClipTheRecognitionDiesOnDoesNotHoldTheOther()
    {
        await bench.FillAsync();
        fake.Answer("profanity", Nothing).Answer("findings", None);
        bench.Behaviors[StepName.CheckFrames] = (_, _, _) =>
        {
            Say("dies", $"{Ids[0]}");
            return Task.FromResult<StepResult?>(null);
        };
        await RunAsync(1);
        Assert.AreEqual("Checking Waiting", States);
        Assert.AreEqual(3, Starts);
        Assert.Contains("программа закончилась с кодом 7", bench.Row().CheckErrors.Single().Reason!);
    }

    /// <summary>CLIP-3: the second transcript is of one file.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Safe4_AnotherFileIsHeardAgain()
    {
        await bench.FillAsync();
        fake.Answer("profanity", Danger("спрячу все", "violence"), has: "яблоки").Answer("profanity", Nothing).Answer("findings", None);
        await RunAsync();
        Say(Fruit);
        File.WriteAllText(Data.Clip(Ids[0]), "другой файл");
        using (var database = bench.Folder.Open())
            Assert.IsFalse(ClipStates.CompareFile(database, Ids[0]));
        await RunAsync();
        Assert.AreEqual("Refused Waiting", States);
        Assert.AreEqual(2, Starts);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Step3_WithoutThePathOfTheModelNothingIsStarted()
    {
        await bench.FillAsync();
        var settings = JsonNode.Parse(File.ReadAllText(Settings))!.AsObject();
        settings.Remove("speech_check_model");
        File.WriteAllText(Settings, settings.ToJsonString());
        await RunAsync(1);
        Assert.AreEqual(("Checking Checking", 0), (States, Starts));
        Assert.Contains("в settings.json нет пути speech_check_model", bench.Row().CheckErrors[0].Reason!);
    }

    [TestMethod]
    [DataRow(Fruit, "спрячу все", "violence", "Опасная фраза в речи, 0:01: «спрячу все». Похоже на угрозу", "Возможно, намёк, 0:01: «спрячу все». Похоже на угрозу")]
    [DataRow(Fruit, "все спрячу", "other",
        "Сомнение: программе показалось, что в речи есть другая запрещённая тема, но точной фразы в речи не нашлось. Послушайте сами",
        "Возможно, намёк: программе показалось, что в речи есть другая запрещённая тема, но точной фразы в речи не нашлось")]
    [DataRow(Fruit, "", "self_harm",
        "Сомнение: программе показалось, что в речи есть призыв навредить себе, но точной фразы в речи не нашлось. Послушайте сами",
        "Возможно, намёк: программе показалось, что в речи есть призыв навредить себе, но точной фразы в речи не нашлось")]
    [DataRow(Fruit, "спрячу все", "none", "", "")]
    [DataRow(Fruit, "спрячу все", "новая", "Проверить не получилось: речь", "Проверить речь на намёки не получилось")]
    [DataRow(Fruit, null, "violence", "Проверить не получилось: речь", "Проверить речь на намёки не получилось")]
    public void Safe5_TheWords(string text, string? quote, string category, string rejects, string marks)
    {
        var spoken = new SpokenText([.. text.Split(' ').Select((w, n) => new Spoken(n, n + 0.5, w))]);
        string Said(FindingKind found, FindingKind otherwise) => string.Join("; ", SpeechCheck.Judge(Danger(quote!, category), spoken, found, otherwise).Select(ClipWords.Of));
        Assert.AreEqual(rejects, Said(FindingKind.Refusal, FindingKind.Doubt));
        Assert.AreEqual(marks, Said(FindingKind.Note, FindingKind.Note));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("не знаю")]
    [DataRow("""{"findings": [{"quote": "раз", "cate""")] // cut at 400 tokens
    [DataRow("""{"profanity": true}""")]
    [DataRow("""{"findings": {}}""")]
    [DataRow("""{"findings": [1]}""")]
    [DataRow(null)]
    public void Safe5_AnUnreadableAnswerIsADoubtOrAMark(string? reply)
    {
        var spoken = new SpokenText([new(0, 1, "раз")]);
        Assert.AreEqual(new(CheckPart.Speech, FindingCategory.Unreadable, FindingKind.Doubt), SpeechCheck.Judge(reply, spoken, FindingKind.Refusal, FindingKind.Doubt).Single());
        Assert.AreEqual(new(CheckPart.Speech, FindingCategory.Unreadable, FindingKind.Note), SpeechCheck.Judge(reply, spoken, FindingKind.Note, FindingKind.Note).Single());
    }

    [TestMethod]
    public void Safe5_TheWorstOfTwoTexts_AndAMarkDoesNotRepeat()
    {
        static Finding Of(FindingCategory category, FindingKind kind, double? from = null) => new(CheckPart.Speech, category, kind, from);
        var (threat, drugs, hate) = (FindingCategory.Threat, FindingCategory.Drugs, FindingCategory.Hate);
        var merged = SpeechCheck.Merged(
            [Of(threat, FindingKind.Doubt), Of(threat, FindingKind.Refusal, 10), Of(threat, FindingKind.Refusal, 11), Of(threat, FindingKind.Refusal, 20), Of(drugs, FindingKind.Doubt), Of(drugs, FindingKind.Doubt)],
            [Of(threat, FindingKind.Note, 40), Of(drugs, FindingKind.Note, 5), Of(hate, FindingKind.Note), Of(hate, FindingKind.Note, 7)]);
        CollectionAssert.AreEqual(new[] { Of(threat, FindingKind.Refusal, 10), Of(threat, FindingKind.Refusal, 20), Of(drugs, FindingKind.Doubt), Of(hate, FindingKind.Note, 7) }, merged.ToArray());
    }

    /// <summary>The measured run is worth something only for the very same questions, settings and rule of the phrase (QP-1).</summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task Qp1_EverythingIsAsMeasured()
    {
        const string script = """
            import json, random, sys
            sys.path.insert(0, sys.argv[1])
            import qp1_speech2 as two
            q, p, s, lang = two.q, two.p, two.s, two.p.lang
            assert s.digest(q.VARIANTS) == q.FROZEN["request"] and s.digest(two.VARIANTS) == two.FROZEN["requests"]
            rnd, cases = random.Random(1), []
            for n in range(3000):
                text = [rnd.choice("раз Два, три ёж - Еж! x1".split(" ")) for _ in range(rnd.randint(0, 14))]
                at = rnd.randint(0, 9)
                quote = text[at:at + rnd.randint(0, 12)]
                for _ in range(rnd.randint(0, 3)):
                    if quote:
                        quote[rnd.randrange(len(quote))] = rnd.choice(["раз", "", "три два"])
                text, quote = " ".join(text), " ".join(quote)
                cases.append([quote, text, p.in_speech(quote, text)])
            print(json.dumps({"first": q.VARIANTS["safe3"], "second": two.VARIANTS["second"], "cases": cases, "model": s.FILES[s.LLM].name,
                              "way": {"compute": lang.COMPUTE, "batch": lang.BATCH, **lang.VARIANTS["auto"], "vad": lang.VAD, "sha256": None}}))
            """;
        var file = Path.Combine(Data.Root, "probe.py");
        File.WriteAllText(file, script);
        var start = new ProcessStartInfo(FakeStep.Python, ["-X", "utf8", file, Path.Combine(FakeStep.Worker, "..", "stage04")]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var (output, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await errors);
        var probe = JsonDocument.Parse(await output).RootElement;

        foreach (var (name, question, schema) in new[] { ("first", SpeechQuestions.First, SpeechQuestions.FirstSchema), ("second", SpeechQuestions.Second, SpeechQuestions.SecondSchema) })
        {
            Assert.AreEqual(probe.GetProperty(name)[0].GetString(), question);
            // As texts: the order of the keys is the order the model answers in.
            Assert.AreEqual(JsonSerializer.Serialize(probe.GetProperty(name)[1]), JsonSerializer.Serialize(JsonDocument.Parse(schema).RootElement));
        }

        Assert.AreEqual(JsonSerializer.Serialize(probe.GetProperty("way")), SecondTranscript.Way);
        var cases = probe.GetProperty("cases").EnumerateArray().ToList();
        Assert.IsTrue(cases.Count(c => c[2].GetBoolean()) is > 300 and < 2700);
        foreach (var one in cases)
        {
            var (quote, text) = (one[0].GetString()!, one[1].GetString()!);
            Assert.AreEqual(one[2].GetBoolean(), new SpokenText([new(0, 1, text)]).Find(quote) is not null, $"«{quote}» in «{text}»");
        }
    }

    /// <summary>
    /// The real models, only by hand: CLIPFORGE_LIVE_COPY is a COPY of a data folder whose recordings are all finished and have clips from before
    /// the check. Everything found is in the base of the copy; here are the states and the kinds only (LOG-2).
    /// </summary>
    [TestMethod]
    public async Task Live_ClipsOfACopy()
    {
        if (DataFolder.Given(Environment.GetEnvironmentVariable("CLIPFORGE_LIVE_COPY")) is not { } copy)
            return;
        var clock = Stopwatch.StartNew();
        using (var database = Database.Open(copy, TimeProvider.System))
            foreach (var recording in database.Connection.Query("SELECT id FROM recordings", r => r.GetString(0)))
                ClipStates.AskCheck(database, recording);
        using var output = new StringWriter();
        var code = await Commands.RunAsync(["run"], copy.Root, output, CancellationToken.None);
        using var read = Database.OpenToRead(copy, TimeProvider.System)!;
        foreach (var clip in read.Connection.Query("SELECT id FROM clips WHERE state IN ('Checking', 'Doubt', 'Refused')", r => r.GetGuid(0)))
            TestContext.WriteLine($"{ClipStates.Find(read.Connection, clip).State}: " + string.Join(", ", ClipChecks.Read(read.Connection, clip)
                .Where(a => a.Part == CheckPart.Speech).SelectMany(a => a.Findings.Select(f => $"{f.Kind} {f.Category}").Append(a.Error ?? "ответ есть"))));
        TestContext.WriteLine($"{clock.Elapsed.TotalSeconds:0} s, code {code}");
        Assert.AreEqual(0, code);
    }

    [TestMethod]
    [DataRow("раз два три четыре", "два раз три четыре", "", 0.0, 0.0, false)]
    [DataRow("ну раз два сто четыре пять да", "раз два три четыре пять", "раз два сто четыре пять", 1.0, 5.5, true)]
    [DataRow("ну раз два четыре пять да", "раз два три четыре пять", "раз два четыре пять", 1.0, 4.5, true)]
    [DataRow("раз два сто четыре раз два три четыре", "раз два три четыре", "раз два три четыре", 4.0, 7.5, true)]
    [DataRow("раз, Ёж! Два", "еж", "Ёж", 1.0, 1.33, true)]
    public void Safe5_ThePlaceAndTheWordsOfTheTranscript(string text, string quote, string phrase, double from, double to, bool isFound)
    {
        var found = new SpokenText([.. text.Split(' ').Select((w, n) => new Spoken(n, n + 0.5, w))]).Find(quote);
        Assert.AreEqual(isFound ? (from, to, phrase) : null, found);
    }
}
