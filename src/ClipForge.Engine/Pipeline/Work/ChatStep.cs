using ClipForge.Engine.Data;
using ClipForge.Engine.Selection;
using ClipForge.Engine.Sources;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>SRC-3, SRC-4, SRC-6, FILE-3.</summary>
/// <param name="source">For tests; TwitchDownloader if not given.</param>
public sealed class ChatStep(Func<StepJob, IRecordingSource>? source = null) : IStep
{
    public StepName Name => StepName.Chat;
    public bool TakesWholeFiles => true;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Chat(job.Recording), path => Check(job, path))];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        var twitch = source?.Invoke(job) ?? new TwitchDownloader(job.Folder, job.Log);
        try
        {
            await twitch.AskAsync(job.Recording, cancel); // surely closed: no chat at once
        }
        catch (RecordingGoneException e) when (!e.Sure)
        {
            throw new RefusedException(TwitchDownloader.NotGiven); // SRC-6: an attempt, `retry` does not bring the chat back
        }

        await twitch.ChatAsync(job.Recording, ReadyFile.Part(job.Folder.Chat(job.Recording)), cancel);
        return new StepResult.Done(transaction => SaveTaken(transaction, job));
    }

    public void SaveTaken(SqliteTransaction transaction, StepJob job)
    {
        var chat = job.Folder.Chat(job.Recording);
        transaction.Connection!.Execute("UPDATE recordings SET chat = $chat, chat_path = $path WHERE id = $id",
            ("$chat", new FileInfo(chat).Length == 0 ? "empty" : "yes"), ("$path", job.Folder.Relative(chat)), ("$id", job.Recording));
    }

    /// <summary>An empty file is a chat without messages only if our own download made it.</summary>
    private static string? Check(StepJob job, string path) =>
        new FileInfo(path).Length == 0 ? path == job.Folder.Chat(job.Recording) && !job.Begun ? "пуст" : null
        : ChatBurst.Find(File.ReadAllText(path)) is null ? "ни одной строки чата"
        : null;
}
