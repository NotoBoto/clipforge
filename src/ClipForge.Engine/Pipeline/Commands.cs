using System.Text.RegularExpressions;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;

namespace ClipForge.Engine.Pipeline;

/// <summary>CMD-1…CMD-6: the commands of stage 2. The program around only gives arguments, the folder and the output.</summary>
public static partial class Commands
{
    public const int Ok = 0, Error = 1, Usage = 2, WaitsForUser = 3, Stopped = 4;

    private const string Help = """
        channel set <файл.json>          создать или изменить профиль канала
        add <канал> <номер или ссылка>   поставить запись в очередь
        run                              обрабатывать, пока есть что делать; остановить — Ctrl+C
        status                           записи, шаги, клипы и чего они ждут
        retry <запись>                   повторить после ошибки, отмены или возврата к копии
        cancel <запись>                  снять с очереди незаконченную запись
        delete video <запись> [--yes]    удалить видео записи насовсем; без --yes — только показать, что будет удалено
        delete clip <клип> [--yes]       удалить файл клипа насовсем; без --yes — только показать, что будет удалено
        copy <новый файл>                сделать копию базы, саму базу не меняя
        restore <копия>                  вернуть базу из копии; копии лежат в папке backup
        """;

    /// <param name="data">The data folder (CMD-3, CMD-7).</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, string? data, TextWriter output, CancellationToken cancel,
        Surroundings? around = null)
    {
        around ??= new Surroundings();
        Func<Database, Task<int>>? command = arguments switch
        {
            ["channel", "set", var file] => Now(database =>
            {
                var profile = Profile.Parse(ReadProfile(file));
                var cardRemoved = profile.SelectionCardForModel == "" && Channel.HasSelectionCard(database, profile.Name);
                output.WriteLine((Channel.Set(database, profile) ? "профиль записан" : "профиль не изменился")
                    + (cardRemoved ? "; карточка отбора убрана" : ""));
            }),
            ["add", var channel, var recording] => Now(database => output.WriteLine(
                Channel.AddRecording(database, channel, Number(recording), "запись поставлена командой add") ? "запись добавлена" : "такая запись уже есть, ничего не изменилось")),
            ["retry", var recording] => Now(database =>
            {
                Queue.Retry(database, around.Steps, Number(recording));
                output.WriteLine("запись снова в очереди");
            }),
            ["cancel", var recording] => Now(database =>
            {
                Queue.Cancel(database, Number(recording));
                output.WriteLine("запись отменена; вернуть — retry");
            }),
            ["delete", "video" or "clip", _] or ["delete", "video" or "clip", _, "--yes"] => database => Task.FromResult(
                (arguments[1] == "video"
                    ? Deletion.DeleteVideo(database, Number(arguments[2]), arguments.Count == 4, around.OnDelete, output)
                    : Deletion.DeleteClip(database, arguments[2], arguments.Count == 4, around.OnDelete, output))
                ? Ok : Error), // DEL-2: code 0 only when the file is gone
            ["copy", _] => _ => Task.FromResult(Ok), // made below: opening the base would update it (INST-1)
            // The return itself is made below: it needs the base closed (DB-8).
            ["restore", _] => Now(_ => output.WriteLine(
                @"база возвращена из копии, прежняя отложена в backup\replaced-<дата>; незаконченные записи ждут retry или cancel, подробно — status")),
            ["run"] => database => LoopAsync(database, around, output, cancel),
            ["status"] => Now(database => Status.Write(database, around.Steps, output)),
            _ => null,
        };
        if (command is null)
        {
            output.WriteLine(Help);
            return Usage;
        }

        try
        {
            var folder = DataFolder.Given(data)
                ?? throw new RefusedException("переменная CLIPFORGE_DATA не задана, или такой папки нет; нужен полный путь к папке данных");
            if (arguments is ["status"])
            {
                using var read = Database.OpenToRead(folder, around.Clock);
                if (read is not null)
                    return await command(read);
                output.WriteLine("записей нет");
                return Ok;
            }

            using var only = Lock(folder);
            if (arguments is ["copy", var to])
            {
                Backup.To(folder, to);
                output.WriteLine("копия базы сделана");
                return Ok;
            }

            if (arguments is ["restore", var copy])
                Restore.Run(folder, copy, around.Clock, around.OnRestoreRename);
            using var database = Database.Open(folder, around.Clock);
            return await command(database);
        }
        catch (RefusedException e)
        {
            output.WriteLine(e.Message);
            return Error;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            output.WriteLine("остановлено; run продолжит с этого места");
            return Stopped;
        }
        catch (Exception e)
        {
            // LOG-2: the text of an exception may hold anything. The folder may be the very thing that is broken.
            output.WriteLine($"ошибка программы: {e.GetType().Name}; подробности — в logs");
            using var log = TechLog.Daily(new DataFolder(data!).Logs, around.Clock);
            log.Write($"command {arguments[0]}", e);
            return Error;
        }
    }

    private static Func<Database, Task<int>> Now(Action<Database> command) => database =>
    {
        command(database);
        return Task.FromResult(Ok);
    };

    private static async Task<int> LoopAsync(Database database, Surroundings around, TextWriter output, CancellationToken cancel)
    {
        using var log = TechLog.Daily(database.Folder.Logs, around.Clock);
        await new Loop(database, around, log, output.WriteLine).RunAsync(cancel);

        var notReady = WatchedStream.NotReady(database.Connection);
        var recordings = Queue.Read(database);
        output.WriteLine("итог: " + (recordings.Count == 0 ? "записей нет"
            : string.Join(", ", recordings.CountBy(r => notReady.Contains(r.Id) ? RecordingState.WaitsForUser : r.State).OrderBy(s => s.Key).Select(s => $"{Words.Of(s.Key)} — {s.Value}"))));
        foreach (var recording in recordings)
            if (Words.WhatToDo(recording) is { } todo)
                output.WriteLine($"  {recording.Id}, {Words.Of(recording.State)}: {todo}");
        foreach (var recording in notReady)
            output.WriteLine($"  {recording}, не готова: {Words.PressCheckAgain}");
        return recordings.Any(r => r.State == RecordingState.Failed) ? Error
            : notReady.Count > 0 || recordings.Any(r => r.State is RecordingState.WaitsForUser or RecordingState.Unavailable) ? WaitsForUser
            : Ok;
    }

    private static FolderLock Lock(DataFolder folder) => FolderLock.Take(folder, FolderLock.Command)
        ?? throw new RefusedException(FolderLock.IsWindow(FolderLock.Holder(folder))
            ? "ClipForge уже запущен; закройте его через значок в трее и повторите" // WIN-1
            : "уже запущено; остановите run (Ctrl+C) и повторите");

    private static string ReadProfile(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RefusedException("файл профиля не открывается", e);
        }
    }

    internal static string Number(string recording) => Address().Match(recording) is { Success: true } match
        ? match.Groups[1].Value
        : throw new RefusedException("нужен номер записи или ссылка вида https://www.twitch.tv/videos/<номер>");

    [GeneratedRegex(@"\A(?:(?:https?://)?(?:www\.|m\.)?twitch\.tv/videos/0*([1-9][0-9]{0,19})/?(?:[?#].*)?|0*(?<1>[1-9][0-9]{0,19}))\z", RegexOptions.IgnoreCase)]
    private static partial Regex Address();
}
