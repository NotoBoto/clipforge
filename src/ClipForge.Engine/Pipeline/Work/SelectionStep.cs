using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;
using Word = ClipForge.Engine.Selection.Word;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>SEL-1…SEL-15, CAP-1…CAP-4: from the transcript and the chat to clips in the base; ends with SelectionResult.Save.</summary>
public sealed class SelectionStep : IStep
{
    /// <summary>Paths in settings.json.</summary>
    public const string ServerSetting = "llama_server", ModelSetting = "selection_model", SwearWordsSetting = "swear_words";

    // Kinds of questions for STEP-7, as `status` shows them.
    private const string First = "первый проход", Second = "второй проход", Topics = "соседи", Captions = "подписи";

    public StepName Name => StepName.Selection;
    public int? CardStartMiB => CardGuard.DefaultStartMiB;

    /// <summary>DON-5: marks the words of donations. Session 2.13 of plan/STAGE_02.md puts its search here; until then nothing is marked.</summary>
    public Func<StepJob, List<Word>, List<Word>> MarkDonations { get; init; } = (_, words) => words;

    public IReadOnlyList<StepFile> Files(StepJob job) => [];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        if (ReadSwearWords(job.Folder, out var swearWords) is { } noWords)
            return noWords;
        if (SettingsPaths.Missing(job.Folder, ServerSetting, ModelSetting) is { } wrong)
            return wrong;
        var (server, model) = (job.Folder.Setting(ServerSetting), job.Folder.Setting(ModelSetting));
        var words = MarkDonations(job, Transcript.Read(job.Folder.Transcript(job.Recording)));
        try
        {
            await using var llama = await LlamaServer.StartAsync(new LlamaStart(server, model) { Log = job.Log, Card = job.Card }, cancel);
            using var answers = new Answers(job, Name, model, llama.AskAsync);
            return await SelectAsync(job, words, swearWords!, answers, Path.GetFileName(model), cancel);
        }
        catch (ModelStoppedException e)
        {
            return e.Result;
        }
    }

    private static async Task<StepResult> SelectAsync(StepJob job, List<Word> words, SwearWords swearWords, Answers answers, string model,
        CancellationToken cancel)
    {
        var profile = job.Profile;
        var longest = (int)job.Database.Connection.Scalar<long>("SELECT max_length_s FROM recordings WHERE id = $id", ("$id", job.Recording)); // CH-5
        var chat = ReadChat(job);
        var selector = new MomentSelector(words, chat, profile.SelectionCardForModel, profile.MinLength, longest);

        var windows = selector.Windows();
        var replies = await answers.AskAllAsync(First, [.. windows.Select(selector.First)], r => Replies.First(r) is not null, cancel);
        if (answers.TooManyBad(First, isPass: true) is { } first)
            return first;
        // The careful replacement of STEP-7: an unreadable answer is worth 0.
        var scores = windows.Zip(replies).ToDictionary(x => x.First.Index, x => x.Second is null ? null : Replies.First(x.Second));

        var shortlist = MomentSelector.Shortlist(windows.Select(w => (w, scores[w.Index]?.Score)));
        replies = await answers.AskAllAsync(Second, [.. shortlist.Select(selector.Second)], r => Replies.Second(r) is not null, cancel);
        if (answers.TooManyBad(Second, isPass: true) is { } second)
            return second;
        var found = selector.Clips(shortlist.Zip(replies, (window, reply) => (window, reply ?? "")));

        // One after another: the next pair depends on the answer. The step has a thread of its own, so it may wait here.
        var clips = selector.Join(found.Clips, (a, b) =>
            answers.AskAsync(Topics, selector.SameTopic(a, b), r => Replies.SameTopic(r) is not null, cancel).GetAwaiter().GetResult()
                is { } reply && Replies.SameTopic(reply) == true);
        if (answers.TooManyBad(Topics, isPass: false) is { } topics)
            return topics;
        // SEL-15: only here, so that the questions about neighbours and their saved answers stay as they were.
        var byConfidence = clips.ToLookup(c => selector.Confidence(c) < MomentSelector.MinConfidence);
        var unsure = byConfidence[true].ToList();
        clips = [.. byConfidence[false]];
        if (clips.Count == 0 && answers.Bad(First) + answers.Bad(Second) > 0) // SEL-14: perhaps only because of them
            return new StepResult.Failed($"клипов нет, а ответы модели разобраны не все: {answers.Bad(First) + answers.Bad(Second)}", NewRound: true);

        var best = clips.Take(profile.Clips).ToList(); // SEL-10: the only place where the number of clips works
        replies = await answers.AskAllAsync(Captions, [.. best.Select(c => selector.Caption(c, profile.CaptionCardForModel))],
            r => Replies.Caption(r) is not null, cancel);
        if (answers.TooManyBad(Captions, isPass: false) is { } captions)
            return captions;

        List<Candidate> candidates =
        [
            .. best.Zip(replies).Select((x, n) =>
            {
                var caption = swearWords.Check(x.Second is null ? "" : Replies.Caption(x.Second)!);
                return Of(x.First, null, n + 1) with { Caption = caption.Text, ErasedCaption = caption.Erased };
            }),
            .. clips.Skip(best.Count).Select((c, n) => Of(c, $"не вошёл в число лучших: {profile.Clips}", best.Count + n + 1)),
            .. unsure.Select(c => Of(c, Unsure(selector.Confidence(c)!.Value))),
            .. clips.Concat(unsure).SelectMany(c => c.Parts).Select(c => Of(c, "соединён с соседним")),
            .. found.Overlapped.Select(c => Of(c, "пересёкся с лучшим")),
            .. found.Short.Select(c => Of(c, (c.IsCut ? $"после обрезки до {longest} с " : "") + $"короче минимума {profile.MinLength} с")),
        ];
        SelectionResult.Save(job.Database, job.StepId, candidates,
            new SelectionSettings(model, Prompts.Version, profile.MinLength, longest, profile.Clips, File.ReadAllText(Path.Combine(Style.Folder, "style.json"))),
            windows.Count == 0 ? "в записи нет речи"
                : unsure.Count > 0 ? "во всех клипах, оставшихся после пересечений, распознавание не уверено в словах"
                : found.Short.Any(c => c.IsCut) ? $"всё предложенное моделью отброшено по длине: от {profile.MinLength} до {longest} с"
                : found.Short.Count > 0 ? $"всё предложенное моделью короче минимума {profile.MinLength} с"
                : "модель не предложила ни одного клипа",
            found.Clips.Concat(found.Short).Concat(found.Overlapped).Count(c => c.IsCut));
        return new StepResult.Done();

        Candidate Of(Clip clip, string? notClip, int? place = null)
        {
            var window = scores[clip.Window];
            return new(place, clip.Start, clip.End, window?.Score ?? 0, window?.Reason ?? "ответ модели не разобран", clip.Score, clip.Reason, notClip,
                Json(clip.Parts.Select(p => new { start = p.Start, end = p.End, score = p.Score, reason = p.Reason })),
                Json((chat ?? []).Where(b => clip.Start <= b.Start && b.Start < clip.End).Select(b => new { at = b.Start, times = b.Times, laugh = b.Laugh })),
                Json(selector.Donations(clip).Select(l => new { start = l.Start, end = l.End })));
        }
    }

    /// <summary>Rounded down: 0.8499 must not be shown as 0.850.</summary>
    private static string Unsure(decimal confidence) => FormattableString.Invariant(
        $"распознавание не уверено в словах: {decimal.Round(confidence, 3, MidpointRounding.ToZero):0.000} ниже {MomentSelector.MinConfidence}");

    /// <summary>CAP-3: without the list the check would silently be gone. The texts of the errors are our own, without the words.</summary>
    private static StepResult.NoSwearWords? ReadSwearWords(DataFolder folder, out SwearWords? words)
    {
        words = null;
        try
        {
            words = SwearWords.Parse(File.ReadAllText(folder.Setting(SwearWordsSetting)));
            return null;
        }
        // With an inner one settings.json itself is wrong, not the list: an error at once (STEP-3).
        catch (Exception e) when (e is SettingsException { InnerException: null } or InvalidDataException)
        {
            return new StepResult.NoSwearWords(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new StepResult.NoSwearWords("файла словаря брани нет, или он не открывается");
        }
    }

    /// <summary>SEL-4. Null: no chat or not a message in it. A chat that must be here and is not is an error, not "no chat".</summary>
    private static List<ChatBurst>? ReadChat(StepJob job) =>
        job.Database.Connection.Scalar<string>("SELECT chat FROM recordings WHERE id = $id", ("$id", job.Recording)) == "none"
            ? null
            : ChatBurst.Find(File.ReadAllText(job.Folder.Chat(job.Recording)));

    private static string Json<T>(IEnumerable<T> list) => JsonSerializer.Serialize(list, Journal.Json);
}
