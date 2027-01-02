using System.Text.RegularExpressions;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>DEL-1, SAFE-1, SAFE-2: nothing is deleted without the user, nothing is called safe, nothing goes out.</summary>
[TestClass]
public sealed partial class KeepingTests : IDisposable
{
    private readonly Bench bench = new();

    public void Dispose() => bench.Dispose();

    [TestMethod]
    public async Task Del1_NoVideoAndNoClipIsEverDeleted()
    {
        await bench.FillAsync();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        var kept = Files();
        Assert.HasCount(3, kept); // the video and two clips

        // No room before the second recording and in the middle of its download, until it is an error.
        await bench.DoAsync($"add channel_one {Bench.Second}");
        var waits = 0;
        bench.Free = () => waits < 3 ? 0 : 1000 * Bench.GiB;
        bench.OnWait = () => waits++;
        bench.Behaviors[StepName.Video] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.DiskFull());
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.IsGreaterThan(2, waits);
        CollectionAssert.AreEqual(kept, Files());

        bench.Behaviors.Clear();
        bench.Folder.Clock.Time += TimeSpan.FromDays(366);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.Second}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.IsSubsetOf(kept, Files());
        Assert.HasCount(6, Files());

        // Back to the copy of the first day: the base knows nothing of these files, and they stay.
        kept = Files();
        Assert.AreEqual(0, (await bench.DoAsync($"restore {Backup.Copies(bench.Folder.Data)[0]}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(kept, Files());

        List<string> Files() => [.. Directory.EnumerateFiles(bench.Folder.Data.Root, "*.mp4", SearchOption.AllDirectories).Order()
            .Select(f => $"{f}: {File.ReadAllText(f)}")];
    }

    /// <summary>DEL-1: no step and no loop can reach the code that deletes, only the command and the buttons (WIN-4, DEL-6).</summary>
    [TestMethod]
    public void Del1_OnlyTheUserDeletes()
    {
        CollectionAssert.AreEquivalent(new[] { "Commands.cs", "Actions.cs" }, Calls(@"\bDeletion\.(?!LinkTo\()"));
        CollectionAssert.AreEquivalent(new[] { "Actions.cs" }, Calls(@"\bChannelDeletion\.Delete\("));
        // The loop ends what the user has begun: the files of the numbers that only Delete above writes down.
        CollectionAssert.AreEquivalent(new[] { "Actions.cs", "Loop.cs" }, Calls(@"\bChannelDeletion\.Finish\("));
        CollectionAssert.AreEquivalent(new[] { "ChannelDeletion.cs" }, Calls(@"INSERT\b[^;]*\bINTO deletions\b"));

        string[] Calls(string code) => [.. Sources().Where(s => Regex.IsMatch(s.Text, code)).Select(s => s.Name)];
    }

    [TestMethod]
    public async Task Safe1_EveryClipSaysItWasNotChecked()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Render] = (_, start, _) =>
            Task.FromResult<StepResult?>(start == 1 ? new StepResult.Error("нарочно") : null);
        await bench.DoAsync("run");
        Change("UPDATE clips SET state = 'Unchecked', safety = 'not_checked' WHERE state = 'Waiting'"); // as after the update (UPD-1)
        var clips = (await bench.DoAsync("status")).Output.Split('\n').Where(l => l.StartsWith("  клип ", StringComparison.Ordinal)).ToList();
        Assert.HasCount(2, clips);
        Assert.EndsWith(", не собрался", clips[0].TrimEnd());
        Assert.EndsWith(" готов, не проверен", clips[1].TrimEnd());

        void Change(string sql)
        {
            using var database = bench.Folder.Open();
            database.Connection.Execute(sql);
        }
    }

    /// <summary>UPD-1, CLIP-1: only the result of <see cref="Verdict.Of"/> takes the place of "not checked", and only one file writes it and the state of a clip; the default is in the schema.</summary>
    [TestMethod]
    public void Safe1_OnlyTheResultOfTheCheckSaysItWasChecked()
    {
        foreach (var code in new[] { "UPDATE clips SET state = 'Waiting'", "UPDATE clips SET edit = NULL,\n    state\n = $state", "UPDATE clips\nSET safety\n= $x", "INSERT INTO clips (id, state) VALUES" })
            Assert.MatchesRegex(SetsTheCheck(), code);
        var found = Sources().Concat(Sources("*.sql")).SelectMany(s => SetsTheCheck().Matches(s.Text).Select(m => $"{s.Name}: {m.Value}")).ToArray();
        CollectionAssert.AreEquivalent(new[]
        {
            "003_checks.sql: UPDATE clips SET state =",
            "ClipStates.cs: UPDATE clips SET state =", // Move, by the table of CLIP-2
            "ClipStates.cs: UPDATE clips SET safety =", // Conclude
            "ClipStates.cs: UPDATE clips SET safety =", // Forget
        }, found);
        var states = Sources().Single(s => s.Name == "ClipStates.cs").Text;
        Assert.Contains("SET safety = $verdict WHERE id = $id\", (\"$verdict\", JsonSerializer.Serialize(verdict,", states);
        Assert.Contains("SET safety = '{NotChecked}',", states);
    }

    /// <summary>
    /// Whoever begins to work with the files of the clips is added here on purpose, after a look at rule 6.
    /// The screens of a recording (REC-6) and of clips, and the affairs of publishing (NOTE-10), are not in the list: only their lines in <see cref="OnTheScreen"/> may know the files. They look
    /// whether the file is there and give its path to explorer.exe.
    /// ClipStates only reads the MP4 to count its hash (CLIP-3).
    /// Publisher sends it out (docs/PUBLISH_SPEC.md): only an accepted clip, which PublisherTests hold.
    /// FileCheck gives the MP4 to ffprobe and ffmpeg, which only read it (TECH-1).
    /// ICheck only names the clips a part looks at (`run.Clips`), not their files.
    /// VideoStep is here for recordings.video_path, a column of the same name; ChannelFields for the number of clips in a profile.
    /// </summary>
    [TestMethod]
    public void Safe2_ClipsGoOutOnlyThroughThePublisher()
    {
        foreach (var code in new[] { "File.Copy(folder.Clip(clip), to)", "clips.Select(folder.Clip)", "clips.Select(x.Clip)",
            "Func<Guid, string> path = data.Clip;", "Directory.GetFiles(x.Clips)", "var from = job.Folder.Clips;", "Path.Combine(root, \"clips\", name)", "root + @\"\\clips\\\"", "root + \"/clips/\"",
            "foreach (var (_, _, _, path) in now.Clips) File.Copy(path!, to)", "item.Clips.Select(Send)", "File.Copy(row.ClipFile!, to)", "row is { ClipFile: { } file }", "http.PostAsync(url, new StringContent(row.ClipFile!))", "Send(page.Clips)" })
            Assert.MatchesRegex(KnowsClipFiles(), code);
        var sources = Sources();
        foreach (var (name, lines) in OnTheScreen)
        {
            var at = sources.FindIndex(s => s.Name == name);
            var text = sources[at].Text;
            foreach (var line in lines)
            {
                Assert.AreEqual(2, text.Split(line).Length, $"{name}: {line}");
                text = text.Replace(line, "");
            }

            Assert.DoesNotMatchRegex(TouchesFilesOrNetwork(), text, name);
            sources[at] = (name, ClipsOfTheScreen().Replace(text, ""));
        }

        // XAML could hand the path to any code: it only asks whether there is one.
        var bindings = Sources("*.xaml").SelectMany(s => s.Text.Split('\n')).Where(l => l.Contains("ClipFile")).Select(l => l.Trim()).ToArray();
        CollectionAssert.AreEqual(new[] { "<DataTrigger Binding=\"{Binding ClipFile}\" Value=\"{x:Null}\">" }, bindings);

        // The window starts nothing else.
        Assert.IsEmpty(sources.Where(s => s.Text.Contains("using System.Windows", StringComparison.Ordinal) && s.Text.Contains("Process.Start(", StringComparison.Ordinal)).Select(s => s.Name));
        CollectionAssert.IsSubsetOf(sources.Where(s => KnowsClipFiles().IsMatch(s.Text)).Select(s => s.Name).ToArray(),
            new[] { "SelectionResult.cs", "Status.cs", "RenderStep.cs", "VideoStep.cs", "DataFolder.cs", "Deletion.cs", "ChannelDeletion.cs", "ChannelFields.cs", "ClipStates.cs", "ICheck.cs", "Publisher.cs", "FileCheck.cs", "SecondTranscript.cs", "SpeechCheck.cs" });
        // The only way out: the folder Publishing, and the places that lead to it. Only one line of it publishes.
        CollectionAssert.AreEquivalent(new[]
        {
            "PublishSettings.cs", "Schedule.cs", "Releases.cs", "ReleaseFile.cs", "ZernioKey.cs", "IRecipient.cs", "Zernio.cs", "Publisher.cs",
            "ClipStates.cs", "Journal.cs", "Restore.cs", "Session.cs", "Surroundings.cs",
            // SET-8: the block of the settings; it turns the publishing on and off and sends nothing itself.
            "PublishState.cs", "PublishBlock.cs", "PublishDesk.cs", "ScreenState.cs", "PublishBlock.xaml.cs", "PublishCard.xaml.cs", "PublishStreamer.xaml.cs", "SettingsScreen.xaml.cs", "MainWindow.xaml.cs", "App.xaml.cs",
            // The screen of clips: says where a clip goes, asks for it again and takes it out of the queue.
            "RecordingsState.cs", "ClipPublication.cs", "ClipsPage.cs", "ClipsScreen.xaml.cs",
            // NOTE-10: the overview says that the publishing waits for the user.
            "PublishAffairs.cs", "StandingClips.cs", "Affairs.cs", "Attention.cs", "OverviewScreen.xaml.cs",
            // DEL-6: takes the clips of a deleted channel out of the queue; the question only says "TikTok".
            "ChannelDeletion.cs", "ChannelDeletionQuestion.cs",
        }, Sources().Where(s => Recipient().IsMatch(s.Text)).Select(s => s.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "Publisher.cs" }, Sources().Where(s => s.Text.Contains("to.SendAsync(", StringComparison.Ordinal)).Select(s => s.Name).ToArray());
    }

    private static readonly Dictionary<string, string[]> OnTheScreen = new()
    {
        ["RecordingsState.cs"] = ["folder.Clip(r.GetGuid(1)) is var file && File.Exists(file) ? file : null"],
        ["RecordingPage.cs"] = ["c.Clip.ClipFile))],"],
        ["RecordingWords.cs"] = [],
        ["RecordingScreen.xaml.cs"] = [ // to the end of the method: `file` lives till there
            """
                    if (((ClipRow)((FrameworkElement)sender).DataContext).ClipFile is { } file && File.Exists(file))
                        explorer($"{how}\"{file}\"");
                }
            """],
        // The screen of clips (INB-2, REC-6): gives the path to the player of Windows and to explorer.exe.
        ["ClipsPage.cs"] = ["Clip.ClipFile is not null && Stored.Verdict", ": clip.ClipFile is null ? ", "hasFile ? item.ClipFile : null,\n                hasFile", "entry.HasFile ? item.ClipFile : null,\n            CanWatch", "(next.Clip.Id, next.Clip.ClipFile!)",
            "Find(last.Clip)", "Id == former?.Id && ClipFile == former.ClipFile"],
        ["ClipPlayer.cs"] = [],
        ["ClipPublication.cs"] = [],
        ["StandingClips.cs"] = [], // NOTE-10: only the number of the clip whose file does not open
        ["PublishAffairs.cs"] = [], // NOTE-10: only the number of an unclear clip
        ["ClipsScreen.xaml.cs"] = [
            "ShowInFolder(view?.Clip?.ClipFile);", "If(clip.ClipFile is not null);", "if (clip.ClipFile is null)", "if (view?.Clip?.ClipFile is null || !isOpened)", "ShowInFolder(row.ClipFile);", "OpenClip(now.Clip);",
            """
                    if (clip?.ClipFile is not { } file)
                    {
                        prepared = null;
                        player.Close();
                        return;
                    }
            """,
            "player.Open(view!.Clip!.ClipFile!, 0, play: true);",
            """
                    if (File.Exists(file)) // otherwise Explorer would open some other folder; the row will say so in a second
                        Window.StartExplorer($"/select,\"{file}\"");
                }
            """],
        ["MainWindow.xaml.cs"] = ["""Explorer { get; init; } = arguments => Process.Start("explorer.exe", arguments)?.Dispose();""", "Browser { get; init; } = page => Process.Start(PageOf(page))?.Dispose();",
            "new RecordingScreen(id, StartExplorer)",
            """
                internal void StartExplorer(string arguments)
                {
                    try
                    {
                        Explorer(arguments);
                    }
                    catch (Win32Exception) // UI-10: a step may be going, so the program stays
                    {
                        Say("Не открыто: Windows не смогла запустить Проводник.");
                    }
                }
            """],
    };

    private static List<(string Name, string Text)> Sources(string kind = "*.cs")
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ClipForge.slnx")))
            root = root.Parent!;
        var files = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), kind, SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\")).Select(f => (Path.GetFileName(f), File.ReadAllText(f).ReplaceLineEndings("\n"))).ToList();
        Assert.IsGreaterThan(2, files.Count);
        return files;
    }

    [GeneratedRegex(@"UPDATE\s+clips\s+SET\b[^;""]*?\b(state|safety)\s*=|INSERT\s+INTO\s+clips\b[^;""]*?\b(state|safety)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SetsTheCheck();

    // Whatever the variable is called, but for the lists of clips: `profile.Clips` and `found.Clips` of SelectionStep, and the section of the menu; those of the screen — <see cref="ClipsOfTheScreen"/>, only in its files.
    // shortcut: `x.Clip` kept in a variable instead of being called or passed is not seen; the reviewer looks at that.
    [GeneratedRegex(@"\.Clip\(|\([\w.]+\.Clip\)|([Ff]older|[Dd]ata)\.Clip\b|(?<!\b(profile|found|Section))\.Clips\b(?!\()|(?<!name=""|string\? )\bClipFile\b|\bvideo_path\b|[\\/]clips[\\/""]|Combine\([^;]*""clips""")]
    private static partial Regex KnowsClipFiles();

    [GeneratedRegex(@"\b(item|now)\.Clips\b")]
    private static partial Regex ClipsOfTheScreen();

    [GeneratedRegex(@"\bFile\.|\bFile(Stream|Info)\b(?!\(folder\.Video\()|\b(CopyTo|MoveTo|OpenRead|Clipboard|DataObject)\b|Stream(Reader|Writer)|System\.(IO\.|Net\b)|Http|Socket|WebClient|Process\.Start")]
    private static partial Regex TouchesFilesOrNetwork();

    [GeneratedRegex("tiktok|zernio|upload|publish|recipient", RegexOptions.IgnoreCase)]
    private static partial Regex Recipient();
}
