using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Checks;

/// <summary>SAFE-3…SAFE-5: the model over the speech of a clip, by the scheme QP-1 has measured. The dictionaries are 4.5а.</summary>
public sealed class SpeechCheck : ICheck
{
    /// <summary>A path in settings.json, only for a model that does not lie beside that of the selection; the server is that of the selection.</summary>
    public const string ModelSetting = "speech_check_model";

    /// <summary>QP-1 has measured this one.</summary>
    internal const string MeasuredModel = "gemma-4-12b-it-qat-q4_0.gguf";

    private const int Slots = 1, Window = 8192; // of the measured run
    private static readonly string[] NoThinking = ["--reasoning", "off"];

    private const double Near = 3; // seconds: one phrase as the two transcripts have it

    public CheckPart Part => CheckPart.Speech;

    public string Version(DataFolder folder) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
        "1", // greater when a rule here changes
        SpeechQuestions.Version, MeasuredModel, $"{Slots} {Window} {string.Join(' ', NoThinking)}", SecondTranscript.Way, Whisper(folder)))))[..12];

    public async Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel)
    {
        var job = run.Job;
        if (SettingsPaths.Missing(job.Folder, "python", "ffmpeg", "whisper", SelectionStep.ServerSetting) is { } wrong)
            return wrong;
        var model = Model(job.Folder);
        var failed = run.Clips.Where(c => ClipChecks.HasBegun(job.Database.Connection, c.Id, Part)).ToHashSet(); // of the last attempt
        // CHK-6: a clip the recognition dies on is not in the way of those already heard.
        var end = await SecondTranscript.HearAsync(run, cancel);
        if (end is not (null or StepResult.Failed))
            return end;

        LlamaServer? llama = null;
        try
        {
            // Started by the first question without a saved answer. One question at a time and the window of the measured run:
            // it takes less of the card than that of the selection.
            using var answers = Saved(job, async (question, temperature, seed, stop) =>
            {
                llama ??= await LlamaServer.StartAsync(new LlamaStart(job.Folder.Setting(SelectionStep.ServerSetting), model)
                {
                    Parallel = Slots,
                    Context = Window,
                    NoThinking = NoThinking,
                    Log = job.Log,
                    Card = job.Card,
                }, stop);
                return await llama.AskAsync(question, temperature, seed, stop);
            });
            // The order of the measured run, but for its second question, which was the second one about the first text: the first question about
            // everything, then the second. The server keeps the beginning it has read, so after another question the same one is counted a little
            // differently, and sometimes answered differently. A clip the last attempt ended at waits for its look, after all the others (CHK-6).
            foreach (var clip in run.Clips.Where(c => !failed.Contains(c)))
                if (SecondTranscript.Read(job, clip) is { } second && await TextsOrNullAsync(clip, second) is { } texts)
                    try
                    {
                        foreach (var text in texts.Where(HasWords))
                            await AskAsync(answers, First, text, cancel);
                    }
                    catch (ModelStoppedException e) when (e.Result is StepResult.Failed)
                    {
                        run.Begin(clip);
                        throw;
                    }

            foreach (var clip in run.Clips)
                if (SecondTranscript.Read(job, clip) is { } second)
                    await run.LookAsync(clip, async () => await LookAsync(job, clip, second, answers, cancel));
        }
        finally
        {
            if (llama is not null)
                await llama.DisposeAsync();
        }

        return end;

        async Task<SpokenText[]?> TextsOrNullAsync(CheckedClip clip, SpokenText second)
        {
            try
            {
                return await TextsAsync(job, clip, second, cancel);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return null; // the look at this clip meets it again and writes it down (CHK-6)
            }
        }
    }

    /// <summary>The questions with everything the answer depends on. Each is asked once, as in the measured run: an unreadable answer stays a doubt.</summary>
    internal static Answers Saved(StepJob job, Func<Question, double, long, CancellationToken, Task<string>> ask) =>
        new(job, StepName.CheckWords, MeasuredModel, ask, (Slots, Window), isOnce: true);

    internal sealed record Asked(string Kind, string Question, string Schema);
    internal static readonly Asked First = new("опасное в речи", SpeechQuestions.First, SpeechQuestions.FirstSchema),
        Second = new("намёки в речи", SpeechQuestions.Second, SpeechQuestions.SecondSchema);

    private static Task<string?> AskAsync(Answers answers, Asked asked, SpokenText text, CancellationToken cancel) =>
        answers.AskAsync(asked.Kind, new Question(asked.Question, text.Text, asked.Schema, SpeechQuestions.MaxTokens), r => Replies.Dangers(r) is not null, cancel);

    private static bool HasWords(SpokenText text) => !string.IsNullOrWhiteSpace(text.Text);

    /// <summary>The words of the recording inside the clip, and the second transcript.</summary>
    private static async Task<SpokenText[]> TextsAsync(StepJob job, CheckedClip clip, SpokenText second, CancellationToken cancel)
    {
        var sheet = EditList.Parse(await File.ReadAllTextAsync(job.Folder.Sheet(job.Recording, clip.Id), cancel));
        return
        [
            new([.. Transcript.Read(job.Folder.Transcript(job.Recording)).Where(w => sheet.Start <= w.Start && w.End <= sheet.End)
                .Select(w => new Spoken(w.Start - sheet.Start, w.End - sheet.Start, w.Text.Trim()))]),
            second,
        ];
    }

    private static async Task<IReadOnlyList<Finding>> LookAsync(StepJob job, CheckedClip clip, SpokenText second, Answers answers, CancellationToken cancel)
    {
        var texts = await TextsAsync(job, clip, second, cancel);
        // Until the dictionaries are made (4.5а), personal data are looked for by the model only, and the measured scheme had both (SAFE-3).
        List<Finding> rejects = [new(CheckPart.Speech, FindingCategory.NotChecked, FindingKind.Doubt)], marks = [];
        if (HasWords(texts[0]) && !HasWords(second)) // the finished clip has lost its speech, or it was not heard
            rejects.Add(new(CheckPart.Speech, FindingCategory.Unreadable, FindingKind.Doubt));
        foreach (var text in texts.Where(HasWords))
        {
            rejects.AddRange(Judge(await AskAsync(answers, First, text, cancel), text, FindingKind.Refusal, FindingKind.Doubt));
            marks.AddRange(Judge(await AskAsync(answers, Second, text, cancel), text, FindingKind.Note, FindingKind.Note));
        }

        return Merged(rejects, marks);
    }

    /// <summary>SAFE-5 for one answer about one text. Null: it could not be read.</summary>
    /// <param name="found">The phrase is in the text.</param>
    /// <param name="otherwise">It is not, or the answer could not be read.</param>
    internal static IEnumerable<Finding> Judge(string? reply, SpokenText text, FindingKind found, FindingKind otherwise) =>
        reply is null || Replies.Dangers(reply) is not { } dangers
            ? [new(CheckPart.Speech, FindingCategory.Unreadable, otherwise)]
            : dangers.Select(d => text.Find(d.Quote) is var (from, to, phrase)
                ? new Finding(CheckPart.Speech, d.Category, found, from, to, phrase)
                : new Finding(CheckPart.Speech, d.Category, otherwise));

    /// <summary>The worst of the two texts, each thing once; a mark does not repeat what rejects, but a phrase and its time are never lost to a doubt without them (SAFE-5).</summary>
    internal static IReadOnlyList<Finding> Merged(IEnumerable<Finding> rejects, IEnumerable<Finding> marks)
    {
        var kept = new List<Finding>();
        foreach (var finding in rejects.OrderBy(f => f.From is null).Concat(marks.OrderBy(f => f.From is null))) // the ones with a phrase first
            if (!kept.Exists(k => k.Category == finding.Category && (finding.From is null || Math.Abs((k.From ?? double.MaxValue) - finding.From.Value) < Near)))
                kept.Add(finding);
        return kept;
    }

    /// <exception cref="SettingsException" />
    private static string Model(DataFolder folder)
    {
        try
        {
            folder.Setting(ModelSetting);
        }
        catch (SettingsException e) when (e.InnerException is null) // the file is fine, the key is not there
        {
            var beside = Path.Combine(Path.GetDirectoryName(SettingsPaths.FullPath(folder, SelectionStep.ModelSetting))!, MeasuredModel);
            return File.Exists(beside) ? beside : throw new SettingsException($"рядом с selection_model из settings.json нет модели {MeasuredModel}");
        }

        var given = SettingsPaths.FullPath(folder, ModelSetting);
        return Path.GetFileName(given).Equals(MeasuredModel, StringComparison.OrdinalIgnoreCase) ? given
            : throw new SettingsException($"speech_check_model в settings.json ведёт к другой модели, нужна {MeasuredModel}");
    }

    /// <summary>No path: a version too.</summary>
    private static string Whisper(DataFolder folder)
    {
        try
        {
            return Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.Setting("whisper")));
        }
        catch (SettingsException)
        {
            return "";
        }
    }
}
