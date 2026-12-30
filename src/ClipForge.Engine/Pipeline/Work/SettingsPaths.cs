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
            foreach (var name in names)
                Existing(folder, name);
            return null;
        }
        catch (RefusedException e)
        {
            return new(e.Message);
        }
    }

    /// <summary>The step "video" takes only full paths (SRC-4).</summary>
    public static string FullPath(DataFolder folder, string name) => Existing(folder, name, fullOnly: true);

    private static string Existing(DataFolder folder, string name, bool fullOnly = false)
    {
        var path = folder.Setting(name);
        if ((!fullOnly || Path.IsPathFullyQualified(path)) && Exists(path, isFolder: name == "whisper"))
            return path;
        // The key and not the path itself: it goes to `status` and to the log (LOG-2).
        throw new RefusedException($"путь {name} из settings.json не найден");
    }

    private static bool Exists(string path, bool isFolder)
    {
        if (Path.IsPathFullyQualified(path))
            return isFolder ? Directory.Exists(path) : File.Exists(path);
        return !isFolder && Path.GetFileName(path) == path && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(place => Path.Combine(place.Trim('"'), path)).Any(file => File.Exists(file) || File.Exists(file + ".exe"));
    }
}
