using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>A step looks at its paths of settings.json before it starts anything: a wrong one is the same at every attempt.</summary>
internal static class SettingsPaths
{
    /// <returns>Null: a program is a full path to a file or a name from PATH, a model only a full path; "whisper" is a folder.</returns>
    public static StepResult.Error? Missing(DataFolder folder, params string[] names)
    {
        try
        {
            foreach (var name in names)
                Existing(folder, name);
            return null;
        }
        catch (RefusedException e)
        {
            return new(e.Message);
        }
    }

    /// <summary>The steps "video" and "chat" take only full paths (SRC-4).</summary>
    public static string FullPath(DataFolder folder, string name) => Existing(folder, name, fullOnly: true);

    private static string Existing(DataFolder folder, string name, bool fullOnly = false)
    {
        var path = folder.Setting(name);
        // The key and not the path itself: it goes to `status` and to the log (LOG-2).
        if ((fullOnly || name is not ("python" or "ffmpeg" or "ffprobe" or SelectionStep.ServerSetting)) && !Path.IsPathFullyQualified(path))
            throw new SettingsException($"нужен полный путь к {name} в settings.json");
        return Exists(path, isFolder: name == "whisper") ? path : throw new SettingsException($"путь {name} из settings.json не найден");
    }

    private static bool Exists(string path, bool isFolder)
    {
        if (Path.IsPathFullyQualified(path))
            return isFolder ? Directory.Exists(path) : File.Exists(path);
        return Path.GetFileName(path) == path && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(place => Path.Combine(place.Trim('"'), path)).Any(file => File.Exists(file) || File.Exists(file + ".exe"));
    }
}
