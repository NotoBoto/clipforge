using System.Globalization;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Screens;

namespace ClipForge.Engine.Pipeline;

/// <summary>
/// `status`: only reads. Of a clip it shows no caption, not why it was chosen and no phrase the check has found: those are words of the stream
/// or of the model about it (LOG-2).
/// </summary>
internal static class Status
{
    private const int FilesShown = 20;

    public static void Write(Database database, IReadOnlyList<IStep> steps, TextWriter output)
    {
        using var snapshot = database.Connection.BeginTransaction(deferred: true); // `run` may be writing between two reads
        var recordings = Queue.Read(database);
        var notReady = WatchedStream.NotReady(database.Connection);
        if (recordings.Count == 0)
            output.WriteLine("записей нет");
        foreach (var recording in recordings)
        {
            output.WriteLine($"запись {recording.Id}: {(notReady.Contains(recording.Id) ? $"{Words.Of(RecordingState.WaitsForUser)}, не готова; что сделать: {Words.PressCheckAgain}" : Words.Of(recording.State))}"
                + (recording.NoClipsReason is { } no ? $" ({no})" : "")
                + (Words.WhatToDo(recording) is { } todo ? $"; что сделать: {todo}" : ""));
            if (recording.Chat is "none" or "empty")
                output.WriteLine(recording.Chat == "none" ? "  !!! БЕЗ ЧАТА: чат не получен, отбор идёт без него" : "  чат пуст");
            var video = recording.Steps.Single(s => s.Name == StepName.Video);
            if (recording.VideoDeleted)
                output.WriteLine("  видео удалено" + Leftover(video, database.Folder.Video(recording.Id), $"delete video {recording.Id}"));
            if (recording.NoClipsReason is null)
                foreach (var step in recording.Steps.Where(s => s.State != StepState.Done && (s.Counts || !s.Name.IsCheck())))
                    output.WriteLine($"  {Words.Of(step.Name)}{(step.Clip is { } clip ? $" клипа {clip}" : "")}: {Words.Of(step.State)}"
                        + (step.Reason is null ? "" : $" ({step.Reason})") + (step.Attempts > 0 ? $", попыток {step.Attempts}" : ""));
            if (Answers.Unreadable(database.Folder.Answers(recording.Id)) is { } bad)
                output.WriteLine($"  ответы модели не разобраны: {bad}"); // STEP-7
            if (recording.NoClipsReason is null && steps.OfType<AlertWindowsStep>().SingleOrDefault()?.WhyNothing(Channel.Current(database, recording.Id)) is { } why)
                output.WriteLine($"  донаты не помечаются: {why}"); // DON-1
            var missing = Queue.Missing(database, steps, recording);
            if (!recording.VideoDeleted && video.State == StepState.Done && !File.Exists(database.Folder.Video(recording.Id))
                && missing.All(m => m.Step != video))
                output.WriteLine("  видео было скачано, но файла нет"); // no step needs it: like a clip without its file (DB-8)
            foreach (var (_, files) in missing)
                foreach (var file in files)
                    output.WriteLine($"  не хватает файла {database.Folder.Relative(file)}: "
                        + (recording.State == RecordingState.InQueue ? "будет сделан заново" : "retry сделает или скачает его заново"));
            foreach (var clip in Clips(database, recording))
                output.WriteLine(clip);
        }

        if (ChannelDeletion.Left(database).Select(l => l.Recording).Distinct().Count() is > 0 and var left)
            output.WriteLine($"удалённых записей, чьи файлы ещё не удалены: {left}; программа удалит их сама, когда файлы освободятся"); // DEL-6
        var strangers = Strangers(database, steps, recordings);
        if (strangers.Count > 0)
            output.WriteLine($"файлов, которых база не знает: {strangers.Count}; программа их не меняет и не удаляет");
        foreach (var file in strangers.Take(FilesShown))
            output.WriteLine($"  {database.Folder.Relative(file)}");
    }

