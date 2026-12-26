namespace ClipForge.Engine.Data;

/// <summary>FILE-1: where everything lies in the data folder.</summary>
public sealed record DataFolder(string Root)
{
    public string Database => Path.Combine(Root, "clipforge.db");
    public string Backups => Path.Combine(Root, "backup");
    public string Temp => Path.Combine(Root, "tmp");

    public string Clip(Guid clip) => Path.Combine(Root, "clips", $"{clip}.mp4");

    /// <summary>The folder of a recording; its number comes from outside, so it must not lead to another folder.</summary>
    public string Recording(string id) => id.Length > 0 && id.All(char.IsAsciiDigit)
        ? Path.Combine(Root, "recordings", id)
        : throw new RefusedException("номер записи должен состоять из цифр");

    public string Video(string id) => Path.Combine(Recording(id), "video.mp4");
    public string Chat(string id) => Path.Combine(Recording(id), "chat.txt");
    public string Transcript(string id) => Path.Combine(Recording(id), "transcript.jsonl");
    public string Alerts(string id) => Path.Combine(Recording(id), "alerts.json");
    public string AlertFrames(string id) => Path.Combine(Recording(id), "alerts");
    public string Answers(string id) => Path.Combine(Recording(id), "answers.jsonl");
    public string Sheet(string id, Guid clip) => Path.Combine(Recording(id), "sheets", $"{clip}.json");
    public string Subtitles(string id, Guid clip) => Path.Combine(Recording(id), "subs", $"{clip}.ass");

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
