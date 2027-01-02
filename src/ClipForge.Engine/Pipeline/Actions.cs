using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Selection;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Pipeline;

/// <summary>
/// WIN-2…WIN-5: what the buttons do. One at a time, not on the thread of the window, each through a connection of its own. The answer is
/// null or what did not work out, in words; what did is seen on the screen.
/// </summary>
public sealed class Actions(DataFolder folder, Surroundings around, Loop loop, TechLog log)
{
    private const string NotStopped = "Не получилось остановить обработку этой записи. Ничего не изменилось, попробуйте ещё раз.",
        ChannelNotStopped = "Канал не удалён: не получилось остановить обработку его записи. Ничего не изменилось, попробуйте ещё раз.",
        NotPaused = "Пауза включена, но идущий шаг не закрылся и ещё работает. Новые шаги не начнутся.",
        NotDeleted = "Видео не удалено: с файлом или папкой на пути к нему что-то не так. Подробности — в техническом журнале, папка logs.",
        BehindLink = "Видео не удалено: на пути к нему стоит ссылка на другое место, а через ссылки программа не удаляет. Уберите её и попробуйте ещё раз.",
        Busy = "Файл не удалился: он открыт в другой программе. Закройте её и попробуйте ещё раз.",
        Locked = "Файл не удалился: в его свойствах стоит «Только чтение» или к нему закрыт доступ. Исправьте это и попробуйте ещё раз.",
        NoSwearWords = "Словаря брани всё ещё нет: файл words.tsv не найден, пуст или неполон.",
        Broken = "Не получилось: ошибка программы. Подробности — в техническом журнале, папка logs.";

    private readonly SemaphoreSlim one = new(1);

    /// <param name="recording">The number, or <see cref="OverviewRow.Id"/> of a stream; not needed for the pause and for "Понятно".</param>
    public Task<string?> DoAsync(ScreenAction action, string recording = "") => RunAsync(async database =>
    {
        if (OverviewRow.StreamOf(recording) is { } stream)
        {
            // Its recording may get into the queue at any moment, and then it is the recording that has to be stopped (WIN-3).
            if (InQueue() is null && StreamCommands.Do(database, stream, action) || InQueue() is not { } known)
                return null;
            recording = known;

            string? InQueue() => database.Connection.Scalar<string>("SELECT r.id FROM streams s JOIN recordings r ON r.id = s.recording_id WHERE s.id = $id", ("$id", stream));
        }

        switch (action)
        {
            case ScreenAction.Pause or ScreenAction.Resume:
                var pause = action == ScreenAction.Pause;
                database.Write(t => CommonSettings.Change(t, around.Clock, s => s with { Paused = pause }));
                loop.Paused = pause;
                return pause && !await loop.Helpers.StopStepAsync() ? NotPaused : null;
            case ScreenAction.Understood: // NOTE-9
                database.Write(Notices.SeeChat);
                return null;
            case ScreenAction.DoNotProcess:
                return await loop.Helpers.WithoutAsync([recording], () => Queue.Cancel(database, recording)) ? null : NotStopped;
            case ScreenAction.CheckAgain when WatchedStream.Read(database.Connection).Find(s => s.RecordingId == recording) is { State: StreamState.NotReady, Id: var id }: // WIN-5
                StreamCommands.Do(database, id, action);
                return null;
            case ScreenAction.CheckAgain when Queue.Find(database, recording).Has(StepState.WaitsForSwearWords):
                return CheckSwearWords(database, recording);
            case ScreenAction.CheckAgain or ScreenAction.Retry or ScreenAction.Continue or ScreenAction.Requeue:
                Queue.Retry(database, around.Steps, recording, onlyStopped: true);
                return null;
            case ScreenAction.ProcessAnyway:
                return null; // pressed twice: it is in the queue already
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
        if (Delete(database, confirmed.Recording, confirmed: false) is { } refused) // before anything is stopped
            return refused;
        string? left = null;
        return await loop.Helpers.WithoutAsync([confirmed.Recording], () => left = Delete(database, confirmed.Recording, confirmed: true)) ? left : NotStopped;
    });

    /// <summary>CHN-9: what to ask, or why not.</summary>
    /// <param name="channel">Our id.</param>
    /// <returns>Null: the channel is not there, or the program has failed.</returns>
    public async Task<ChannelDeletionQuestion?> AskDeleteChannelAsync(string channel)
    {
        ChannelDeletionQuestion? question = null;
        await RunAsync(database =>
        {
            question = ChannelDeletion.Ask(database, channel);
            return Task.FromResult<string?>(null);
        });
        return question;
    }

    /// <summary>DEL-6. Unlike the others it says what was done too: the screen is gone with the channel.</summary>
    public Task<string?> DeleteChannelAsync(ChannelDeletionQuestion confirmed) => RunAsync(async database =>
    {
        if (ChannelDeletion.Ask(database, confirmed.Channel) is not { } now) // pressed twice
            return null;
        if (!now.IsSame(confirmed))
            return ChannelDeletion.Changed;
        if (now.Refusal is { } refusal) // before anything is stopped
            return $"Канал не удалён. {refusal}";
        var recordings = ChannelDeletion.Recordings(database.Connection, confirmed.Channel);
        string? refused = null;
        var (left, unknown) = (0, (Files: 0, Forgotten: 0));
        if (!await loop.Helpers.WithoutAsync(recordings, () =>
        {
            around.OnDelete("before mark");
            unknown = ChannelDeletion.Unknown(database, confirmed.Channel); // before its rows go
            refused = ChannelDeletion.Delete(database, confirmed, recordings);
            if (refused is null)
                left = ChannelDeletion.Finish(database, around.OnDelete, log);
        }))
            return ChannelNotStopped;
        return refused ?? (unknown.Files == 0 ? $"Канал «{now.Name}» удалён вместе с записями и клипами."
                : $"Канал «{now.Name}» удалён. {ChannelDeletionQuestion.Left(unknown.Files, unknown.Forgotten)} Не нужны — удалите их сами.")
            + (left == 0 ? "" : " Часть файлов пока занята или закрыта для удаления, программа удалит их сама.");
    });

    /// <summary>The exit: waits for the button that is at work; no other one begins.</summary>
    internal Task FinishAsync() => one.WaitAsync();

    /// <returns>Null or what is in the way. The words of the command are for the log only (UI-10).</returns>
    private string? Delete(Database database, string recording, bool confirmed)
    {
        try
        {
            Deletion.DeleteVideo(database, recording, confirmed, around.OnDelete, TextWriter.Null);
            return null;
        }
        catch (RefusedException e)
        {
            log.Write($"the button of deletion: {e.Message}");
            return Deletion.LinkTo(folder, folder.Video(recording)) is not null ? BehindLink : e.InnerException switch
            {
                IOException { HResult: unchecked((int)0x80070020) } => Busy, // ERROR_SHARING_VIOLATION
                UnauthorizedAccessException => Locked,
                _ => NotDeleted,
            };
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