    private static List<string> Clips(Database database, RecordingRow recording) => database.Connection.Query(
        "SELECT id, start_s, end_s, score, file_deleted_at IS NOT NULL FROM clips WHERE recording_id = $id ORDER BY rowid",
        r =>
        {
            var bounds = $"{Time(r.GetDouble(1))}–{Time(r.GetDouble(2))}";
            var score = r.GetDouble(3).ToString("0.#", CultureInfo.InvariantCulture);
            var render = recording.Steps.Single(s => s.Name == StepName.Render && s.Clip == r.GetGuid(0));
            var file = database.Folder.Clip(r.GetGuid(0));
            var state = r.GetInt64(4) != 0 ? "удалён" + Leftover(render, file, $"delete clip {r.GetString(0)}")
                : render.State != StepState.Done ? recording.Steps.Any(s => s.Clip == r.GetGuid(0) && s.State == StepState.Failed) ? "не собрался"
                    : render.State == StepState.Cancelled ? "монтаж отменён" : "собирается"
                : File.Exists(file) ? "готов"
                : "был готов, но файла нет"; // deleted by hand, or after the copy that was restored (DB-8)
            return $"  клип {r.GetString(0)}: {bounds}, балл {score}, {state}{Check(database, recording, r.GetGuid(0))}";
        }, ("$id", recording.Id));

    /// <summary>UPD-3: the state and the reasons, without the phrases.</summary>
    private static string Check(Database database, RecordingRow recording, Guid id)
    {
        var clip = ClipStates.Find(database.Connection, id);
        // Said before, and why is in the line of its step; nobody waits for a deleted one (KEEP-1).
        if (clip.State == ClipState.Making || clip is { FileDeleted: true, DecidedFrom: null })
            return "";
        var errors = recording.CheckErrors.Where(e => e.Clip == id).Select(e => e.Reason).Distinct().ToList();
        var words = ClipWords.Of(clip.State, recording.Steps.Any(s => s.Name.IsCheck() && s.State == StepState.Running), errors.Count > 0 ? string.Join("; ", errors) : null);
        return $", {char.ToLowerInvariant(words[0])}{words[1..]}"
            + (clip.Verdict is { Reasons.Count: > 0 } verdict ? $": {string.Join("; ", verdict.Reasons.Select(f => ClipWords.Of(f with { Phrase = null })))}" : "");
    }

    /// <summary>DEL-4: the base says "deleted", the file is still here.</summary>
    private static string Leftover(StepRow step, string file, string command) =>
        step.OwnsFiles && File.Exists(file) ? $", но файл остался на диске; повторите {command} --yes" : "";

    private static string Time(double seconds) => TimeSpan.FromSeconds(Math.Floor(seconds)).ToString("c", CultureInfo.InvariantCulture);

    /// <summary>FILE-4: files in recordings\ and clips\ that no begun or done step has made.</summary>
    private static List<string> Strangers(Database database, IReadOnlyList<IStep> steps, IReadOnlyList<RecordingRow> recordings)
    {
        var known = recordings.SelectMany(r => r.Steps).Where(s => s.OwnsFiles)
            .SelectMany(s => Queue.Files(database, steps, s)).SelectMany(f => new[] { f, ReadyFile.Part(f) })
            .Concat(recordings.Select(r => database.Folder.Answers(r.Id)))
            .Concat(database.Connection.Query("SELECT recording_id, id FROM clips", r => database.Folder.SecondTranscript(r.GetString(0), r.GetGuid(1)))
                .SelectMany(f => new[] { f, ReadyFile.Part(f) }))
            .Concat(ChannelDeletion.Left(database).SelectMany(l => l.Files))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. new[] { database.Folder.Recordings, database.Folder.Clips }.Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .Where(file => !known.Contains(file) && !(known.Contains(Path.GetDirectoryName(file)!) && ChannelDeletion.Frame().IsMatch(Path.GetFileName(file)))) // alerts\ is known as a folder
            .Order(StringComparer.OrdinalIgnoreCase)];
    }
}
