using ClipForge.Engine.Processes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Processes;

/// <summary>RUN-3 and STEP-9 on a clock moved by hand.</summary>
[TestClass]
public class HangClockTests
{
    private readonly ManualTime time = new();

    [TestMethod]
    public void Run3_Limits()
    {
        Assert.AreEqual(new HangLimit(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), true), HangLimit.Python);
        Assert.AreEqual(new HangLimit(TimeSpan.FromMinutes(5)), HangLimit.Ffmpeg);
        Assert.AreEqual(new HangLimit(TimeSpan.FromMinutes(10)), HangLimit.TwitchDownloader);
    }

    [TestMethod]
    public void Run3_PythonHasTenMinutesToLoadAndFiveBetweenLines()
    {
        var clock = new HangClock(HangLimit.Python, time);
        Assert.AreEqual(601, SecondsUntilHung(clock));

        clock = new HangClock(HangLimit.Python, time);
        clock.Alive();
        Assert.AreEqual(301, SecondsUntilHung(clock));
    }

    [TestMethod]
    public void Step9_SleepStartsTheLimitAnew()
    {
        var clock = new HangClock(HangLimit.Ffmpeg, time);
        for (var n = 0; n < 200; n++)
        {
            time.Add(TimeSpan.FromSeconds(1));
            Assert.IsFalse(clock.IsHung());
        }

        time.Add(TimeSpan.FromHours(8));
        Assert.IsFalse(clock.IsHung());
        Assert.AreEqual(301, SecondsUntilHung(clock));
    }

    private int SecondsUntilHung(HangClock clock)
    {
        for (var n = 1; ; n++)
        {
            time.Add(TimeSpan.FromSeconds(1));
            if (clock.IsHung())
            {
                return n;
            }
        }
    }
}
