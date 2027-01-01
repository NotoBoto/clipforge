using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Tests.Processes;

/// <summary>The imitation of a Python step, worker/tests/fake_worker.py, in a temporary folder.</summary>
internal sealed class FakeStep : IDisposable
{
    public const string Python = "python";
    public const string Module = "tests.fake_worker";

    public string Folder { get; } = Directory.CreateTempSubdirectory("clipforge-test-").FullName;

    public string Out => Path.Combine(Folder, "out.txt");

    public static string Worker { get; } = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "..", "worker"));

    /// <summary>Started the way the application starts a step; only the module is another one.</summary>
    public ProgramStart Start(string what, int seconds = 0)
    {
        var job = Path.Combine(Folder, "job.json");
        File.WriteAllText(job, JsonSerializer.Serialize(new { @do = what, @out = Out, seconds }));
        return ProgramStart.Python(Python, Worker, "fake", job, Module);
    }

    /// <summary>The processes of the "tree" and "orphan" imitations: the step and its child.</summary>
    public Task<Process[]> TreeAsync() => OpenAsync(Out);

    /// <summary>
    /// The working programs that have written their numbers here. Whether they are gone is asked of them, not of the list of all
    /// processes: a program that is gone may still be there for a moment, or its number may already belong to another one.
    /// </summary>
    public static async Task<Process[]> OpenAsync(string numbers)
    {
        await Until(() => File.Exists(numbers) && new FileInfo(numbers).Length > 0, "the program has not begun");
        using var file = new StreamReader(new FileStream(numbers, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); // the rename may still hold it
        return [.. (await file.ReadToEndAsync()).Split(' ').Select(id => Process.GetProcessById(int.Parse(id)))];
    }

    public static async Task Until(Func<bool> done, string otherwise)
    {
        for (var clock = Stopwatch.StartNew(); !done(); await Task.Delay(50))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(30))
            {
                throw new TimeoutException(otherwise);
            }
        }
    }

    public void Dispose() => Directory.Delete(Folder, recursive: true);

    private static string Here([CallerFilePath] string path = "") => path;
}
