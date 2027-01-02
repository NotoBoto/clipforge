namespace ClipForge.Engine.Data;

/// <summary>CMD-7: how the program learns where its data are. These refusals are seen at the start, never at a step.</summary>
public static class DataPointer
{
    /// <summary>CMD-7: next to the program, the full path of its data folder; tools/install_app.ps1 writes it.</summary>
    public const string FileName = "data-folder.txt";

    /// <summary>CMD-7: the variable, otherwise what the installation has written. Such a folder must already have its base: an empty one would hide the loss.</summary>
    /// <param name="variable">The value of CLIPFORGE_DATA.</param>
    /// <param name="program">The folder of the program.</param>
    /// <returns>Null: neither is there.</returns>
    public static string? Find(string? variable, string program)
    {
        var pointer = Path.Combine(program, FileName);
        if (!string.IsNullOrWhiteSpace(variable) || !File.Exists(pointer))
            return variable;
        string path;
        try
        {
            path = File.ReadAllText(pointer).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RefusedException($"Не прочитать файл с адресом папки данных: {pointer}", e);
        }

        if (!Path.IsPathFullyQualified(path))
            throw new RefusedException($"В файле {pointer} нет полного пути к папке данных. Впишите его одной строкой и откройте ClipForge снова.");
        if (DataFolder.Given(path) is not { } folder)
            throw new RefusedException($"Папки данных нет: {path}. Верните её на место или исправьте путь в файле {pointer}.");
        if (new FileInfo(folder.Database) is not { Exists: true, Length: > 0 } && !Restore.IsUnfinished(folder))
            throw new RefusedException($"В папке данных нет базы ClipForge: {path}. Новую пустую программа вместо неё не создаёт. Верните файл clipforge.db на место или исправьте путь в файле {pointer}.");
        return path;
    }
}
