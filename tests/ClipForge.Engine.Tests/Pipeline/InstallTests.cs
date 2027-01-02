using System.Diagnostics;
using System.Runtime.CompilerServices;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>INST-1…INST-4: tools/install_app.ps1 on invented data, with the real program of the terminal. The word in a file of theirs tells the builds apart.</summary>
[TestClass]
public sealed class InstallTests : IDisposable
{
    private const string Word = "ClipForge.App.word.txt";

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
        var asked = await RunAsync(1, "-Undo");
        foreach (var word in (string[])["вернутся на проверку", "даже решённое до установки", "очередь публикации опустеет", "«Продолжить»", "второй раз не уйдут", "-WithBase"])
            Assert.Contains(word, asked);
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
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(App, "ClipForge.App.ping.exe"));
        using (var other = Process.Start(new ProcessStartInfo(Path.Combine(App, "ClipForge.App.ping.exe"), ["-n", "600", "127.0.0.1"]) { CreateNoWindow = true })!)
        {
            Assert.Contains("запущена", await InstallAsync(1, "three"));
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
        using (File.OpenRead(Path.Combine(App, Word)))
            await InstallAsync(1, "three");
        Assert.AreEqual(("two", "one"), (Build(App), Build(Previous))); // the way back is still there
        CollectionAssert.AreEquivalent(new[] { "app", "app.previous", "base.previous.db" }, Names());

        // The second rename fails: the first ones are taken back.
        var coming = Path.Combine(Program, "app.new", DataPointer.FileName);
        var refused = InstallAsync(1, "three");
        await FakeStep.Until(() => File.Exists(coming), "the new build is copied");
        using (new FileStream(coming, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            await refused;
        Assert.AreEqual(("two", "one"), (Build(App), Build(Previous)));

        // Killed between the two renames.
        await InstallAsync(0, "three");
        Directory.Move(App, Path.Combine(Program, "app.new"));
        await InstallAsync(0, "four");
        Assert.AreEqual(("four", "two"), (Build(App), Build(Previous)));

        // Killed after the first rename, and after the last one.
        Directory.Move(Previous, Path.Combine(Program, "app.old"));
        await RunAsync(1, "-From", empty);
        Assert.AreEqual(("four", "two"), (Build(App), Build(Previous)));
        File.Copy(Path.Combine(Program, "base.previous.db"), Path.Combine(Program, "base.new.db"));
        File.WriteAllText(Path.Combine(Program, "base.previous.db"), "of the build before");
        await RunAsync(1, "-From", empty);
        Assert.IsGreaterThan(1000, new FileInfo(Path.Combine(Program, "base.previous.db")).Length);
        CollectionAssert.AreEquivalent(new[] { "app", "app.previous", "base.previous.db" }, Names());

        Directory.Move(App, Path.Combine(Program, "app.new"));
        await RunAsync(0, "-Undo");
        Assert.AreEqual("two", Build(App));
    }

    /// <summary>Rule 11: next to the folder of the program lies the data folder, and it is called app too.</summary>
    [TestMethod]
    public async Task Inst1_AWrongFolderOfTheProgramNeverTouchesData()
    {
        using var other = new Bench();
        await bench.FillAsync();
        await other.FillAsync();
        var data = Path.Combine(Root, "data");
        foreach (var name in new[] { "app", "app.previous", "app.new", "app.old" })
        {
            Copy(bench.Folder.Data.Root, Path.Combine(data, name));
            Directory.CreateDirectory(Path.Combine(data, name, "recordings"));
            File.WriteAllText(Path.Combine(data, name, "recordings", "video.mp4"), "видео");
            var before = Files(data);
            List<string[]> calls = [["-From", Make("one"), "-Data", other.Folder.Data.Root]];
            if (name == "app") // one check before any of the ways
                calls.AddRange([["-From", Make("one"), "-Data", Path.Combine(data, name)], ["-Undo", "-WithBase", "-Data", other.Folder.Data.Root]]);
            foreach (var call in calls)
            {
                await RunAsync(1, call, data);
                CollectionAssert.AreEqual(before, Files(data), $"{name} {call[0]}");
            }

            Directory.Delete(Path.Combine(data, name), recursive: true);
        }

        // Something else of the user, and data inside a program.
        Directory.CreateDirectory(Path.Combine(data, "app"));
        File.WriteAllText(Path.Combine(data, "app", "notes.txt"), "x");
        await RunAsync(1, ["-From", Make("one"), "-Data", other.Folder.Data.Root], data);
        Copy(Make("one"), Path.Combine(data, "app"));
        Copy(bench.Folder.Data.Root, Path.Combine(data, "app", "my data"));
        await RunAsync(1, ["-From", Make("two"), "-Data", other.Folder.Data.Root], data);
        Assert.IsTrue(File.Exists(Path.Combine(data, "app", "my data", "clipforge.db")));
        await RunAsync(1, ["-From", Make("two"), "-Data", other.Folder.Data.Root], bench.Folder.Data.Root);
    }

    /// <summary>Rule 11: what the user has put into a folder that will be deleted.</summary>
    [TestMethod]
    [DataRow("app.old", "mine.mp4")]
    [DataRow("app", "mine.mp4")]
    [DataRow("app.previous", @"d\clipforge.db.restore")]
    [DataRow("app.previous", @"worker\d\clipforge.db.restore")]
    public async Task Inst1_FilesOfTheUserAreNotDeleted(string folder, string file)
    {
        await bench.FillAsync();
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        var path = Path.Combine(Program, folder, file);
        Directory.CreateDirectory(Path.Combine(Program, folder, "Montage"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        var before = Files(Program);
        Assert.Contains(Path.GetFileName(file.Split('\\')[0] == "d" ? "d" : file), await InstallAsync(1, "two"));
        await RunAsync(1, "-Undo");
        CollectionAssert.AreEqual(before, Files(Program));
    }

    /// <summary>INST-1: otherwise the way back to the really former build would be lost.</summary>
    [TestMethod]
    public async Task Inst1_TheSameBuildIsNotInstalledTwice()
    {
        await bench.FillAsync();
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        await InstallAsync(0, "two");
        var python = Directory.CreateDirectory(Path.Combine(App, "worker", "__pycache__")).FullName; // the program has worked
        File.WriteAllText(Path.Combine(python, "a.pyc"), "x");
        var copy = Path.Combine(Program, "base.previous.db");
        var before = File.ReadAllBytes(copy);
        using (var database = bench.Folder.Open())
            Engine.Channels.Channel.AddRecording(database, "channel_one", Bench.Second);
        Assert.Contains("уже стоит", await InstallAsync(0, "two"));
        Kept();

        // Killed after the last rename: what was begun is finished, and the builds stay as they are.
        File.Move(copy, Path.Combine(Program, "base.new.db"));
        File.WriteAllText(copy, "of the build before");
        Copy(Make("zero"), Path.Combine(Program, "app.old"));
        Assert.Contains("уже стоит", await InstallAsync(0, "two"));
        Kept();

        void Kept()
        {
            Assert.AreEqual(("two", "one"), (Build(App), Build(Previous)));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(copy));
            CollectionAssert.AreEquivalent(new[] { "app", "app.previous", "base.previous.db" }, Names());
        }
    }

    [TestMethod]
    public async Task Inst3_ABrokenReturnOfTheBaseIsRepeated()
    {
        await bench.FillAsync();
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        await InstallAsync(0, "two");
        // As `restore` leaves it, killed before its last rename.
        File.WriteAllText(Base + ".restore", "x");
        var aside = Directory.CreateDirectory(Path.Combine(bench.Folder.Data.Backups, "replaced-20270101-120000")).FullName;
        File.Move(Base, Path.Combine(aside, "clipforge.db"));
        Assert.Contains("-Undo -WithBase", await InstallAsync(1, "three"));
        await RunAsync(1, "-Undo");
        await RunAsync(0, "-Undo", "-WithBase");
        Assert.AreEqual(("one", 1), (Build(App), bench.Look(d => Queue.Read(d).Count)));
        Assert.IsTrue(File.Exists(Path.Combine(aside, "clipforge.db")));
    }

    [TestMethod]
    public async Task Inst1_OneProgramHasOneDataFolder()
    {
        using var other = new Bench();
        await bench.FillAsync();
        await other.FillAsync();
        await InstallAsync(0, "one", "-Data", bench.Folder.Data.Root);
        await InstallAsync(0, "two", "-Data", bench.Folder.Data.Root.ToUpperInvariant() + "\\");
        Assert.Contains("расходятся", await InstallAsync(1, "three", "-Data", other.Folder.Data.Root));
        Assert.Contains("расходятся", await RunAsync(1, "-Undo", "-Data", other.Folder.Data.Root));
        File.WriteAllText(Path.Combine(Previous, DataPointer.FileName), other.Folder.Data.Root);
        Assert.Contains("расходятся", await RunAsync(1, "-Undo")); // it would open other data
        Assert.AreEqual(("two", "one"), (Build(App), Build(Previous)));
    }

    /// <summary>The command of the user has no paths. A copy of the script with invented folders, an invented repository and a stand-in for dotnet.</summary>
    [TestMethod]
    public async Task Inst1_TheUserWritesNoPaths()
    {
        await bench.FillAsync();
        var (repository, here) = (Path.Combine(Root, "repository"), Path.Combine(Root, "here"));
        var script = Path.Combine(Directory.CreateDirectory(Path.Combine(repository, "tools")).FullName, "install_app.ps1");
        const string real = @"'C:\dev\clipforge-data\data'";
        var words = File.ReadAllText(Script());
        Assert.HasCount(2, words.Split(real));
        File.WriteAllText(script, words.Replace(real, $"'{here}'"), new System.Text.UTF8Encoding(true));
        Copy(bench.Folder.Data.Root, Path.Combine(here, "app"));
        var tools = Directory.CreateDirectory(Path.Combine(Root, "stand-in")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(Root, "temp")).FullName; // never the real one
        File.WriteAllText(Path.Combine(tools, "dotnet.cmd"), $"@xcopy /E /I /Y /Q \"{Make("one")}\" %4 >nul\r\n");

        Assert.Contains("основной папки", await Here(1)); // not a repository
        await Git("init", "-q", "-b", "stage-04-x");
        await Git("-c", "user.name=x", "-c", "user.email=x@example.com", "commit", "-q", "--allow-empty", "-m", "x");
        Assert.Contains("основной папки", await Here(1));
        Assert.Contains("основной папки", await Here(1, "-Undo"));
        Assert.IsFalse(Directory.Exists(Path.Combine(here, "program")));
        await Git("branch", "-m", "main");
        var stray = Path.Combine(Directory.CreateDirectory(Path.Combine(repository, "src")).FullName, "Stray.cs");
        File.WriteAllText(stray, "");
        Assert.Contains("Stray.cs", await Here(1)); // it would be compiled into the program
        File.Delete(stray);

        // Left by starts that were killed; only a part of a build is ours to delete.
        var (left, strange, working) = (Left(999999999), Left(999999998), Left(Environment.ProcessId));
        File.WriteAllText(Path.Combine(strange, "mine.mp4"), "x");
        Assert.Contains(await Git("log", "-1", "--format=%h"), await Here(0));
        Assert.AreEqual((false, true, true), (Directory.Exists(left), Directory.Exists(strange), Directory.Exists(working)));
        Assert.HasCount(2, Directory.GetDirectories(temp, "clipforge-build-*"));
        File.WriteAllText(Path.Combine(Make("one"), Word), "two");
        await Here(0);
        Assert.AreEqual(Path.Combine(here, "app"), File.ReadAllText(Path.Combine(here, "program", "app", DataPointer.FileName)));
        await Here(0, "-Undo");
        Assert.AreEqual("one", Build(Path.Combine(here, "program", "app")));
        foreach (var file in Directory.GetFiles(repository, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git makes its own read-only, and the test could not clean up

        Task<string> Here(int code, params string[] arguments) => StartAsync(code, script, arguments, start =>
        {
            start.Environment["PATH"] = $"{tools};{start.Environment["PATH"]}";
            start.Environment["TEMP"] = start.Environment["TMP"] = temp;
        });

        string Left(int process)
        {
            var folder = Directory.CreateDirectory(Path.Combine(temp, $"clipforge-build-{process}")).FullName;
            File.WriteAllText(Path.Combine(folder, "ClipForge.App.dll"), "");
            return folder;
        }

        async Task<string> Git(params string[] arguments)
        {
            using var git = Process.Start(new ProcessStartInfo("git", ["-C", repository, .. arguments]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
            var output = await git.StandardOutput.ReadToEndAsync();
            await git.WaitForExitAsync();
            Assert.AreEqual(0, git.ExitCode);
            return output.Trim();
        }
    }

    /// <summary>Called in an open terminal, it leaves no variable: the variable comes before the file.</summary>
    [TestMethod]
    public async Task Inst1_TheVariableDoesNotStayInTheTerminal()
    {
        await bench.FillAsync();
        var call = Path.Combine(Root, "call.ps1");
        File.WriteAllText(call, "param($Script, $To, $From, $Data)\r\n& $Script -To $To -From $From -Data $Data\r\nWrite-Host \"[$env:CLIPFORGE_DATA]\"\r\n");
        Assert.Contains("[]", await StartAsync(0, call, ["-Script", Script(), "-To", Program, "-From", Make("one"), "-Data", bench.Folder.Data.Root]));
        Assert.AreEqual("one", Build(App));
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    private static string[] Files(string folder) => [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order()];

    private static string Build(string folder) => File.ReadAllText(Path.Combine(folder, Word));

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
        File.WriteAllText(Path.Combine(folder, Word), word);
        // Whatever else is at the top of the real build, by its name only: a new library that the script does not know fails here.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        foreach (var project in new[] { "ClipForge.App", "ClipForge.Cli" })
            foreach (var entry in new DirectoryInfo(Path.Combine(Path.GetDirectoryName(Script())!, "..", "src", project, "bin", output.Parent!.Name, output.Name)).GetFileSystemInfos())
                if (Path.Combine(folder, entry.Name) is var path && !Path.Exists(path))
                {
                    if (entry is DirectoryInfo)
                        Directory.CreateDirectory(path);
                    else
                        File.WriteAllText(path, "");
                }

        return folder;
    }

    private Task<string> InstallAsync(int code, string word, params string[] more) => RunAsync(code, ["-From", Make(word), .. more]);

    private Task<string> RunAsync(int code, params string[] arguments) => RunAsync(code, arguments, Program);

    private static Task<string> RunAsync(int code, string[] arguments, string to) => StartAsync(code, Script(), ["-To", to, .. arguments]);

    private static async Task<string> StartAsync(int code, string path, string[] arguments, Action<ProcessStartInfo>? change = null)
    {
        var start = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path, .. arguments])
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, // the script sets it, whatever the language of Windows is
        };
        start.Environment.Remove("CLIPFORGE_DATA");
        change?.Invoke(start);
        using var script = Process.Start(start)!;
        var output = await script.StandardOutput.ReadToEndAsync();
        await script.WaitForExitAsync();
        Assert.AreEqual(code, script.ExitCode, output);
        return output;
    }

    private static string Script([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "tools", "install_app.ps1"));
}
