using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Llm;

/// <summary>
/// STEP-6, STEP-7: the questions of one step and answers.jsonl, to which every answer is written at once. A question with a
/// readable answer is never asked again. Several questions may be asked at the same time.
/// </summary>
public sealed class Answers : IDisposable
{
    private const double AgainTemperature = 0.2;

    private static readonly JsonSerializerOptions Options = new(Journal.Json)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    private readonly Lock gate = new();
    private readonly StepJob job;
    private readonly StepName step;
    private readonly string model;
    private readonly (int Slots, int Tokens) window;
    private readonly bool isOnce;
    private readonly Func<Question, double, long, CancellationToken, Task<string>> ask;
    private readonly Dictionary<string, List<Row>> known;
    private readonly Dictionary<string, (int Asked, int Bad)> counts = [];
    private readonly FileStream file;

    /// <param name="Kind">What the question is about; shown in `status`.</param>
    /// <param name="Step">Null in the files written before 26.12.2026, as is <paramref name="By"/>.</param>
    /// <param name="By">The model and the version of the questions: `status` counts only the last ones.</param>
    private sealed record Row(string Key, string Kind, long Round, double Temperature, long Seed, bool Readable, string Reply,
        string? Step = null, string? By = null);

    /// <param name="step">Whose questions they are; it and the file of the model are parts of the key.</param>
    /// <param name="window">Questions at once and tokens for each, when not those of the selection: a part of the key too.</param>
    /// <param name="isOnce">An unreadable answer stays one: a new round does not ask again with another temperature.</param>
    public Answers(StepJob job, StepName step, string model, Func<Question, double, long, CancellationToken, Task<string>> ask,
        (int Slots, int Tokens)? window = null, bool isOnce = false)
    {
        (this.job, this.step, this.model, this.ask) = (job, step, Path.GetFileName(model), ask);
        (this.window, this.isOnce) = (window ?? (LlamaStart.Slots, LlamaStart.SlotTokens), isOnce);
        var path = job.Folder.Answers(job.Recording);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var rows = Read(path);
        known = rows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.ToList());
        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        // The last line was torn by a crash: closed, so that the next one does not stick to it.
        if (file.Length > 0 && file.Seek(-1, SeekOrigin.End) >= 0 && file.ReadByte() != '\n')
            file.WriteByte((byte)'\n');
        if (job.Round == 0)
            job.BeginRound(rows.Select(r => r.Round).DefaultIfEmpty(0).Max() + 1);
    }

    /// <summary>There is a readable answer: the model is not needed for this question.</summary>
    public bool IsAnswered(Question question) => known.GetValueOrDefault(Key(question), []).Exists(r => r.Readable);

    /// <returns>Null: there is an answer, but it is not readable, and in this round it is not asked again.</returns>
    public async Task<string?> AskAsync(string kind, Question question, Func<string, bool> isReadable, CancellationToken cancel)
    {
        var key = Key(question);
        int before;
        lock (gate)
        {
            var rows = known.GetValueOrDefault(key, []);
            if (rows.Find(r => r.Readable) is { } good)
                return Counted(kind, good.Reply);
            if (rows.Exists(r => isOnce || r.Round == job.Round))
                return Counted(kind, null);
            before = rows.Count;
        }

        // shortcut: the same question asked twice at the same moment goes to the model twice (1 of 1,525 in the real run), and both
        // answers are kept; share one task by key if such questions become frequent.
        var (temperature, seed) = (before == 0 ? 0 : AgainTemperature, 1 + before);
        var reply = await ask(question, temperature, seed, cancel);
        var row = new Row(key, kind, job.Round, temperature, seed, isReadable(reply), reply,
            step.ToString(), $"{model} {Prompts.Version}");
        lock (gate)
        {
            file.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(row, Options) + "\n"));
            file.Flush(flushToDisk: true);
            if (!known.TryAdd(key, [row]))
                known[key].Add(row);
            if (before == 0 || row.Readable)
                job.Advanced();
            return Counted(kind, row.Readable ? reply : null);
        }
    }

    /// <summary>All of one kind, as many at a time as the server takes; the answers are in the order of the questions.</summary>
    public async Task<string?[]> AskAllAsync(string kind, IReadOnlyList<Question> questions, Func<string, bool> isReadable, CancellationToken cancel)
    {
        var replies = new string?[questions.Count];
        await Parallel.ForAsync(0, questions.Count, new ParallelOptions { MaxDegreeOfParallelism = LlamaStart.Slots, CancellationToken = cancel },
            async (n, stop) => replies[n] = await AskAsync(kind, questions[n], isReadable, stop));
        return replies;
    }

    /// <summary>Unreadable answers of this kind among those the step has asked for.</summary>
    public int Bad(string kind) => counts.GetValueOrDefault(kind).Bad;

    /// <summary>Null, or the end of the attempt: too many answers of this kind are not readable.</summary>
    /// <param name="isPass">The first or the second pass: they decide what is chosen, so less is forgiven.</param>
    public StepResult.Failed? TooManyBad(string kind, bool isPass) =>
        counts.GetValueOrDefault(kind) is var (asked, bad) && AreTooMany(asked, bad, isPass)
            ? new StepResult.Failed($"ответы модели не разобраны: {kind} — {bad} из {asked}", NewRound: true)
            : null;

    internal static bool AreTooMany(int asked, int bad, bool isPass) => bad > 0
        && (asked >= 20 ? bad * 10 > asked : isPass ? bad * 2 >= asked : asked >= 3 && bad == asked);

    /// <summary>
    /// For `status`: the share of unreadable answers by kind; null when all of them are readable. Answers to former questions or
    /// of a former model are not counted.
    /// </summary>
    // shortcut: "former" is all that differs from the last answer of the step; a return to an earlier model, all of whose answers
    // are saved, shows the share of the later one. If that matters, keep the model of the last start in the base.
    public static string? Unreadable(string path)
    {
        var kinds = Read(path).GroupBy(r => r.Step).SelectMany(s => s.Where(r => r.By == s.Last().By)).GroupBy(r => r.Kind)
            .Select(k => (k.Key, Asked: k.Select(r => r.Key).Distinct().Count(),
                Good: k.Where(r => r.Readable).Select(r => r.Key).Distinct().Count()))
            .Where(k => k.Good < k.Asked).Select(k => $"{k.Key} — {k.Asked - k.Good} из {k.Asked}").ToList();
        return kinds.Count == 0 ? null : string.Join(", ", kinds);
    }

    public void Dispose() => file.Dispose();

    private string? Counted(string kind, string? reply)
    {
        var (asked, bad) = counts.GetValueOrDefault(kind);
        counts[kind] = (asked + 1, bad + (reply is null ? 1 : 0));
        return reply;
    }

    /// <summary>Everything the answer depends on, but the temperature, the seed and the round.</summary>
    // shortcut: a model is known by the name of its file, so another one under the same name gets the old answers; the size is not
    // here because it would make every saved answer unknown. Add it when the key has to change anyway.
    private string Key(Question question) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object[]
    {
        step.ToString(), question.System, question.User, question.Schema, question.MaxTokens, model,
        window.Slots, window.Tokens,
    })));

    /// <summary>Lines of another kind and a torn one are passed over.</summary>
    private static List<Row> Read(string path)
    {
        if (!File.Exists(path))
            return [];
        // `status` reads while `run` writes.
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var rows = new List<Row>();
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize<Row>(line, Options) is { } row)
                    rows.Add(row);
            }
            catch (JsonException)
            {
            }
        }

        return rows;
    }
}
