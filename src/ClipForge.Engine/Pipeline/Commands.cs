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
        restore <копия>                  вернуть базу из копии; копии лежат в папке backup
        """;

    /// <param name="data">The value of CLIPFORGE_DATA (CMD-3).</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, string? data, TextWriter output, CancellationToken cancel,
        Surroundings? around = null)
    {
        around ??= new Surroundings();
        Func<Database, Task<int>>? command = arguments switch
        {
            ["channel", "set", var file] => Now(database => output.WriteLine(
                Channel.Set(database, Profile.Parse(ReadProfile(file))) ? "профиль записан" : "профиль не изменился")),
            ["add", var channel, var recording] => Now(database => output.WriteLine(
                Channel.AddRecording(database, channel, Number(recording)) ? "запись добавлена" : "такая запись уже есть, ничего не изменилось")),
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
            if (string.IsNullOrWhiteSpace(data) || !Path.IsPathFullyQualified(data) || !Directory.Exists(data))
                throw new RefusedException("переменная CLIPFORGE_DATA не задана, или такой папки нет; нужен полный путь к папке данных");
            var folder = new DataFolder(Path.GetFullPath(data));
            if (arguments is ["status"])
            {
                using var read = Database.OpenToRead(folder, around.Clock);
                if (read is not null)
                    return await command(read);
                output.WriteLine("записей нет");
                return Ok;
            }

            using var only = Lock(folder);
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

        var recordings = Queue.Read(database);
        output.WriteLine("итог: " + (recordings.Count == 0 ? "записей нет"
            : string.Join(", ", recordings.CountBy(r => r.State).OrderBy(s => s.Key).Select(s => $"{Words.Of(s.Key)} — {s.Value}"))));
        foreach (var recording in recordings)
            if (Words.WhatToDo(recording) is { } todo)
                output.WriteLine($"  {recording.Id}, {Words.Of(recording.State)}: {todo}");
        return recordings.Any(r => r.State == RecordingState.Failed) ? Error
            : recordings.Any(r => r.State is RecordingState.WaitsForUser or RecordingState.Unavailable) ? WaitsForUser
            : Ok;
    }

    /// <summary>CMD-4: Windows lets go of the file even when the process is killed. The file itself stays.</summary>
    private static FileStream Lock(DataFolder folder)
    {
        try
        {
            return new FileStream(Path.Combine(folder.Root, "clipforge.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e) when (e.HResult == unchecked((int)0x80070020)) // ERROR_SHARING_VIOLATION
        {
            throw new RefusedException("уже запущено; остановите run (Ctrl+C) и повторите", e);
        }
    }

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

    private static string Number(string recording) => Address().Match(recording) is { Success: true } match
        ? match.Groups[1].Value
        : throw new RefusedException("нужен номер записи или ссылка вида https://www.twitch.tv/videos/<номер>");

    [GeneratedRegex(@"\A(?:(?:https?://)?(?:www\.|m\.)?twitch\.tv/videos/0*([1-9][0-9]{0,19})/?(?:[?#].*)?|0*(?<1>[1-9][0-9]{0,19}))\z", RegexOptions.IgnoreCase)]
    private static partial Regex Address();
}
