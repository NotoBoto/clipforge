using ClipForge.Engine.Selection;
using System.Runtime.CompilerServices;

namespace ClipForge.Engine.Tests.Selection;

[TestClass]
public class TranscriptTests
{
    // The step "speech" has to write exactly this file in worker/tests/test_speech.py.
    private static string Example([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "Fixtures", "transcript_example.jsonl");

    [TestMethod]
    public void ASR_2_ReadsTheWords() =>
        CollectionAssert.AreEqual(
            new Word[] { new(0.5, 1.1, "Привет,", Confidence: 0.988m), new(1.25, 1.9, "чат.", Confidence: 0.5m) },
            Transcript.Read(Example()));

    [TestMethod]
    [DataRow("", true)]
    [DataRow("""{"s": 0, "e": 1, "text": "раз"}""", false)]
    [DataRow("""{"words": [{"s": 0, "w": "раз"}]}""", false)]
    [DataRow("null", false)]
    [DataRow("""{"words": null}""", false)]
    [DataRow("""{"words": [null]}""", false)]
    [DataRow("""{"words": [{"s": 0, "e": 1, "w": null}]}""", false)]
    [DataRow("""{"words": [{"s": 0, "e": 1, "w": "раз", "p": "?"}]}""", false)]
    [DataRow("""{"words": [{"s": 0, "e": 1""", false)]
    public void ASR_2_ASR_4_EmptyIsNoSpeechAndAnotherFormatIsAnError(string text, bool good)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, text);
            if (good)
                Assert.IsEmpty(Transcript.Read(file));
            else
                Assert.ThrowsExactly<InvalidDataException>(() => Transcript.Read(file));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
