using System.Text;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline;

/// <summary>CMD-4: one process for one data folder. Windows lets go of the file even when the process is killed; the file itself stays.</summary>
internal sealed class FolderLock : IDisposable
{
    /// <summary>After "window" goes the signal to it: <see cref="WindowSignal.Holder"/>.</summary>
    public const string Window = "window", Command = "command";

    private readonly FileStream file;

    private FolderLock(FileStream file) => this.file = file;

    /// <param name="holder">Who takes it: the others are told what to close (WIN-1, UI-11).</param>
    /// <returns>Null: another process has it.</returns>
    public static FolderLock? Take(DataFolder folder, string holder)
    {
        FileStream file;
        try
        {
            // The others may only read who holds it.
            file = new FileStream(PathOf(folder), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        }
        catch (IOException e) when (e.HResult == unchecked((int)0x80070020)) // ERROR_SHARING_VIOLATION
        {
            return null;
        }

        try
        {
            file.SetLength(0);
            file.Write(Encoding.ASCII.GetBytes(holder));
            file.Flush();
            return new FolderLock(file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static bool IsWindow(string holder) => holder.Split(' ')[0] == Window;

    /// <summary>Who holds the lock now; empty when it is not known.</summary>
    public static string Holder(DataFolder folder)
    {
        try
        {
            using var file = new FileStream(PathOf(folder), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return ""; // of a program of stage 2: it lets nobody read
        }
    }

    public void Dispose() => file.Dispose();

    private static string PathOf(DataFolder folder) => Path.Combine(folder.Root, "clipforge.lock");
}
