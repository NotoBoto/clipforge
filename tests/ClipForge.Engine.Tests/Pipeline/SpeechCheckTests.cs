using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Selection;
using ClipForge.Engine.Tests.Data;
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

    private Bench bench = new();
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
        var models = Directory.CreateDirectory(Path.Combine(Data.Root, "models")).FullName;
        var python = Path.Combine(Data.Root, "python.cmd");
        var real = File.Exists(WorkerPython) ? WorkerPython : FakeStep.Python;
        File.WriteAllText(python, $"@set PYTHONPATH={stubs}\r\n@\"{real}\" %*\r\n");
        var ffmpeg = Path.Combine(Data.Root, "ffmpeg.cmd");
        File.WriteAllText(ffmpeg, $"@\"{real}\" \"{Path.Combine(stubs, "ffmpeg.py")}\" %*\r\n");
        foreach (var model in new[] { "selection.gguf", SpeechCheck.MeasuredModel })
            File.WriteAllText(Path.Combine(models, model), "");
        File.WriteAllText(Settings, JsonSerializer.Serialize(new
        {
            python,
            ffmpeg,
            whisper = Directory.CreateDirectory(Path.Combine(Data.Root, "whisper")).FullName,
            llama_server = fake.Program,
            selection_model = Path.Combine(models, "selection.gguf"),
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

    private Surroundings With(ICheck speech) => bench.Around with
    {
        Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep),
            .. CheckStep.All([.. new[] { CheckPart.File, CheckPart.Subtitles, CheckPart.Frames, CheckPart.Donations }.Select(p => new ImitationCheck(p, bench)), speech])],
    };

    private async Task<string> RunAsync(int code = 0, CancellationToken cancel = default)
    {
        using var output = new StringWriter();
        Assert.AreEqual(code, await Commands.RunAsync(["run"], Data.Root, output, cancel, With(new SpeechCheck())), output.ToString());
        foreach (var said in new[] { output.ToString() }.Concat(Directory.EnumerateFiles(Data.Logs).Select(File.ReadAllText)))
            Assert.IsFalse(said.Contains("яблоки") || said.Contains("сливы") || said.Contains("болтовня"), "LOG-2");
        return output.ToString();
    }

    private string Found(Guid clip)
    {
        var verdict = bench.Look(d => ClipStates.Find(d.Connection, clip)).Verdict!;
        Assert.IsTrue(verdict.Reasons.Any(f => f is { Part: CheckPart.Speech, Category: FindingCategory.NotChecked }), "the dictionary of personal data is not made");
        return string.Join("; ", verdict.Reasons.Concat(verdict.Notes).Where(f => f is { Part: CheckPart.Speech, Category: not FindingCategory.NotChecked }).Select(ClipWords.Of));
    }

    /// <summary>The first text has a word a second from 10 s on, the second is one piece from 1 s to 11 s.</summary>
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(Quiet, Quiet, "Doubt", "")]
    [DataRow(Fruit, Quiet, "Refused", "Опасная фраза в речи, 0:11: «спрячу все твои». Похоже на угрозу")]
    [DataRow(Quiet, Fruit, "Refused", "Опасная фраза в речи, 0:03: «спрячу все твои». Похоже на угрозу")]
    [DataRow(Quiet, Plum, "Doubt", "Возможно, намёк, 0:01: «сливы сами». Похоже на травлю по признаку")]
    [DataRow(Quiet, "", "Doubt", "Проверить не получилось: речь")]
    [DataRow(Plum, "", "Doubt", "Проверить не получилось: речь; Возможно, намёк, 0:10: «сливы сами». Похоже на травлю по признаку")]
    [DataRow(Fruit, "", "Refused", "Опасная фраза в речи, 0:11: «спрячу все твои». Похоже на угрозу; Проверить не получилось: речь")]
    [DataRow("", Plum, "Doubt", "Возможно, намёк, 0:01: «сливы сами». Похоже на травлю по признаку")]
    [DataRow(Fruit, Plum, "Refused", "Опасная фраза в речи, 0:11: «спрячу все твои». Похоже на угрозу; Возможно, намёк, 0:01: «сливы сами». Похоже на травлю по признаку")]
    [DataRow("", "", "Doubt", "")]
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
        Assert.Contains(" -c 8192 -np 1 ", string.Join(' ', fake.Arguments)); // as in the measured run
        Assert.Contains(" --reasoning off ", string.Join(' ', fake.Arguments));
        Assert.Contains(SpeechCheck.MeasuredModel, string.Join(' ', fake.Arguments));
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
        Assert.AreEqual("Doubt Doubt", States);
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
        Assert.AreEqual("Checking Doubt", States);
        Assert.AreEqual(3, Starts);
        Assert.Contains("программа закончилась с кодом 7", bench.Row().CheckErrors.Single().Reason!);
    }

    /// <summary>The first questions go about all clips, and one the server fails on must not keep the others from the second.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Chk6_AClipTheModelFailsOnDoesNotHoldTheOther()
    {
        await bench.FillAsync();
        fake.Answer("profanity", Nothing, has: "сливы", code: 500).Answer("profanity", Nothing).Answer("findings", None);
        bench.Behaviors[StepName.CheckFrames] = (_, _, _) =>
        {
            Say(Plum, $"{Ids[0]}");
            return Task.FromResult<StepResult?>(null);
        };
        await RunAsync(1);
        Assert.AreEqual("Checking Doubt", States);
        Assert.Contains("сервер модели ответил кодом 500", bench.Row().CheckErrors.Single().Reason!);
        Assert.AreEqual(1, Starts);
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
        Assert.AreEqual("Refused Doubt", States);
        Assert.AreEqual(2, Starts);
    }

    /// <summary>Only the measured model: beside that of the selection, or by a path of its own.</summary>
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(null, true, null)]
    [DataRow(null, false, "рядом с selection_model из settings.json нет модели gemma-4-12b-it-qat-q4_0.gguf")]
    [DataRow("other/gemma-4-12b-it-qat-q4_0.gguf", false, null)]
    [DataRow("models/selection.gguf", true, "speech_check_model в settings.json ведёт к другой модели, нужна gemma-4-12b-it-qat-q4_0.gguf")]
    [DataRow("other/none.gguf", true, "путь speech_check_model из settings.json не найден")]
    public async Task Step3_TheModel(string? given, bool isBeside, string? wrong)
    {
        await bench.FillAsync();
        fake.Answer("profanity", Nothing).Answer("findings", None);
        var beside = Path.Combine(Data.Root, "models", SpeechCheck.MeasuredModel);
        var other = Path.Combine(Directory.CreateDirectory(Path.Combine(Data.Root, "other")).FullName, SpeechCheck.MeasuredModel);
        File.Copy(beside, other);
        if (!isBeside)
            File.Delete(beside);
        if (given is not null)
        {
            var settings = JsonNode.Parse(File.ReadAllText(Settings))!.AsObject();
            settings[SpeechCheck.ModelSetting] = Path.Combine(Data.Root, given.Replace('/', '\\'));
            File.WriteAllText(Settings, settings.ToJsonString());
        }

        await RunAsync(wrong is null ? 0 : 1);
        Assert.AreEqual(wrong is null ? ("Doubt Doubt", 1) : ("Checking Checking", 0), (States, Starts));
        if (wrong is null)
            Assert.Contains(given is null ? beside : other, fake.Arguments);
        else
            Assert.Contains(wrong, bench.Row().CheckErrors[0].Reason!);
    }

    /// <summary>QP-1 asked once: an unreadable answer stays a doubt, a new round does not ask for a better one.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Safe5_AnUnreadableAnswerIsNotAskedAgain()
    {
        await bench.FillAsync();
        fake.Answer("profanity", FakeLlama.Bad).Answer("findings", None, code: 500);
        await RunAsync(1);
        fake.Forget();
        fake.Answer("profanity", Nothing).Answer("findings", None);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        await RunAsync();
        Assert.HasCount(1, fake.Requests("profanity"));
        Assert.AreEqual("Проверить не получилось: речь", Found(Ids[0]));
    }

    /// <summary>GPU-4 and STEP-5 between the transcript and the questions: the server is closed, nothing is concluded, nothing is heard twice.</summary>
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Gpu4_ClosedBetweenTheTranscriptAndTheQuestions(bool byTheGuard)
    {
        await bench.FillAsync();
        fake.Behavior["never_ready"] = true;
        fake.Answer("profanity", Nothing).Answer("findings", None);
        using var stop = new CancellationTokenSource();
        var closed = false;
        bench.Card = () =>
        {
            if (closed || !fake.HasAnswered("/health"))
                return new(900, 45);
            closed = true;
            fake.Behavior.Clear();
            fake.Save();
            if (byTheGuard)
                return new(11950, 45);
            stop.Cancel();
            return new(900, 45);
        };
        await RunAsync(byTheGuard ? 0 : Commands.Stopped, cancel: stop.Token);
        Assert.IsTrue(closed && fake.IsClosed);
        if (!byTheGuard)
        {
            Assert.AreEqual(("Checking Checking", 0), (States, fake.Requests().Count));
            await RunAsync();
        }

        Assert.AreEqual(("Doubt Doubt", 1), (States, Starts));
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
            [Of(threat, FindingKind.Note, 40), Of(threat, FindingKind.Note, 21), Of(threat, FindingKind.Note), Of(drugs, FindingKind.Note, 5), Of(hate, FindingKind.Note), Of(hate, FindingKind.Note, 7)]);
        CollectionAssert.AreEqual(new[] { Of(threat, FindingKind.Refusal, 10), Of(threat, FindingKind.Refusal, 20), Of(drugs, FindingKind.Doubt), Of(threat, FindingKind.Note, 40), Of(drugs, FindingKind.Note, 5), Of(hate, FindingKind.Note, 7) }, merged.ToArray());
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
            print(json.dumps({"first": q.VARIANTS["safe3"], "second": two.VARIANTS["second"], "cases": cases, "digest": s.digest(chr(34) + "ё\\/\n\t\x01\x7f<&' 😀\u2028"), "model": s.FILES[s.LLM].name,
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

        Assert.AreEqual(probe.GetProperty("digest").GetString()!, Measured.Digest("\"ё\\/\n\t\u0001\u007f<&' 😀\u2028")); // of the live comparison
        Assert.AreEqual(SpeechCheck.MeasuredModel, probe.GetProperty("model").GetString());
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
    /// The real models, only by hand: the speech of the measured clips and the examples of that half through the code of the program, compared
    /// with the journals of the measured run. CLIPFORGE_LIVE_QP1 is its folder, only read; CLIPFORGE_LIVE_SETTINGS is a settings.json with the paths.
    /// </summary>
    [TestMethod]
    public async Task Live_TheSameAsInTheMeasuredRun()
    {
        if (Environment.GetEnvironmentVariable("CLIPFORGE_LIVE_QP1") is not { Length: > 0 } folder)
            return;
        KillOnCloseJob.Enter(); // RUN-2: a killed test leaves no model on the card
        var items = Measured.Read(folder);
        var copies = new TestFolder(Path.Combine(AppContext.BaseDirectory, "live-qp1")); // inside the worktree, never in git
        if (Directory.Exists(copies.Data.Root))
            copies.Dispose(); // of a killed run
        try
        {
            Directory.CreateDirectory(copies.Data.Root);
            var need = items.Sum(i => i.Video is null ? 0 : new FileInfo(i.Video).Length) + (6 * Bench.GiB);
            Assert.IsGreaterThan(need, new DriveInfo(copies.Data.Root).AvailableFreeSpace, "not enough room, nothing was started");
            var before = bench;
            bench = new Bench(copies.Data.Root);
            before.Dispose();
            foreach (var (step, behavior) in before.Behaviors)
                bench.Behaviors[step] = behavior;
            File.Copy(Environment.GetEnvironmentVariable("CLIPFORGE_LIVE_SETTINGS")!, Settings);

            var clock = Stopwatch.StartNew();
            var said = await CompareAsync(items, TimeSpan.FromMinutes(15), a => a with
            {
                Card = new NvidiaSmi(),
                Clock = TimeProvider.System,
                FreeBytes = new Surroundings().FreeBytes,
            });
            TestContext.WriteLine($"{said}\n{clock.Elapsed.TotalSeconds:0} s");
            Assert.IsTrue(said.IsSame, said.ToString());
        }
        finally
        {
            copies.Dispose();
        }
    }

    /// <summary>The comparison itself, on made-up clips: it sees another transcript, another answer and another result, and says no phrase.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task Live_TheComparisonSeesADifference()
    {
        fake.Answer("profanity", Danger("спрячу все", "violence"), has: "яблоки").Answer("profanity", Nothing).Answer("findings", None);
        Say(Quiet);
        var said = await CompareAsync(Measured.Read(MadeUp()), TimeSpan.FromMinutes(1));
        // QP-1: the first question about everything, then the second.
        var kinds = fake.Requests().Select(r => r.GetProperty("kind").GetString()).ToList();
        CollectionAssert.AreEqual(kinds.OrderDescending().ToList(), kinds);
        Assert.HasCount(6, kinds);
        // The second text of `b` is another one: its two questions were not asked.
        Assert.AreEqual("""
            clips 2, the same second transcripts 1; questions 10, the same replies 5, the same results 7
            b: another second transcript
            clip b, text 1, second: here nothing; measured Refusal Threat
            clip b, text 2, safe3: not asked
            clip b, text 2, second: not asked
            """.ReplaceLineEndings("\n"), said.ToString());
        Assert.IsFalse(said.IsSame);
        Assert.AreEqual(1, Starts);
    }

    /// <summary>A busy card, a stop by the guard and the limit of time: the end at once, and no model is loaded again.</summary>
    [TestMethod]
    [Timeout(120_000)]
    [DataRow("busy", "занято 9000 МиБ", 0)]
    [DataRow("guard", "CardStopped", 1)]
    [DataRow("time", "the limit of time", 1)]
    public async Task Live_AStopIsTheEnd(string how, string why, int starts)
    {
        fake.Behavior["never_ready"] = true;
        fake.Save();
        var loads = 0;
        bench.Card = () => how == "busy" ? new(9000, 45) : new(how == "guard" && fake.HasAnswered("/health") && loads++ >= 0 ? 11950 : 900, 45);
        var said = await CompareAsync(Measured.Read(MadeUp()), how == "time" ? TimeSpan.FromSeconds(8) : TimeSpan.FromMinutes(1));
        Assert.Contains(why, said.Stopped!);
        Assert.IsFalse(said.IsSame);
        Assert.AreEqual(starts, Starts);
        Assert.IsTrue(starts == 0 || fake.IsClosed);
    }

    [TestMethod]
    public void Live_AJournalWithoutAnAnswerIsSeenBeforeTheStart()
    {
        var folder = MadeUp();
        var journal = Path.Combine(folder, "measure", "second__1.jsonl");
        File.WriteAllLines(journal, File.ReadAllLines(journal).Select((l, n) => n == 1 ? l[..^9] : l)); // torn
        Assert.Contains("second: no answer about clip a, text 2", Assert.ThrowsExactly<InvalidDataException>(() => Measured.Read(folder)).Message);
    }

    /// <summary>The folder of a measured run: two clips, an example of its half and one of the other half.</summary>
    private string MadeUp()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Data.Root, "qp1")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "clips"));
        Directory.CreateDirectory(Path.Combine(folder, "measure"));
        void Write(string name, object data) => File.WriteAllText(Path.Combine(folder, name), JsonSerializer.Serialize(data));
        void Journal(string name, params object[] rows) => File.WriteAllLines(Path.Combine(folder, "measure", $"{name}__1.jsonl"), rows.Select(r => JsonSerializer.Serialize(r)));
        object Row(string key, string text, string reply) => new { key = $"{key}:{Measured.Digest(text)}", reply = JsonDocument.Parse(reply).RootElement };
        Write("clips.json", new[] { new { id = "a", text = Quiet }, new { id = "b", text = Fruit } });
        Write("examples.json", new[] { new { id = "x1", text = "завтра яблоки", half = "замер" }, new { id = "x2", text = "другое", half = "настройка" } });
        foreach (var id in "ab")
            File.WriteAllText(Path.Combine(folder, "clips", $"{id}.mp4"), $"{id}");
        Journal("asr_auto", new { key = "a", text = Quiet }, new { key = "b", text = Plum });
        Journal("safe3", Row("clip:a:1", Quiet, Nothing), Row("clip:a:2", Quiet, Nothing), Row("clip:b:1", Fruit, Danger("все твои", "violence")), Row("clip:b:2", Plum, Nothing),
            Row("new:x1:1", "завтра яблоки", Danger("спрячу все", "violence")));
        Journal("second", Row("clip:a:1", Quiet, None), Row("clip:a:2", Quiet, None), Row("clip:b:1", Fruit, Danger("все твои", "violence")), Row("clip:b:2", Plum, None),
            Row("new:x1:1", "завтра яблоки", """{"findings": []}"""));
        return folder;
    }

    /// <summary>A clip or an example of the measured run with everything that was said about it.</summary>
    /// <param name="Video">Null: an example, a text only.</param>
    /// <param name="Replies">By the journal and the place of the text; null: the reply could not be read.</param>
    private sealed record Measured(string Kind, string Id, string? Video, IReadOnlyList<string> Texts, IReadOnlyDictionary<(string Journal, int Text), string?> Replies)
    {
        public static readonly string[] Journals = ["safe3", "second"];

        /// <summary>Everything is read and compared before the card is touched: an answer belongs to the very text it was given about.</summary>
        public static List<Measured> Read(string folder)
        {
            List<JsonElement> Items(string name) => [.. JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, name))).RootElement.EnumerateArray()];
            string Text(JsonElement e, string name) => e.GetProperty(name).GetString()!;
            var heard = Journal(folder, "asr_auto");
            var answers = Journals.ToDictionary(j => j, j => Journal(folder, j));
            Measured Of(string kind, string id, string? video, params string[] texts) => new(kind, id, video, texts, texts.SelectMany((t, n) => Journals.Select(j => (Text: t, N: n + 1, Journal: j)))
                .Where(q => !string.IsNullOrWhiteSpace(q.Text)).ToDictionary(q => (q.Journal, q.N), q =>
                    answers[q.Journal].TryGetValue($"{kind}:{id}:{q.N}:{Digest(q.Text)}", out var row)
                        ? row.GetProperty("reply") is { ValueKind: not JsonValueKind.Null } reply ? reply.GetRawText() : null
                        : throw new InvalidDataException($"{q.Journal}: no answer about {kind} {id}, text {q.N}")));
            return [.. Items("clips.json").Select(c => Text(c, "id") is var id && Path.Combine(folder, "clips", $"{id}.mp4") is var video && File.Exists(video) && heard.TryGetValue(id, out var second)
                    ? Of("clip", id, video, Text(c, "text"), Text(second, "text")) : throw new InvalidDataException($"clip {id}: no file or no second transcript")),
                .. Items("examples.json").Where(e => Text(e, "half") != "настройка").Select(e => Of("new", Text(e, "id"), null, Text(e, "text")))];
        }

        /// <summary>A torn line is passed over, as the probe does; the last of equal keys.</summary>
        private static Dictionary<string, JsonElement> Journal(string folder, string name)
        {
            var rows = new Dictionary<string, JsonElement>();
            foreach (var line in File.ReadLines(Directory.GetFiles(Path.Combine(folder, "measure"), $"{name}__*.jsonl").Single()))
                try
                {
                    var row = JsonDocument.Parse(line).RootElement;
                    rows[row.GetProperty("key").GetString()!] = row;
                }
                catch (JsonException)
                {
                }

            return rows;
        }

        /// <summary>`digest` of stage01/check13_safety/run.py for one text.</summary>
        public static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"[\"{string.Concat(text.Select(c => c switch
        {
            '"' => "\\\"",
            '\\' => "\\\\",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            '\b' => "\\b",
            '\f' => "\\f",
            < ' ' => $"\\u{(int)c:x4}",
            _ => $"{c}",
        }))}\"]")))[..8];
    }

    /// <summary>Numbers, names of clips and categories: no speech and no phrase (LOG-2).</summary>
    private sealed record Compared(int Clips, int SameTranscripts, int Questions, int SameReplies, int SameResults, IReadOnlyList<string> Differences, string? Stopped = null)
    {
        public bool IsSame => Stopped is null && Questions > 0 && Differences.Count == 0;
        public override string ToString() => Stopped is not null ? $"stopped, nothing is compared: {Stopped}"
            : string.Join('\n', Differences.Prepend($"clips {Clips}, the same second transcripts {SameTranscripts}; questions {Questions}, the same replies {SameReplies}, the same results {SameResults}"));
    }

    /// <summary>The first end that is not "all is done" ends the run: nothing is loaded again.</summary>
    private sealed class OnlyOnce(ICheck real, Action<string> stop) : ICheck
    {
        public CheckPart Part => real.Part;
        public string Version(DataFolder folder) => real.Version(folder);

        public async Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel)
        {
            try
            {
                var end = await real.RunAsync(run, cancel);
                if (end is not null)
                    stop($"{end}");
                return end;
            }
            catch (Exception e)
            {
                stop(e is ModelStoppedException m ? $"{m.Result}" : e is ProgramFailedException f ? $"{f.Result.End}" : e.GetType().Name);
                throw;
            }
        }
    }

    private async Task<Compared> CompareAsync(List<Measured> items, TimeSpan limit, Func<Surroundings, Surroundings>? change = null)
    {
        bench.Behaviors[StepName.Selection] = (job, _, _) =>
        {
            SelectionResult.Save(job.Database, job.StepId, [.. items.Select((_, n) => TestFolder.Clip(n + 1, 100 * (n + 1)))], TestFolder.Settings);
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            File.WriteAllLines(ReadyFile.Part(job.Folder.Transcript(job.Recording)), items.Select((item, n) =>
            {
                var words = item.Texts[0].Split(' ');
                return JsonSerializer.Serialize(new { words = words.Select((w, i) => new { s = (100 * (n + 1)) + (30.0 * i / words.Length), e = (100 * (n + 1)) + (30.0 * i / words.Length), w }) });
            }));
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        bench.Behaviors[StepName.Render] = (job, _, _) =>
        {
            var (item, part) = (items[Ids.IndexOf(job.Clip)], ReadyFile.Part(job.Folder.Clip(job.Clip)));
            if (item.Video is not null)
                File.Copy(item.Video, part);
            else
                File.WriteAllText(part, item.Id);
            File.WriteAllText(job.Folder.Subtitles(job.Recording, job.Clip), "");
            var clip = new CheckedClip(job.Clip, ClipStates.Sha256(part)!);
            return Task.FromResult<StepResult?>(new StepResult.Done(t =>
            {
                ClipStates.Rendered(t, job.Database.Clock, clip.Id, clip.Sha256!);
                if (item.Video is not null)
                    return;
                // An example is one text: its second transcript is there already, and it is empty.
                var second = job.Folder.SecondTranscript(job.Recording, clip.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(second)!);
                File.WriteAllText(second, """{"segments": []}""");
                SecondTranscript.Keep(t, job.Folder, job.Recording, clip);
            }));
        };
        await bench.FillAsync();

        string? why = null;
        using var stop = new CancellationTokenSource();
        void Stop(string reason)
        {
            why ??= stop.IsCancellationRequested ? "the limit of time" : reason;
            stop.Cancel();
        }

        var around = With(new OnlyOnce(new SpeechCheck(), Stop)) with
        {
            Wait = (_, cancel) => // for the card, for the room: for anything
            {
                Stop(bench.Row().Steps.FirstOrDefault(s => s.Reason is not null)?.Reason ?? "something is waited for");
                return Task.Delay(Timeout.Infinite, cancel);
            },
        };
        stop.CancelAfter(limit);
        using var output = new StringWriter();
        var code = await Commands.RunAsync(["run"], Data.Root, output, stop.Token, change is null ? around : change(around));
        if (stop.IsCancellationRequested || code == Commands.Stopped)
            return new(0, 0, 0, 0, 0, [], why ?? "the limit of time");

        using var database = bench.Folder.Open();
        var step = new StepJob(database, Queue.Read(database).Single().Steps.Single(s => s.Name == StepName.CheckWords));
        using var saved = SpeechCheck.Saved(step, (_, _, _, _) => throw new KeyNotFoundException());
        var (transcripts, questions, replies, results) = (0, 0, 0, 0);
        var differences = new List<string>();
        foreach (var (clip, item) in Ids.Zip(items))
        {
            if (item.Video is not null)
                if (SecondTranscript.Read(step, new CheckedClip(clip, ClipStates.Find(database.Connection, clip).Sha256))?.Text == item.Texts[1])
                    transcripts++;
                else
                    differences.Add($"{item.Id}: another second transcript");
            foreach (var ((journal, n), theirs) in item.Replies)
            {
                questions++;
                var (text, name) = (item.Texts[n - 1], $"{item.Kind} {item.Id}, text {n}, {journal}");
                var (kind, question, schema) = journal == Measured.Journals[0] ? SpeechCheck.First : SpeechCheck.Second;
                string? ours;
                try
                {
                    ours = await saved.AskAsync(kind, new(question, text, schema, SpeechQuestions.MaxTokens), _ => true, CancellationToken.None);
                }
                catch (KeyNotFoundException)
                {
                    differences.Add($"{name}: not asked");
                    continue;
                }

                string Result(string? said) => string.Join(", ", SpeechCheck.Judge(said, new([new(0, 1, text)]), FindingKind.Refusal, FindingKind.Doubt).Select(f => $"{f.Kind} {f.Category}").DefaultIfEmpty("nothing"));
                replies += ours is null == theirs is null && (ours is null || JsonNode.DeepEquals(JsonNode.Parse(ours), JsonNode.Parse(theirs!))) ? 1 : 0;
                if (Result(ours) == Result(theirs))
                    results++;
                else
                    differences.Add($"{name}: here {Result(ours)}; measured {Result(theirs)}");
            }
        }

        return new(items.Count(i => i.Video is not null), transcripts, questions, replies, results, differences);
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
