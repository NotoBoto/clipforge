using System.Text.Json;

namespace ClipForge.Engine.Data;

/// <summary>FILE-1: where everything lies in the data folder.</summary>
public sealed record DataFolder(string Root)
{
    /// <summary>CMD-3: the folder from CLIPFORGE_DATA; null: not set, not a full path or not there.</summary>
    public static DataFolder? Given(string? path) => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)
        ? null
        : new(Path.GetFullPath(path));

    public string Database => Path.Combine(Root, "clipforge.db");
    public string Backups => Path.Combine(Root, "backup");
    public string Temp => Path.Combine(Root, "tmp");

    /// <summary>CAM-13: frames for the screen of the camera, each for a moment; not in tmp\, which is cleared before every step.</summary>
    public string Frames => Path.Combine(Root, "frames");
    public string Logs => Path.Combine(Root, "logs");

    /// <summary>SET-7, REC-3: the log of today and those of the steps are files of this folder; without it Explorer would open some other one.</summary>
    public string LogsToOpen => Directory.Exists(Logs) ? Logs : Root;
    public string Clips => Path.Combine(Root, "clips");
    public string Recordings => Path.Combine(Root, "recordings");

    public string Clip(Guid clip) => Path.Combine(Clips, $"{clip}.mp4");

    /// <summary>The folder of a recording; its number comes from outside, so it must not lead to another folder.</summary>
    public string Recording(string id) => id.Length > 0 && id.All(char.IsAsciiDigit)
        ? Path.Combine(Recordings, id)
        : throw new RefusedException("номер записи должен состоять из цифр");

    public string Video(string id) => Path.Combine(Recording(id), "video.mp4");
    public string Chat(string id) => Path.Combine(Recording(id), "chat.txt");
    public string Transcript(string id) => Path.Combine(Recording(id), "transcript.jsonl");
    public string Alerts(string id) => Path.Combine(Recording(id), "alerts.json");
    public string AlertFrames(string id) => Path.Combine(Recording(id), "alerts");
    public string Answers(string id) => Path.Combine(Recording(id), "answers.jsonl");
    public string Sheet(string id, Guid clip) => Path.Combine(Recording(id), "sheets", $"{clip}.json");
    public string SecondTranscript(string id, Guid clip) => Path.Combine(Recording(id), "second", $"{clip}.json");
    public string Subtitles(string id, Guid clip) => Path.Combine(Recording(id), "subs", $"{clip}.ass");

    /// <summary>A path to a program or a model from settings.json; nothing else is kept there.</summary>
    public string Setting(string name)
    {
        try
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "settings.json")));
            if (settings.RootElement.TryGetProperty(name, out var path) && path.GetString() is { Length: > 0 } value)
                return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw new SettingsException("settings.json нет или он не читается", e);
        }

        throw new SettingsException($"в settings.json нет пути {name}");
    }

    /// <summary>The path as the database keeps it.</summary>
    public string Relative(string path) => Path.GetRelativePath(Root, path);

    /// <summary>The given path, or the same with -2, -3… when it is taken.</summary>
    internal static string Free(string path)
    {
        var free = path;
        for (var n = 2; Path.Exists(free); n++)
            free = $"{path}-{n}";
        return free;
    }
}
