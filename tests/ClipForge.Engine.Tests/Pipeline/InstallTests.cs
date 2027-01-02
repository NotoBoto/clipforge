using System.Diagnostics;
using System.Runtime.CompilerServices;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>INST-1…INST-4: tools/install_app.ps1 on invented data, with the real program of the terminal. The word in build.txt tells the builds apart.</summary>
[TestClass]
public sealed class InstallTests : IDisposable
{
    private readonly Bench bench = new();
    private readonly TestFolder place = new();

    private string Root => place.Data.Root;
    private string Program => Path.Combine(Root, "a program"); // with a space, as a user may have
    private string App => Path.Combine(Program, "app");
    private string Previous => Path.Combine(Program, "app.previous");
    private string Base => bench.Folder.Data.Database;

    public void Dispose()
    {
        bench.Dispose();
        place.Dispose(); // waits for what Windows still holds after a program has ended
    }

    [TestMethod]
    public async Task Inst1_Inst3_InstalledUpdatedAndBack()
    {
        await bench.FillAsync();
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        Assert.AreEqual(("one", false), (Build(App), Directory.Exists(Previous)));
        Assert.AreEqual(bench.Folder.Data.Root, File.ReadAllText(Path.Combine(App, DataPointer.FileName)));

        var before = bench.Result();
        await InstallAsync(0, "two"); // where the data are is already known
        await InstallAsync(0, "three");
        Assert.AreEqual(("three", "two", before), (Build(App), Build(Previous), bench.Result()));
        CollectionAssert.AreEquivalent(new[] { "app", "app.previous", "base.previous.db" }, Names());

        // The base is of the same version: the former build comes back, and nothing done meanwhile is lost.
        using (var database = bench.Folder.Open())
            Engine.Channels.Channel.AddRecording(database, "channel_one", Bench.Second);
        await RunAsync(0, "-Undo");
        Assert.AreEqual(("two", 2), (Build(App), bench.Look(d => Queue.Read(d).Count)));
        CollectionAssert.AreEquivalent(new[] { "app", "base.previous.db" }, Names());
        await RunAsync(1, "-Undo");
        Assert.AreEqual("two", Build(App));
    }

    /// <summary>INST-3: a base of a newer version comes back only when the user has said so, through DB-8.</summary>
    [TestMethod]
    public async Task Inst3_TheBaseGoesBackOnlyOnRequest()
    {
        await bench.FillAsync();
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        await InstallAsync(0, "two");
        using (var database = bench.Folder.Open())
            database.Connection.Execute("PRAGMA user_version=99"); // as the new build would have left it
        Assert.Contains("-WithBase", await RunAsync(1, "-Undo"));
        Assert.AreEqual(("two", 99L), (Build(App), Version()));

        await RunAsync(0, "-Undo", "-WithBase");
        Assert.AreEqual(("one", (long)Database.Migrations.Count), (Build(App), Version()));
        Assert.Contains("Restored", bench.Look(TestFolder.Events));
        Assert.HasCount(1, Directory.GetDirectories(bench.Folder.Data.Backups, "replaced-*")); // the newer one is not deleted
    }

    [TestMethod]
    public async Task Inst2_NextToAWorkingProgramNothingChanges()
    {
        await bench.FillAsync();
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        await InstallAsync(0, "two");
        using (var only = FolderLock.Take(bench.Folder.Data, "window 1 x"))
        {
            Assert.Contains("ClipForge запущен", await InstallAsync(1, "three"));
            await RunAsync(1, "-Undo");
        }

        // The program of this folder on some other data: the lock is free, the process is there.
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(App, "ping.exe"));
        using (var other = Process.Start(new ProcessStartInfo(Path.Combine(App, "ping.exe"), ["-n", "600", "127.0.0.1"]) { CreateNoWindow = true })!)
        {
            await InstallAsync(1, "three");
            Assert.IsFalse(other.HasExited); // it is never closed for the user
            other.Kill();
            await other.WaitForExitAsync();
        }

        Assert.AreEqual(("two", "one"), (Build(App), Build(Previous)));
        CollectionAssert.AreEquivalent(new[] { "app", "app.previous", "base.previous.db" }, Names());
    }

    [TestMethod]
    public async Task Inst4_ARefusalOrABreakLeavesAWorkingBuild()
    {
        await bench.FillAsync();
        Assert.Contains("-Data", await InstallAsync(1, "one"));
        await InstallAsync(1, "one", "-Data", Root); // no base there
        Assert.IsFalse(File.Exists(Path.Combine(Root, "clipforge.db")));
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        await InstallAsync(0, "two");

        var empty = Directory.CreateDirectory(Path.Combine(Root, "empty")).FullName;
        await RunAsync(1, "-From", empty);
        await RunAsync(1, "-From", App);
        var bad = Make("bad");
        File.Delete(Path.Combine(bad, "ClipForge.Cli.runtimeconfig.json")); // does not start
        await RunAsync(1, "-From", bad);
        Assert.AreEqual(("two", "one"), (Build(App), Build(Previous)));
        CollectionAssert.AreEquivalent(new[] { "app", "app.previous", "base.previous.db" }, Names());

        // A file of the program is open elsewhere: the folder cannot be moved.
        using (File.OpenRead(Path.Combine(App, "build.txt")))
            await InstallAsync(1, "three");
        Assert.AreEqual("two", Build(App));

        // Killed between the two renames.
        await InstallAsync(0, "three");
        Directory.Move(App, Path.Combine(Program, "app.new"));
        await InstallAsync(0, "four");
        Assert.AreEqual(("four", "two"), (Build(App), Build(Previous)));
        Directory.Move(App, Path.Combine(Program, "app.new"));
        await RunAsync(0, "-Undo");
        Assert.AreEqual("two", Build(App));
    }

    private static string Build(string folder) => File.ReadAllText(Path.Combine(folder, "build.txt"));

    private string[] Names() => [.. Directory.GetFileSystemEntries(Program).Select(p => Path.GetFileName(p))];

    private long Version()
    {
        using var connection = Database.Connect(Base);
        return Database.Version(connection);
    }

    /// <summary>A build: the programs of this very one without its tests.</summary>
    private string Make(string word)
    {
        var folder = Path.Combine(Root, word);
        if (Directory.Exists(folder))
            return folder;
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory).Where(f => Path.GetFileName(f) is var name
            && !name.Contains("Tests") && (name.StartsWith("ClipForge.") || name.StartsWith("Microsoft.Data.Sqlite") || name.StartsWith("SQLitePCLRaw") || name.StartsWith("System.Security.Cryptography"))))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        var native = Path.Combine("runtimes", "win-x64", "native", "e_sqlite3.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, native))!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, native), Path.Combine(folder, native));
        File.WriteAllText(Path.Combine(folder, "build.txt"), word);
        return folder;
    }

    private Task<string> InstallAsync(int code, string word, params string[] more) => RunAsync(code, ["-From", Make(word), .. more]);

    private async Task<string> RunAsync(int code, params string[] arguments)
    {
        var start = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Script(), "-To", Program, .. arguments])
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, // the script sets it, whatever the language of Windows is
        };
        start.Environment.Remove("CLIPFORGE_DATA");
        using var script = Process.Start(start)!;
        var output = await script.StandardOutput.ReadToEndAsync();
        await script.WaitForExitAsync();
        Assert.AreEqual(code, script.ExitCode, output);
        return output;
    }

    private static string Script([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "tools", "install_app.ps1"));
}
