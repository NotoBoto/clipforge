using System.Text;
using System.Text.Json;

namespace ClipForge.Engine.Data;

/// <summary>FILE-2, FILE-3: a ready file appears only whole. A check returns null or what is wrong, without the contents.</summary>
public static class ReadyFile
{
    /// <summary>name.part.mp4: the extension stays last, TwitchDownloader and ffmpeg choose the format by it.</summary>
    public static string Part(string path) => Path.ChangeExtension(path, ".part" + Path.GetExtension(path));

    /// <summary>
    /// Check, flush, rename; for a folder too. The mark in the base comes after it (<see cref="Steps.Complete"/>).
    /// </summary>
    public static void Commit(string path, Func<string, string?> check)
    {
        var part = Part(path);
        if ((Path.Exists(part) ? check(part) : "файла нет") is { } wrong)
            throw new InvalidDataException($"{Path.GetFileName(path)}: {wrong}");
        // Whatever has the ready name is the step's own: a stranger's was put aside before the step began.
        if (Directory.Exists(part))
        {
            foreach (var file in Directory.EnumerateFiles(part, "*", SearchOption.AllDirectories))
                Flush(file);
            Delete(path);
            Directory.Move(part, path);
            return;
        }

        Flush(part);
        File.Move(part, path, overwrite: true);
    }

    public static string? CheckJson(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var _ = JsonDocument.Parse(file);
            return null;
        }
        catch (JsonException)
        {
            return "не читается как JSON";
        }
    }

    /// <summary>Every line is JSON; no lines at all is fine (a recording without speech, ASR-4).</summary>
    public static string? CheckJsonLines(string path)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false, throwOnInvalidBytes: true));
        var number = 0;
        try
        {
            while (reader.ReadLine() is { } line)
            {
                number++;
                using var _ = JsonDocument.Parse(line);
            }

            return null;
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException)
        {
            return $"строка {number} не читается как JSON";
        }
    }

    internal static void Delete(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else
            File.Delete(path);
    }

    internal static void Flush(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        file.Flush(flushToDisk: true);
    }

    /// <summary>A file or folder the base does not know, or an own video that was rejected, keeps its contents under another name (rule 11).</summary>
    internal static void PutAside(string path, TimeProvider clock)
    {
        if (Path.Exists(path))
            Directory.Move(path, DataFolder.Free($"{path}.unknown-{Database.FileStamp(clock)}")); // moves files too
    }
}
