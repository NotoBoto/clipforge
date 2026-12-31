using System.Security.Cryptography;
using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>DON-3, DON-4: the model copies the text of every donation from its picture; answers go to answers.jsonl.</summary>
public sealed class AlertTextsStep : IStep
{
    /// <summary>Paths in settings.json; the server is that of the selection.</summary>
    public const string ModelSetting = "donation_model", ProjectorSetting = "donation_projector";

    private const string Kind = "окна доната"; // as `status` shows it (STEP-7)

    // Word for word from stage 1, but "валюта" instead of "RUB".
    private const string Prompt = "Это полоса из кадра стрима с оповещением о донате. Перепиши дословно: header — строка «имя - сумма валюта», "
        + "text — весь текст сообщения под ней, без переносов строк. Текста нет — пустая строка. Ничего не исправляй и не добавляй.";
    private const string Schema =
        """{"type": "object", "required": ["header", "text"], "properties": {"header": {"type": "string"}, "text": {"type": "string"}}}""";

    public StepName Name => StepName.AlertTexts;
    public int? CardStartMiB => CardGuard.DefaultStartMiB;

    public IReadOnlyList<StepFile> Files(StepJob job) => [];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        var asked = Questions(job);
        if (asked.Count == 0)
            return new StepResult.Done();
        var model = job.Folder.Setting(ModelSetting);
        using (var saved = new Answers(job, Name, model, (_, _, _, _) => throw new InvalidOperationException()))
            if (asked.All(q => saved.IsAnswered(q.Question)))
                return new StepResult.Done();
        if (SettingsPaths.Missing(job.Folder, SelectionStep.ServerSetting, ModelSetting, ProjectorSetting) is { } wrong)
            return wrong;
        var pictures = asked.DistinctBy(q => q.Question).ToDictionary(q => q.Question, q => q.Picture);
        try
        {
            await using var llama = await LlamaServer.StartAsync(new LlamaStart(job.Folder.Setting(SelectionStep.ServerSetting), model)
            {
                Projector = job.Folder.Setting(ProjectorSetting),
                Log = job.Log,
                Card = job.Card,
            }, cancel);
            using var answers = new Answers(job, Name, model, (question, temperature, seed, stop) =>
                llama.AskAsync(question with { User = Prompt }, File.ReadAllBytes(pictures[question]), temperature, seed, stop));
            await answers.AskAllAsync(Kind, [.. asked.Select(q => q.Question)], IsReadable, cancel);
            return answers.TooManyBad(Kind, isPass: false) ?? (StepResult)new StepResult.Done();
        }
        catch (ModelStoppedException e)
        {
            return e.Result;
        }
    }

    /// <summary>DON-5, for <see cref="SelectionStep.MarkDonations"/>.</summary>
    public static List<Word> Mark(StepJob job, List<Word> words) => Donations.Mark(words, Shown(job));

    /// <summary>The donations with a sum and a text (DON-4); the answers are already saved, nothing is asked.</summary>
    public static List<ShownDonation> Shown(StepJob job)
    {
        var asked = Questions(job);
        if (asked.Count == 0)
            return [];
        // The first seed: the question was never asked, or its answer is lost. That is not "no donations"; `retry` asks it (STEP-6).
        using var answers = new Answers(job, StepName.AlertTexts, job.Folder.Setting(ModelSetting), (_, _, seed, _) =>
            throw (seed == 1
                ? new SettingsException($"нет ответов о тексте донатов; выполните retry, и их прочитает модель; если {ModelSetting} или {ProjectorSetting} в settings.json менялись, то новая")
                : new UnreadableException()));
        var shown = new List<ShownDonation>();
        foreach (var (window, question, _) in asked)
        {
            try
            {
                if (answers.AskAsync(Kind, question, IsReadable, default).GetAwaiter().GetResult() is { } reply
                    && Donations.Reply(reply) is var (header, text) && Donations.HasText(header, text))
                    shown.Add(new(window.Start, window.End, text));
            }
            catch (UnreadableException) // STEP-7: such a window marks nothing
            {
            }
        }

        return shown;
    }

    private static bool IsReadable(string reply) => Donations.Reply(reply) is not null;

    /// <summary>STEP-6: the picture and how it is read are a part of the key, so they stand in the text the key is made of.</summary>
    private static List<(AlertWindow Window, Question Question, string Picture)> Questions(StepJob job)
    {
        var windows = AlertWindowsStep.Read(job.Folder.Alerts(job.Recording)) ?? throw new InvalidDataException("alerts.json: не список окон");
        if (windows.Count == 0)
            return [];
        var settings = $"{Path.GetFileName(job.Folder.Setting(ProjectorSetting))} {LlamaStart.ImageTokens}";
        return [.. windows.Select(window =>
        {
            var picture = Path.Combine(job.Folder.AlertFrames(job.Recording), window.Frame);
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(picture)));
            return (window, new Question("", $"{Prompt}\n{hash} {settings}", Schema, 400), picture);
        })];
    }

    private sealed class UnreadableException : Exception;
}
