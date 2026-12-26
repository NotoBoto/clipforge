using System.Text.Json;
using ClipForge.Engine.Montage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Montage;

[TestClass]
public class EditListTests
{
    /// <summary>The form the worker writes: snake_case, seconds of the recording.</summary>
    private static readonly string Sheet = """
        {
          "version": 1, "clip": "11111111-2222-3333-4444-555555555555", "start": 100, "end": 120.5,
          "scenes": [
            {"start": 100, "end": 110, "kind": "face", "crop": {"x": 656, "y": 0, "width": 606, "height": 1080}, "path": [{"time": 100, "x": 656}, {"time": 101, "x": 700.5}]},
            {"start": 110, "end": 115, "kind": "screen_cam", "cam_crop": {"x": 0, "y": 0, "width": 438, "height": 312}, "screen_crop": {"x": 894, "y": 0, "width": 1012, "height": 1080}},
            {"start": 115, "end": 120.5, "kind": "screen"}
          ],
          "words": [{"start": 101, "end": 101.5, "text": "слово"}],
          "style": STYLE
        }
        """.Replace("STYLE", File.ReadAllText(Path.Combine(Style.Folder, "style.json")));

    [TestMethod]
    public void Edl1_TheSheetIsReadAsTheWorkerWritesIt()
    {
        var sheet = EditList.Parse(Sheet);
        CollectionAssert.AreEqual(new[] { SceneKind.Face, SceneKind.ScreenCam, SceneKind.Screen }, sheet.Scenes.Select(s => s.Kind).ToArray());
        Assert.AreEqual(new CropPoint(101, 700.5), sheet.Scenes[0].Path![1]);
        Assert.AreEqual(sheet.ToJson(), EditList.Parse(sheet.ToJson()).ToJson());
    }

    [TestMethod]
    [DataRow("\"version\": 1", "\"version\": 2")]
    [DataRow("\"end\": 120.5,\n  \"scenes\"", "\"end\": 99,\n  \"scenes\"")]
    [DataRow("\"start\": 110", "\"start\": 111")]
    [DataRow("\"width\": 606", "\"width\": 0")]
    [DataRow("\"cam_crop\"", "\"cam\"")]
    [DataRow("\"time\": 101", "\"time\": 100")]
    [DataRow("\"max_lines\": 2", "\"max_lines\": 3")]
    [DataRow("\"scenes\": [", "\"scenes\": [null, ")]
    [DataRow("\"words\": [", "\"words\": [null, ")]
    [DataRow("\"path\": [", "\"path\": [null, ")]
    [DataRow("#FFE500", "yellow")]
    [DataRow("\"Montserrat-ExtraBold.ttf\"", "\"../x.ttf\"")]
    public void Edl1_AWrongSheetIsRefused(string from, string to)
    {
        Assert.Contains(from, Sheet);
        Assert.ThrowsExactly<InvalidDataException>(() => EditList.Parse(Sheet.Replace(from, to)));
    }

    [TestMethod]
    [DataRow("\"kind\": \"screen\"", "\"kind\": \"other\"")]
    [DataRow("\"font_size\": 100,", "")]
    [DataRow("\"text\": \"слово\"", "\"text\": null")]
    public void Edl1_AnIncompleteSheetIsRefused(string from, string to)
    {
        Assert.Contains(from, Sheet);
        Assert.Throws<JsonException>(() => EditList.Parse(Sheet.Replace(from, to)));
    }

    [TestMethod]
    public void Edl2_TheLookComesFromTheFile()
    {
        var look = Style.Load();
        Assert.AreEqual((100, 6, 120, 660, 2), (look.FontSize, look.Outline, look.SideMargin, look.BottomMargin, look.MaxLines));
        Assert.AreEqual((true, WideScreen.Crop, 30, 20), (look.FaceTracking, look.WideScreen, look.Fps, look.Crf));

        var other = Style.Parse(File.ReadAllText(Path.Combine(Style.Folder, "style.json")).Replace("\"font_size\": 100", "\"font_size\": 80"));
        var ass = Subtitles.ToAss([], other, new FontWidth(Path.Combine(Style.FontFolder, other.FontFile)));
        StringAssert.Contains(ass, "Style: W,Montserrat ExtraBold,80,&H00FFFFFF,&H00000000,0,1,6,0,2,120,120,660");
    }
}
