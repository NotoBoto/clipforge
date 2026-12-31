using ClipForge.Engine.Selection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Selection;

[TestClass]
public class RepliesTests
{
    [TestMethod]
    [DataRow("""{"score": 35, "reason": "Обычный комментарий."}""", 35)]
    [DataRow("<think>\nОтрывок {про} настройки.\n</think>\n\n```json\n{\"score\": 12, \"reason\": \"\"}\n```", 12)]
    [DataRow("""Вот оценка: {"score": 140, "reason": "Смешно"} Надеюсь, помог!""", 100)]
    [DataRow("""{"score": 84.5}""", 84)]
    [DataRow("""{"score": "высокая"}""", null)]
    [DataRow("""{"score": true}""", null)]
    [DataRow("""{"score": 70, "reason": "оборвано""", null)]
    [DataRow("", null)]
    public void SEL_14_FirstPass(string reply, int? score) => Assert.AreEqual(score, Replies.First(reply)?.Score);

    [TestMethod]
    public void SEL_14_SecondPassSkipsAClipWithoutNumbers()
    {
        var clips = Replies.Second("""
            {"clips": [{"start": 100, "end": 131.5, "score": 80, "caption": "", "reason": " Развязка. "},
            {"start": "?", "end": 150, "score": 50}, 7]}
            """);

        Assert.AreEqual(new Proposal(100, 131.5, 80, "Развязка."), clips!.Single());
        Assert.IsEmpty(Replies.Second("""{"clips": []}""")!);
        Assert.IsNull(Replies.Second("""{"clips": [{"start": "?", "end": 150, "score": 50}, 7]}"""));
        Assert.IsNull(Replies.Second("нет клипов"));
        Assert.IsNull(Replies.Second("""{"clips": 5}"""));
    }

    [TestMethod]
    [DataRow("""{"reason": "та же история", "same_topic": true}""", true)]
    [DataRow("""{"reason": "другое", "same_topic": false}""", false)]
    [DataRow("""{"reason": "", "same_topic": "true"}""", null)]
    [DataRow("""{"same_topic": true}""", null)]
    [DataRow("[]", null)]
    public void SEL_8_ReplyAboutTheTopic(string reply, bool? same) => Assert.AreEqual(same, Replies.SameTopic(reply));

    [TestMethod]
    [DataRow("""{"caption": " «Спор за десять секунд». "}""", "Спор за десять секунд")]
    [DataRow("""{"caption": ""}""", "")]
    [DataRow("""{"caption": "\ud83d"}""", "")]
    [DataRow("не JSON", null)]
    public void CAP_4_EmptyCaptionIsAnAnswer(string reply, string? caption) => Assert.AreEqual(caption, Replies.Caption(reply));
}
