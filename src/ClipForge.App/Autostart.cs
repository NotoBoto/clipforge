using System.IO;
using System.Security;
using ClipForge.Engine;
using Microsoft.Win32;

namespace ClipForge.App;

/// <summary>SET-3: "Запускать вместе с Windows", for this user only. Nothing is written until the user turns it on.</summary>
/// <param name="read">The value of this program under a key of the current user; null: none.</param>
/// <param name="write">Null deletes the value.</param>
/// <param name="program">The full path.</param>
internal sealed class Autostart(Func<string, object?> read, Action<string, object?> write, string program)
{
    /// <summary>In the command of Windows: only the icon in the tray, no window.</summary>
    public const string Quiet = "--tray";

    internal const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run",
        Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"; // where the task manager turns it off

    private string Command => $"\"{program}\" {Quiet}";

    /// <summary>On only if Windows will really start this very program.</summary>
    public bool IsOn
    {
        get => string.Equals(read(Run) as string, Command, StringComparison.OrdinalIgnoreCase) && !IsOffInWindows;
        set
        {
            if (value && IsOffInWindows)
                write(Approved, null);
            write(Run, value ? Command : null);
        }
    }

    /// <summary>SET-3: the program was moved, and Windows would start a file that is no longer there. A copy that is still there stays as it is.
    /// Never to a folder app.previous and the like: the installation keeps a former build there (INST-4).</summary>
    public void Follow()
    {
        if (Path.GetFileName(Path.GetDirectoryName(program))?.StartsWith("app.", StringComparison.OrdinalIgnoreCase) == true)
            return;
        try
        {
            if (read(Run) is string former && former.StartsWith('"') && former.EndsWith($"\" {Quiet}", StringComparison.Ordinal)
                && former.IndexOf('"', 1) is > 1 and var end && !File.Exists(former[1..end]))
                write(Run, Command);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or SecurityException)
        {
            // the switch in the settings shows that it is off
        }
    }

    private bool IsOffInWindows => read(Approved) is byte[] and [var state, ..] && state % 2 == 1;

    /// <summary>Tests put a key of their own here.</summary>
    internal static RegistryKey User { get; set; } = Registry.CurrentUser;

    public static Autostart OfWindows() => new(
        key =>
        {
            using var values = User.OpenSubKey(key);
            return values?.GetValue(Product.Name);
        },
        (key, value) =>
        {
            using var values = User.CreateSubKey(key);
            if (value is null)
                values.DeleteValue(Product.Name, throwOnMissingValue: false);
            else
                values.SetValue(Product.Name, value);
        }, Environment.ProcessPath!);
}
