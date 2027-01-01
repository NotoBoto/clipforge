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
    /// <summary>A path in settings.json; the server is that of the selection.</summary>
    public const string ModelSetting = "speech_check_model";

    private const double Near = 3; // seconds: one phrase as the two transcripts have it

    public CheckPart Part => CheckPart.Speech;

    public string Version(DataFolder folder) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
        "1", // greater when a rule here changes
        SpeechQuestions.Version, Name(folder, ModelSetting), SecondTranscript.Way, Name(folder, "whisper")))))[..12];

    public async Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel)
    {
        var job = run.Job;
        if (SettingsPaths.Missing(job.Folder, "python", "ffmpeg", "whisper", SelectionStep.ServerSetting, ModelSetting) is { } wrong)
            return wrong;
        // CHK-6: a clip the recognition dies on is not in the way of those already heard.
        var end = await SecondTranscript.HearAsync(run, cancel);
        if (end is not (null or StepResult.Failed))
            return end;

        var model = job.Folder.Setting(ModelSetting);
        LlamaServer? llama = null;
        try
        {
            // Started by the first question without a saved answer. One question at a time and the window of the measured run:
            // it takes less of the card than that of the selection.
            using var answers = new Answers(job, StepName.CheckWords, model, async (question, temperature, seed, stop) =>
            {
                llama ??= await LlamaServer.StartAsync(new LlamaStart(job.Folder.Setting(SelectionStep.ServerSetting), model)
                {
                    Parallel = 1,
                    Context = 8192,
                    Log = job.Log,
                    Card = job.Card,
                }, stop);
                return await llama.AskAsync(question, temperature, seed, stop);
            });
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
    }

    private static async Task<IReadOnlyList<Finding>> LookAsync(StepJob job, CheckedClip clip, SpokenText second, Answers answers, CancellationToken cancel)
    {
        var sheet = EditList.Parse(await File.ReadAllTextAsync(job.Folder.Sheet(job.Recording, clip.Id), cancel));
        var first = new SpokenText([.. Transcript.Read(job.Folder.Transcript(job.Recording)).Where(w => sheet.Start <= w.Start && w.End <= sheet.End)
            .Select(w => new Spoken(w.Start - sheet.Start, w.End - sheet.Start, w.Text.Trim()))]);
        List<Finding> rejects = [], marks = [];
        foreach (var text in new[] { first, second }.Where(t => !string.IsNullOrWhiteSpace(t.Text)))
        {
            rejects.AddRange(Judge(await AskAsync("опасное в речи", SpeechQuestions.First, SpeechQuestions.FirstSchema), text, FindingKind.Refusal, FindingKind.Doubt));
            marks.AddRange(Judge(await AskAsync("намёки в речи", SpeechQuestions.Second, SpeechQuestions.SecondSchema), text, FindingKind.Note, FindingKind.Note));

            Task<string?> AskAsync(string kind, string question, string schema) =>
                answers.AskAsync(kind, new Question(question, text.Text, schema, SpeechQuestions.MaxTokens), r => Replies.Dangers(r) is not null, cancel);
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

    /// <summary>The worst of the two texts, each thing once; a mark does not repeat a category that rejects (SAFE-5).</summary>
    internal static IReadOnlyList<Finding> Merged(IEnumerable<Finding> rejects, IEnumerable<Finding> marks)
    {
        var worst = Once(rejects);
        return [.. worst, .. Once(marks).Where(m => !worst.Exists(r => r.Category == m.Category))];

        static List<Finding> Once(IEnumerable<Finding> all)
        {
            var kept = new List<Finding>();
            foreach (var finding in all.OrderBy(f => f.From is null)) // the ones with a phrase first
                if (!kept.Exists(k => k.Category == finding.Category && (finding.From is null || Math.Abs(k.From!.Value - finding.From.Value) < Near)))
                    kept.Add(finding);
            return kept;
        }
    }

    /// <summary>No path: a version too.</summary>
    private static string Name(DataFolder folder, string setting)
    {
        try
        {
            return Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.Setting(setting)));
        }
        catch (SettingsException)
        {
            return "";
        }
    }
}
