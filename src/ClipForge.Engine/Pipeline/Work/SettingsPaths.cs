using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>A step looks at its paths of settings.json before it starts anything: a wrong one is the same at every attempt.</summary>
internal static class SettingsPaths
{
    /// <returns>Null: a program is a full path to a file or a name from PATH, "whisper" is a full path to a folder.</returns>
    public static StepResult.Error? Missing(DataFolder folder, params string[] names)
    {
        try
        {
            // The key and not the path itself: it goes to `status` and to the log (LOG-2).
            return names.FirstOrDefault(name => !Exists(folder.Setting(name), isFolder: name == "whisper")) is { } wrong
                ? new($"путь {wrong} из settings.json не найден")
                : null;
        }
        catch (RefusedException e)
        {
            return new(e.Message);
        }
    }

    private static bool Exists(string path, bool isFolder)
    {
        if (Path.IsPathFullyQualified(path))
            return isFolder ? Directory.Exists(path) : File.Exists(path);
        return !isFolder && Path.GetFileName(path) == path && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(place => Path.Combine(place.Trim('"'), path)).Any(file => File.Exists(file) || File.Exists(file + ".exe"));
    }
}
