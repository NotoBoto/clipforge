using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Pipeline;

/// <summary>
/// WIN-2…WIN-5: what the buttons do. One at a time, not on the thread of the window, each through a connection of its own. The answer is
/// null or what did not work out, in words; what did is seen on the screen.
/// </summary>
public sealed class Actions(DataFolder folder, Surroundings around, Loop loop, TechLog log)
{
    private const string NotStopped = "Не получилось остановить обработку этой записи. Ничего не изменилось, попробуйте ещё раз.",
        NotDeleted = "Видео не удалено: с файлом или папкой на пути к нему что-то не так. Подробности — в техническом журнале, папка logs.",
        StillBusy = "Файл всё ещё занят. Закройте программу, в которой он открыт, и попробуйте ещё раз.",
        NoSwearWords = "Словаря брани всё ещё нет: файл words.tsv не найден, пуст или неполон.",
        Broken = "Не получилось: ошибка программы. Подробности — в техническом журнале, папка logs.";

    private readonly SemaphoreSlim one = new(1);

    /// <param name="recording">The number; not needed for the pause.</param>
    public Task<string?> DoAsync(ScreenAction action, string recording = "") => RunAsync(async database =>
    {
        switch (action)
        {
            case ScreenAction.Pause or ScreenAction.Resume:
                var pause = action == ScreenAction.Pause;
                database.Write(t => CommonSettings.Change(t, around.Clock, s => s with { Paused = pause }));
                loop.Paused = pause;
                if (pause)
                    await loop.Helpers.StopStepAsync();
                return null;
            case ScreenAction.DoNotProcess:
                return await loop.Helpers.WithoutAsync(recording, () => Queue.Cancel(database, recording)) ? null : NotStopped;
            case ScreenAction.CheckAgain when Queue.Find(database, recording).Has(StepState.WaitsForSwearWords):
                return CheckSwearWords(database, recording);
            case ScreenAction.CheckAgain or ScreenAction.Retry or ScreenAction.Continue or ScreenAction.Requeue:
                Queue.Retry(database, around.Steps, recording, onlyStopped: true);
                return null;
            case ScreenAction.DeleteAgain:
                // DEL-4: only what is marked already, so there is nothing to ask and nothing to stop.
                if (!Queue.Find(database, recording).VideoDeleted)
                    return null;
                Delete(database, recording, confirmed: true);
                return File.Exists(folder.Video(recording)) ? StillBusy : null;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    });

    /// <summary>WIN-4. Nothing happens when the question would be another one by now: the screen asks it anew.</summary>
    public Task<string?> DeleteVideoAsync(DeletionQuestion confirmed) => RunAsync(async database =>
    {
        var state = RecordingsState.Read(database);
        if (state.Items.FirstOrDefault(i => i.Row.Id == confirmed.Recording) is not { } item || DeletionQuestion.Of(state, item) != confirmed)
            return null;
        if (!Delete(database, confirmed.Recording, confirmed: false)) // refused before anything is stopped
            return NotDeleted;
        return !await loop.Helpers.WithoutAsync(confirmed.Recording, () => Delete(database, confirmed.Recording, confirmed: true)) ? NotStopped
            : Queue.Find(database, confirmed.Recording).VideoDeleted ? null // a file that is left has a box of its own (REC-5)
            : NotDeleted;
    });

    /// <summary>The exit: waits for the button that is at work; no other one begins.</summary>
    internal Task FinishAsync() => one.WaitAsync();

    /// <returns>False: refused. The words are those of the command, so they are for the log only (UI-10).</returns>
    private bool Delete(Database database, string recording, bool confirmed)
    {
        try
        {
            Deletion.DeleteVideo(database, recording, confirmed, around.OnDelete, TextWriter.Null);
            return true;
        }
        catch (RefusedException e)
        {
            log.Write($"the button of deletion: {e.Message}");
            return false;
        }
    }

    /// <summary>The same check as at the start of the selection (CAP-3).</summary>
    private string? CheckSwearWords(Database database, string recording)
    {
        try
        {
            SwearWords.Parse(File.ReadAllText(folder.Setting(SelectionStep.SwearWordsSetting)));
        }
        catch (Exception e) when (e is SettingsException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return NoSwearWords;
        }

        database.Write(_ =>
        {
            database.Connection.Execute("UPDATE steps SET state = 'Queued', reason = NULL WHERE recording_id = $id AND state = 'WaitsForSwearWords'", ("$id", recording));
        });
        return null;
    }

    private Task<string?> RunAsync(Func<Database, Task<string?>> work) => Task.Run(async () =>
    {
        await one.WaitAsync();
        try
        {
            using var database = Database.Open(folder, around.Clock);
            return await work(database);
        }
        catch (RefusedException e) // pressed twice, or the recording went on meanwhile: the screen shows it
        {
            log.Write($"the button: {e.Message}");
            return null;
        }
        catch (Exception e)
        {
            log.Write("the button", e);
            return Broken;
        }
        finally
        {
            one.Release();
            loop.Wake();
        }
    });
}
