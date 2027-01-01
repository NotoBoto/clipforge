using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Tests.Cameras;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>CAM-9, CAM-10, CAM-11, CHN-4 without a window: the windows, their banners, the sum. The frames are empty: nothing pulls a rectangle to an edge.</summary>
[TestClass]
public class CameraWindowsTests
{
    private const double Length = 1600; // the scenes are at 100, 300, 500…
    private static readonly Picture Empty = PlacesTests.Draw();
    private static readonly Rect A = new(100, 100, 400, 300), B = new(1000, 600, 400, 300), Ad = new(700, 20, 200, 60), Ad2 = new(700, 900, 200, 60);

    private readonly ManualTime clock = new();
    private CameraPage page = null!;
    private int actions; // of the user

    [TestInitialize]
    public void Begin() => page = Make(Few(4));

    private static CameraDraft Few(int scenes, CameraDraft? of = null) => (of ?? CameraDraft.New("1", Length)) is var draft ? draft with { Scenes = [.. draft.Scenes.Take(scenes)] } : null!;

    private CameraPage Make(CameraDraft draft) => new(draft, Length, draft.Scenes.Select(s => KeyValuePair.Create(s.At, Empty)), clock);

    private void Press(params CameraButton[] buttons)
    {
        foreach (var button in buttons)
        {
            clock.Add(TimeSpan.FromSeconds(0.9));
            Assert.Contains(button, page.Buttons.Select(b => b.Button), page.Title);
            page.Press(button);
            actions++;
        }
    }

    private bool Save()
    {
        actions++;
        clock.Add(TimeSpan.FromSeconds(0.9));
        return page.Save();
    }

    private static double At(int scene) => 200 * scene - 100;

    private void Draw(Rect place)
    {
        actions++;
        page.Down(place.X, place.Y, 1);
        page.Move(place.X + place.Width, place.Y + place.Height);
        page.Up();
        Assert.IsNull(page.Mine);
    }

    /// <summary>A new rectangle and "Верно".</summary>
    private void Mark(int scene, Rect place)
    {
        page.Open(At(scene));
        if (page.CanRemove)
            page.Remove();
        Draw(place);
        Assert.AreEqual(place, page.Now.Place);
        Press(CameraButton.Right);
    }

    /// <summary>The right side of the rectangle that is here goes to the right, and "Верно".</summary>
    private void Widen(int scene, int points)
    {
        page.Open(At(scene));
        var place = page.Now.Place!;
        page.Down(place.X + place.Width, place.Y + place.Height / 2, 5);
        page.Up();
        for (var i = 0; i < points; i++)
            page.Arrow(1, 0, false);
        Press(CameraButton.Right);
    }

    private void Drag(int scene, Rect to)
    {
        page.Open(At(scene));
        var place = page.Now.Place!;
        page.Down(place.X + place.Width / 2, place.Y + place.Height / 2, 5);
        page.Move(to.X + to.Width / 2, to.Y + to.Height / 2);
        page.Up();
        Assert.AreEqual(to, page.Now.Place);
        Press(CameraButton.Right);
    }

    private void Answer(CameraButton button, params int[] scenes)
    {
        foreach (var scene in scenes)
        {
            page.Open(At(scene));
            Press(button);
        }
    }

    /// <summary>From the sum: a place for the banner on this scene, confirmed; and back.</summary>
    private void Blur(int scene, params Rect[] places)
    {
        Press(CameraButton.Banners);
        page.Open(At(scene));
        foreach (var place in places)
            Draw(place);
        Press(CameraButton.BlurRight);
        if (page.Stage != CameraStage.Sum)
            Press(CameraButton.EndBanners);
        Assert.AreEqual(CameraStage.Sum, page.Stage);
    }

    private Rect[] Windows => [.. page.Draft.Camera.Places];
    private string Blurred => string.Join("; ", (page.Draft.Blurred ?? new Dictionary<string, IReadOnlyList<Rect>>()).OrderBy(b => b.Key).Select(b => $"{b.Key} {string.Join(' ', b.Value.Select(p => p == Ad ? "ad" : p == Ad2 ? "ad2" : $"{p}"))}"));
    private string Notes => string.Join("; ", page.Notes.Select(n => n.Title));

    [TestMethod]
    public void Cam10_NearIsFourPoints()
    {
        Mark(1, A);
        Mark(2, A with { Width = A.Width + 4 });
        CollectionAssert.AreEqual(new[] { A }, Windows);
        Assert.AreEqual((A, 1), (page.Draft.Scenes[1].Place, page.Draft.Scenes[1].Window)); // exactly, or the layout would not know it
        Mark(3, A with { Width = A.Width + 5 });
        Assert.AreEqual("Сцена 3 из 4. Окошко того же размера и на том же месте, что на сцене 1?", page.Title);
        Assert.AreEqual("Другой размер в том же углу — это другое окошко.", page.Below);
        Assert.AreEqual("То же, взять рамку сцены 1, Другое, оставить новую рамку", string.Join(", ", page.Buttons.Select(b => b.Text)));
        Assert.IsTrue(page.IsHeld); // CAM-8: other buttons
        Press(CameraButton.Same);
        Assert.AreEqual((A, 1, 700), (page.Draft.Scenes[2].Place, page.Draft.Scenes[2].Window, page.Now.At));
        CollectionAssert.AreEqual(new[] { A }, Windows);
    }

    [TestMethod]
    public void Cam10_AFarFrameIsANewWindow()
    {
        Mark(1, A);
        Mark(2, B);
        CollectionAssert.AreEqual(new[] { A, B }, Windows);
        Mark(3, new(300, 100, 401, 300)); // half of the first one and not more
        Assert.HasCount(3, Windows);
    }

    [TestMethod]
    public void Cam10_AnEarlierSceneChangesNothing()
    {
        page = Make(Few(3));
        Mark(2, A);
        Mark(3, A with { X = 103 });
        Mark(1, A with { X = 97 });
        CollectionAssert.AreEqual(new[] { A }, Windows);
        Assert.IsTrue(page.Draft.Scenes.All(s => s is { Window: 1, Place.X: 100 }));
    }

    [TestMethod]
    public void Cam10_ThreeSizesInOneCornerAreThreeWindows()
    {
        Rect[] sizes = [new(0, 0, 526, 305), new(0, 0, 550, 324), new(0, 0, 596, 335)];
        Mark(1, sizes[0]);
        Mark(2, sizes[1]);
        Press(CameraButton.Other);
        Mark(3, sizes[2]);
        Assert.EndsWith("что на сцене 2?", page.Title); // the nearest one
        Press(CameraButton.Other);
        CollectionAssert.AreEqual(sizes, Windows);
        CollectionAssert.AreEqual(new int?[] { 1, 2, 3, null }, page.Draft.Scenes.Select(s => s.Window).ToArray());
    }

    [TestMethod]
    public void Cam10_ADoubleLineIsOneWindow()
    {
        var inner = new Rect(1200, 700, 500, 300);
        Mark(1, inner);
        Mark(2, new(1200, 686, 500, 314));
        Press(CameraButton.Same);
        CollectionAssert.AreEqual(new[] { inner }, Windows);
        Widen(2, 9); // the frame was not at the edge: it is mended for all of them
        Press(CameraButton.Everywhere);
        CollectionAssert.AreEqual(new[] { inner with { Width = 509 } }, Windows);
        Assert.AreEqual((CameraAnswer.Right, Windows[0]), (page.Draft.Scenes[0].Answer, page.Draft.Scenes[0].Place));
    }

    [TestMethod]
    public void Cam10_AWindowThatIsMovedTakesItsBanners()
    {
        Mark(1, A);
        Mark(3, A);
        Mark(2, B);
        Answer(CameraButton.NoWindow, 4);
        Blur(1, Ad);
        Blur(2, Ad2);
        Assert.AreEqual("screen_cam0 ad; screen_cam1 ad2", Blurred);

        Widen(1, 4); // near: mended everywhere without a question
        CollectionAssert.AreEqual(new[] { A with { Width = 404 }, B }, Windows);
        Assert.IsTrue(page.Draft.Scenes is [{ Place.Width: 404, Answer: CameraAnswer.Right }, _, { Place.Width: 404, Answer: CameraAnswer.Right }, _]);
        var alone = new Rect(1200, 200, 400, 300);
        Drag(2, alone); // far, but on this scene only
        CollectionAssert.AreEqual(new[] { A with { Width = 404 }, alone }, Windows);
        Assert.AreEqual("screen_cam0 ad; screen_cam1 ad2", Blurred);

        var there = new Rect(100, 700, 404, 300);
        Drag(1, there);
        Assert.AreEqual("Сцена 1 из 4. Подвинуть окошко и на сцене 3?", page.Title);
        Press(CameraButton.Everywhere);
        CollectionAssert.AreEqual(new[] { there, alone }, Windows);
        Assert.AreEqual((there, CameraAnswer.Right), (page.Draft.Scenes[2].Place, page.Draft.Scenes[2].Answer));
        Assert.AreEqual("screen_cam0 ad; screen_cam1 ad2", Blurred);

        Drag(3, A with { Width = 404 });
        Press(CameraButton.OnlyHere); // the banners stay with the window
        CollectionAssert.AreEqual(new[] { there, alone, A with { Width = 404 } }, Windows);
        Assert.AreEqual("screen_cam0 ad; screen_cam1 ad2", Blurred);
        Assert.AreEqual((1, 3), (page.Draft.Scenes[0].Window, page.Draft.Scenes[2].Window));
    }

    [TestMethod]
    public void Cam10_ASharedWindowIsMovedNearAnother()
    {
        var near = B with { X = B.X + 3 };
        Mark(1, A);
        Mark(3, A);
        Mark(2, B);
        Answer(CameraButton.NoWindow, 4);
        Blur(1, Ad);
        Blur(2, Ad2);
        var begun = page.Draft;

        Drag(1, near);
        Press(CameraButton.OnlyHere);
        CollectionAssert.AreEqual(new[] { A, B }, Windows);
        Assert.AreEqual((2, B, 1), (page.Draft.Scenes[0].Window, page.Draft.Scenes[0].Place, page.Draft.Scenes[2].Window));
        Assert.AreEqual("screen_cam0 ad; screen_cam1 ad2", Blurred);

        page = Make(begun);
        var aside = A with { X = A.X + 20 }; // it covers the window it leaves, and is not compared with it
        Drag(1, aside);
        Press(CameraButton.OnlyHere);
        CollectionAssert.AreEqual(new[] { A, B, aside }, Windows);

        page = Make(begun);
        Drag(1, near);
        Press(CameraButton.Everywhere);
        CollectionAssert.AreEqual(new[] { B }, Windows);
        Assert.IsTrue(page.Draft.Scenes.Take(3).All(s => s.Window == 2 && s.Place == B));
        Assert.IsFalse(page.Draft.IsAnswered(page.Draft.Scenes[0])); // the common list needs an answer
        page.Open(At(4));
        Press(CameraButton.Sum);
        Assert.IsFalse(Save());
        Assert.AreEqual((CameraStage.Banners, At(1)), (page.Stage, page.Now.At));
        Press(CameraButton.BlurRight);
        Assert.AreEqual(At(2), page.Now.At); // every scene of both windows is shown again
        Press(CameraButton.BlurRight);
        Assert.AreEqual(At(3), page.Now.At);
        Press(CameraButton.EndBanners);
        Assert.IsTrue(Save());
        Assert.AreEqual("screen_cam0 ad2 ad", Blurred);
    }

    [TestMethod]
    public void Cam10_Ch6_TheOrderAfterAWindowIsGone()
    {
        var third = new Rect(1200, 100, 300, 200);
        Mark(1, A);
        Mark(2, B);
        Mark(3, third);
        Answer(CameraButton.NoWindow, 4);
        Blur(1, Ad, Ad2);
        Blur(2, Ad);
        Blur(3, Ad2);
        Assert.AreEqual("screen_cam0 ad ad2; screen_cam1 ad; screen_cam2 ad2", Blurred);
        var begun = page.Draft;

        Answer(CameraButton.NoWindow, 1);
        CollectionAssert.AreEqual(new[] { B, third }, Windows);
        Assert.AreEqual("screen_cam0 ad; screen_cam1 ad2", Blurred);
        Assert.AreEqual("Проверьте баннеры; Размытие будет не везде", Notes);
        Assert.StartsWith("Сцена 1: раньше здесь размывались баннеры", page.Notes[0].Text);
        Assert.AreEqual("Сцены 1 и 4: баннеры не отмечены. Если там есть реклама, она будет видна в клипах.", page.Notes[1].Text);
        Mark(1, A with { X = 98 }); // returned before "save"
        CollectionAssert.AreEqual(new[] { A, B, third }, Windows);
        Assert.AreEqual(("screen_cam0 ad ad2; screen_cam1 ad; screen_cam2 ad2", "Размытие будет не везде"), (Blurred, Notes));

        page = Make(begun);
        Answer(CameraButton.Face, 2);
        CollectionAssert.AreEqual(new[] { A, third }, Windows);
        Assert.AreEqual("screen_cam0 ad ad2; screen_cam1 ad2", Blurred);
        var saved = page.Draft.ToSave(null);
        CollectionAssert.AreEqual(new[] { 1, 3 }, saved.Windows.Select(w => w.Number).ToArray());
        CollectionAssert.AreEquivalent(new[] { "w1", "w3" }, saved.Lists.Keys.ToArray());
        Assert.AreEqual(3, saved.LastWindow); // the number is not given again
    }

    [TestMethod]
    public void Cam10_AWindowNextToARemovedOneIsWhole()
    {
        var next = A with { X = 120 }; // the other one is at 100
        Mark(1, A);
        Mark(2, next);
        Press(CameraButton.Other);
        Answer(CameraButton.NoWindow, 3, 4);
        Blur(1, Ad);
        Blur(2, Ad2);
        Assert.AreEqual("screen_cam0 ad; screen_cam1 ad2", Blurred);
        Answer(CameraButton.NoWindow, 1);
        CollectionAssert.AreEqual(new[] { next }, Windows);
        Assert.AreEqual((next, CameraAnswer.Right, "screen_cam0 ad2"), (page.Draft.Scenes[1].Place, page.Draft.Scenes[1].Answer, Blurred));
    }

    [TestMethod]
    public void Cam10_AFrameWithoutAnAnswerHasNoBanners()
    {
        page = Make(Few(2));
        Mark(1, A);
        Answer(CameraButton.NoWindow, 2);
        Blur(1, Ad);
        page.Open(At(2));
        page.Press(CameraButton.AddFrame); // held: nothing
        Press(CameraButton.AddFrame);
        Assert.AreEqual(A, page.Now.Place);
        Drag(2, B);
        CollectionAssert.AreEqual(new[] { A, B }, Windows);
        Assert.AreEqual("screen_cam0 ad", Blurred);
    }

    [TestMethod]
    public void Cam9_TheWayThroughTheBanners()
    {
        Mark(1, A);
        Mark(2, A);
        Answer(CameraButton.NoWindow, 3);
        Answer(CameraButton.Face, 4);
        Assert.AreEqual((CameraStage.Sum, "Проверьте и сохраните", "Баннеры не отмечены"), (page.Stage, page.Heading, Notes));
        Assert.AreEqual("Так будут выглядеть клипы. Изменения подействуют на записи, в которых выбор моментов ещё не начался.", page.UnderHeading);
        Press(CameraButton.Banners);
        Assert.AreEqual("Сцена 1 из 4. Есть ли здесь баннеры?", page.Title);
        Assert.AreEqual("Видите баннер — обведите его мышью. Места действуют на всех сценах, где окошко стоит здесь же: 1 и 2.", page.Below);
        Assert.AreEqual("Баннеров нет, дальше, Закончить с баннерами", string.Join(", ", page.Buttons.Select(b => b.Text)));
        Draw(Ad);
        Assert.AreEqual("Верно, размывать", page.Buttons[0].Text);
        page.Switch(0);
        Assert.AreEqual(("Не размывать, дальше", "Баннер 1, выключен", 0), (page.Buttons[0].Text, page.Boxes.Single().Tag, page.Examples.Single().Blurred.Count));
        page.AddBanner();
        page.RemoveBanner(1);
        page.Switch(0);
        Assert.AreEqual((Ad, true), (page.Boxes.Single().Place, page.Boxes.Single().IsOn)); // it was not lost
        Assert.IsNull(page.Draft.Blurred); // not confirmed yet
        Press(CameraButton.BlurRight);
        Assert.AreEqual((At(2), "screen_cam0 ad", "Сцена 2 из 4. Размыть эти места?"), (page.Now.At, Blurred, page.Title)); // the same list, but this scene is asked about too
        CollectionAssert.AreEqual(new[] { "размыто 1 место", "проверьте", "ответьте", "ответьте" }, page.Thumbs.Select(t => t.Word).ToArray());
        Press(CameraButton.BlurRight);
        Assert.AreEqual(At(3), page.Now.At);
        Assert.EndsWith("Места действуют на всех сценах без окошка.", page.Below);
        Press(CameraButton.BlurRight);
        Assert.EndsWith("Места действуют на всех сценах, где лицо на весь кадр.", page.Below);
        CollectionAssert.AreEqual(new[] { "размыто 1 место", "размыто 1 место", "баннеров нет", "ответьте" }, page.Thumbs.Select(t => t.Word).ToArray());
        Press(CameraButton.EndBanners);
        Assert.AreEqual("Размытие будет не везде", Notes);
        CollectionAssert.AreEqual(new[] { "Баннеры: размыто 1 место", "Баннеры: размыто 1 место", "Баннеров нет", "Баннеры не отмечены" }, page.Cards.Select(c => c.Banners).ToArray());
        Assert.IsTrue(Save());
    }

    /// <summary>CAM-9: one list for several scenes, and the banner is in another place on one of them.</summary>
    [TestMethod]
    [DataRow(CameraButton.Right, "screen_cam0", ", где окошко стоит здесь же: 1 и 2.")]
    [DataRow(CameraButton.NoWindow, "screen", " без окошка.")]
    [DataRow(CameraButton.Face, "face", ", где лицо на весь кадр.")]
    public void Cam9_ABannerInAnotherPlaceOnASceneWithTheSameList(CameraButton answer, string list, string where)
    {
        page = Make(Few(2));
        foreach (var scene in new[] { 1, 2 })
            if (answer == CameraButton.Right)
                Mark(scene, A);
            else
                Answer(answer, scene);
        Blur(1, Ad);
        Press(CameraButton.Banners);
        page.Open(At(2));
        Assert.AreEqual(("Сцена 2 из 2. Размыть эти места?", $"Баннер не закрыт? Отмеченное оставьте как есть, обведите ещё одно место. Вплотную к отмеченному — кнопкой «Добавить место». Включённые места размываются на всех сценах{where}"), (page.Title, page.Below));
        var beside = Ad with { X = Ad.X + Ad.Width + 2 };
        Draw(beside);
        Assert.HasCount(2, page.Examples.Single().Blurred);
        Press(CameraButton.BlurRight);
        Assert.IsTrue(Save());
        var saved = CameraDraft.Parse(page.Draft.ToSave(null).ToJson());
        CollectionAssert.AreEqual(new[] { Ad, beside }, saved.Blurred![list].ToArray());
    }

    [TestMethod]
    public void Cam9_OneSceneWithItsOwnList()
    {
        page = Make(Few(3));
        Mark(1, A);
        Answer(CameraButton.NoWindow, 2);
        Answer(CameraButton.Face, 3);
        foreach (var (scene, where) in new[] { (1, ", где окошко стоит здесь же."), (2, " без окошка."), (3, ", где лицо на весь кадр.") })
        {
            Blur(scene, Ad);
            Press(CameraButton.Banners);
            page.Open(At(scene));
            Assert.AreEqual($"Проверьте, что все баннеры закрыты целиком. Вплотную к отмеченному — кнопкой «Добавить место». Включённые места размываются на всех сценах{where}", page.Below);
            Press(CameraButton.EndBanners);
        }
    }

    /// <summary>CAM-9: a place added on a later scene asks nobody again; one that is made larger neither.</summary>
    [TestMethod]
    public void Cam9_EverySceneIsShownOnce()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Press(CameraButton.Banners);
        List<double> shown = [];
        while (page.Stage == CameraStage.Banners)
        {
            shown.Add(page.Now.At);
            if (shown.Count == 1)
                Draw(Ad);
            if (shown.Count == 3)
            {
                Draw(Ad2);
                Assert.AreEqual("screen ad", Blurred); // not answered: not blurred, and the former one is
                CollectionAssert.AreEqual(new[] { "размыто 1 место", "размыто 1 место", "проверьте", "проверьте" }, page.Thumbs.Select(t => t.Word).ToArray());
            }

            if (shown.Count == 4)
            {
                page.Down(Ad.X + Ad.Width, Ad.Y + Ad.Height / 2, 5);
                page.Move(Ad.X + Ad.Width + 40, Ad.Y + Ad.Height / 2);
                page.Up();
            }

            Press(CameraButton.BlurRight);
        }

        CollectionAssert.AreEqual(new[] { At(1), At(2), At(3), At(4) }, shown);
        Assert.AreEqual("", Notes);
        CollectionAssert.AreEqual(new[] { Ad with { Width = 240 }, Ad2 }, page.Draft.Blurred!["screen"].ToArray());
        Assert.IsTrue(Save());
    }

    /// <summary>CAM-9: a place confirmed on one scene and spoiled on another does not go away in silence.</summary>
    [TestMethod]
    [DataRow("off")]
    [DataRow("removed")]
    [DataRow("moved")]
    public void Cam9_ASceneThatLosesAPlaceIsAskedAgain(string how)
    {
        page = Make(Few(3));
        Answer(CameraButton.NoWindow, 1, 2, 3);
        Press(CameraButton.Banners);
        Draw(Ad);
        Press(CameraButton.BlurRight, CameraButton.BlurRight);
        Assert.AreEqual(At(3), page.Now.At);
        if (how == "off")
            page.Switch(0);
        else if (how == "removed")
            page.RemoveBanner(0);
        else
            page.Arrow(1, 0, false);
        Assert.Contains("Вы изменили место, подтверждённое на сценах 1 и 2. Они откроются ещё раз.", page.Below);
        Assert.DoesNotContain("Отмеченное оставьте", page.Below);
        Assert.AreEqual("screen ad", Blurred);
        var before = page.Draft;
        Press(CameraButton.BlurRight);
        Assert.AreEqual(At(1), page.Now.At);
        if (how == "off")
            page.Switch(0);
        else
            Draw(Ad);
        Press(CameraButton.BlurRight); // it is added: the third scene is not asked again
        Assert.AreEqual(At(2), page.Now.At);
        Press(CameraButton.BlurRight);
        Assert.AreEqual((CameraStage.Sum, ""), (page.Stage, Notes));

        page = Make(before); // the same with "Закончить с баннерами"
        Press(CameraButton.Banners, CameraButton.EndBanners);
        Assert.AreEqual(At(3), page.Now.At);
        Assert.EndsWith("Вы изменили место, подтверждённое на сценах 1 и 2. Они откроются ещё раз.", page.Below);
        Press(CameraButton.BlurSo);
        Assert.AreEqual((CameraStage.Banners, At(1)), (page.Stage, page.Now.At)); // before the sum
        Press(CameraButton.BlurRight, CameraButton.BlurRight);
        Assert.AreEqual((CameraStage.Sum, ""), (page.Stage, Notes));
    }

    [TestMethod]
    public void Cam9_AllPlacesAreOff()
    {
        page = Make(Few(2));
        Answer(CameraButton.NoWindow, 1, 2);
        Press(CameraButton.Banners);
        Draw(Ad);
        page.Switch(0);
        Assert.AreEqual(("Не размывать, дальше", "Видите баннер — включите его место или обведите мышью. Вплотную к отмеченному — кнопкой «Добавить место». Все места выключены, размытия не будет ни на одной сцене без окошка."), (page.Buttons[0].Text, page.Below));
    }

    /// <summary>CAM-12: a draft of a version that did not ask about every scene.</summary>
    [TestMethod]
    public void Cam9_ADraftWithoutTheAnswersOfTheScenes()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Blur(1, Ad);
        page = Make(CameraDraft.Parse((page.Draft with { Scenes = [.. page.Draft.Scenes.Select(s => s with { Seen = null })] }).ToJson()));
        Assert.AreEqual(("screen ad", "Баннеры проверены не на всех сценах"), (Blurred, Notes));
        Assert.AreEqual("Сцены 1, 2, 3 и 4: вы не проверили, все ли баннеры закрыты. Размоются только включённые места, остальная реклама будет видна в клипах.", page.Notes[0].Text);
        Assert.AreEqual("Баннеры: размыто 1 место", page.Cards[0].Banners);
        Press(CameraButton.Banners);
        Assert.StartsWith("Баннер не закрыт? Отмеченное оставьте как есть", page.Below);
        page.Switch(0);
        Assert.Contains(" Вы изменили место, подтверждённое на других сценах. ", page.Below);
        page.Switch(0);
        Press(CameraButton.BlurRight);
        Assert.AreEqual(At(2), page.Now.At);
        Press(CameraButton.EndBanners);
        Assert.IsTrue(Save()); // it may be left so

        // CHN-4: the same recording — what was shown is answered; another one — its scenes were not shown.
        var profile = Marked with { Camera = page.Draft.Camera, Banners = page.Draft.Blurred };
        var saved = page.Draft.ToSave(null).ToJson();
        page = Make(Few(4, CameraDraft.Of(profile, saved, "1", Length, onlyBanners: true)));
        CollectionAssert.AreEqual(new[] { "размыто 1 место", "проверьте", "проверьте", "проверьте" }, page.Thumbs.Select(t => t.Word).ToArray());
        Press(CameraButton.BlurRight, CameraButton.BlurRight, CameraButton.BlurRight);
        Assert.AreEqual((true, ""), (Save(), Notes));
        var former = CameraDraft.Parse(saved);
        Assert.IsTrue(page.Draft.ToSave(former).Scenes.All(s => s.Seen == "screen")); // only the banners: the scenes are of the former marking
        foreach (var (places, seen) in new[] { (new[] { Ad, Ad2 }, "screen"), ([Ad2], null) }) // by another recording
            Assert.AreEqual(seen, (page.Draft with { Recording = "2", Lists = new Dictionary<string, BannerList> { ["screen"] = new([], [.. places.Select(p => new Banner(p))]) } }).ToSave(former).Scenes[0].Seen);
        var other = CameraDraft.Of(profile, saved, "2", Length, onlyBanners: true);
        other = other with { Scenes = [.. other.Scenes.Select(s => other.Told(s, "screen"))] };
        Assert.AreEqual("проверьте", Make(other).Thumbs.Select(t => t.Word).Distinct().Single());
    }

    /// <summary>CAM-10: the question is asked on the scene where the place was changed, and names the others.</summary>
    [TestMethod]
    public void Cam10_TheQuestionIsOnTheSceneThatWasChanged()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Press(CameraButton.Banners);
        Draw(Ad);
        Press(CameraButton.BlurRight, CameraButton.BlurRight);
        Draw(Ad2);
        page.Open(At(4));
        Draw(B);
        Press(CameraButton.EndBanners);
        Assert.AreEqual("Сцена 3 из 4. Вы меняли места здесь и на сцене 4. Сохранить их?", page.Title);
        Assert.AreEqual("Раньше вы ответили: размывать 1 место. Если вернуть, пропадёт то, что вы обвели или сдвинули: 2 места.", page.Below);
        var asked = page.Draft;
        Press(CameraButton.BlurSo);
        Assert.AreEqual((CameraStage.Sum, "", 3), (page.Stage, Notes, page.Draft.Blurred!["screen"].Count));
        page = Make(asked);
        Press(CameraButton.Banners, CameraButton.EndBanners, CameraButton.BlurAsBefore);
        Assert.AreEqual((CameraStage.Sum, "Баннеры проверены не на всех сценах", "screen ad"), (page.Stage, Notes, Blurred));

        page = Make(asked); // confirmed on another scene: the one that was changed is still asked about
        Press(CameraButton.Banners);
        page.Open(At(1));
        Press(CameraButton.BlurRight);
        Assert.AreEqual(At(3), page.Now.At);

        page = Make(asked); // CH-6, CAM-10: not in the saved marking, and not after the places are back
        Assert.DoesNotContain("changed", page.Draft.ToSave(null).ToJson());
        Press(CameraButton.Banners);
        page.Open(At(2));
        page.RemoveBanner(2);
        page.RemoveBanner(1);
        Assert.IsTrue(page.Draft.Scenes.All(s => s.Changed is null));
    }

    /// <summary>CAM-9: nothing is confirmed yet, only "no banners" on the first scene.</summary>
    [TestMethod]
    public void Cam9_TheFirstBannerIsOnALaterScene()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Press(CameraButton.Banners, CameraButton.BlurRight);
        Draw(Ad);
        Assert.StartsWith("Проверьте, что все баннеры закрыты целиком.", page.Below);
        page.Arrow(1, 0, false);
        Assert.DoesNotContain("Вы изменили место", page.Below);
    }

    /// <summary>CAM-9, CAM-10: a scene that was answered, then changed, and confirmed from another one.</summary>
    [TestMethod]
    public void Cam9_AChangedSceneConfirmedFromAnotherOneIsAskedAgain()
    {
        page = Make(Few(2));
        Answer(CameraButton.NoWindow, 1, 2);
        Press(CameraButton.Banners, CameraButton.BlurRight, CameraButton.BlurRight, CameraButton.Banners);
        Draw(Ad);
        page.Open(At(2));
        Press(CameraButton.BlurRight);
        Assert.AreEqual((CameraStage.Banners, At(1)), (page.Stage, page.Now.At));
    }

    /// <summary>CAM-9, CAM-10: the answer about the camera goes away and comes back, and the list has changed meanwhile.</summary>
    [TestMethod]
    public void Cam9_ThePlacesAfterAnotherAnswerAboutTheCamera()
    {
        page = Make(Few(3));
        Answer(CameraButton.NoWindow, 1, 2, 3);
        Press(CameraButton.Banners);
        Draw(Ad);
        Press(CameraButton.BlurRight, CameraButton.BlurRight, CameraButton.BlurRight);
        var begun = page.Draft;
        Answer(CameraButton.Face, 1);
        Press(CameraButton.Banners);
        page.Open(At(2));
        page.RemoveBanner(0);
        Press(CameraButton.BlurRight, CameraButton.BlurRight, CameraButton.EndBanners);
        Answer(CameraButton.NoWindow, 1);
        Assert.AreEqual("Размытие будет не везде", Notes); // the first scene had this place

        page = Make(begun); // the changed scene is of another kind now
        Press(CameraButton.Banners);
        page.Open(At(3));
        Draw(Ad2);
        page = Make(page.Draft);
        Answer(CameraButton.Face, 3);
        Assert.IsFalse(Save());
        Assert.AreEqual((At(1), "Сцена 1 из 3. Вы меняли места для таких сцен. Сохранить их?"), (page.Now.At, page.Title));
    }

    /// <summary>
    /// CAM-9, CAM-10, CAM-12: whatever is pressed, what is blurred changes only by an answer about the banners,
    /// and a scene that counts as answered has every place that was confirmed on it.
    /// </summary>
    [TestMethod]
    public void Cam9_NoConfirmedPlaceGoesAwayInSilence()
    {
        Rect[] frames = [A, A with { X = 130 }, B], ads = [Ad, Ad, Ad2];
        for (var seed = 0; seed < 1000; seed++)
        {
            var random = new Random(seed);
            page = Make(Few(2 + seed % 3));
            Answer(CameraButton.NoWindow, [.. Enumerable.Range(1, 2 + seed % 3)]);
            Dictionary<(double At, string? Key), Rect[]> confirmed = [];
            for (var step = 0; step < 60; step++)
            {
                clock.Add(TimeSpan.FromSeconds(0.9));
                var (before, stage, now) = (page.Draft, page.Stage, page.Now);
                CameraButton? pressed = null;
                switch (random.Next(12))
                {
                    case 0:
                        page.Open(At(random.Next(2 + seed % 3) + 1));
                        break;
                    case 1 when stage != CameraStage.Sum && page.CanDraw:
                        var place = (stage == CameraStage.Camera ? frames : ads)[random.Next(3)];
                        page.Down(place.X, place.Y, 1);
                        page.Move(place.X + place.Width, place.Y + place.Height);
                        page.Up();
                        break;
                    case 2:
                        page.Arrow(random.Next(2) * 2 - 1, 0, random.Next(2) == 0);
                        break;
                    case 3 or 10 when page.Banners.Count > 0:
                        page.Switch(random.Next(page.Banners.Count));
                        break;
                    case 4 when page.Banners.Count > 0:
                        page.RemoveBanner(random.Next(page.Banners.Count));
                        break;
                    case 5:
                        if (page.Save())
                            page = Make(CameraDraft.Parse(page.Draft.ToSave(null).ToJson()));
                        break;
                    case 6:
                        page = Make(CameraDraft.Parse(page.Draft.ToJson()));
                        break;
                    case >= 7 when stage == CameraStage.Sum: // often: an answer about the camera goes away and comes back
                        page.Open(At(random.Next(2 + seed % 3) + 1));
                        clock.Add(TimeSpan.FromSeconds(0.9));
                        page.Press(random.Next(3) == 0 ? CameraButton.Face : CameraButton.NoWindow);
                        break;
                    default:
                        pressed = page.Buttons[random.Next(2) * random.Next(page.Buttons.Count)].Button;
                        page.Press(pressed.Value);
                        break;
                }

                if (pressed is CameraButton.BlurRight or CameraButton.BlurSo)
                {
                    var key = before.Key(now);
                    foreach (var scene in before.Scenes.Where(s => s.At == now.At || (pressed == CameraButton.BlurSo && s.Changed == key && before.Key(s) == key)))
                        confirmed[(scene.At, key)] = [.. BannerList.On(before.List(now).Places)];
                }
                else if (stage is CameraStage.Banners or CameraStage.Finish)
                    Assert.AreEqual(Text(before), Text(page.Draft), $"{seed}, {step}: blurred without an answer");

                foreach (var scene in page.Draft.Scenes.Where(page.Draft.IsAnswered))
                    foreach (var was in confirmed.GetValueOrDefault((scene.At, page.Draft.Key(scene)), []))
                        Assert.IsTrue(page.Draft.List(scene).Blurred.Any(p => p.X <= was.X && p.Y <= was.Y && p.X + p.Width >= was.X + was.Width && p.Y + p.Height >= was.Y + was.Height), $"{seed}, {step}: {was} is lost on the scene at {scene.At}");
            }
        }

        static string Text(CameraDraft draft) => System.Text.Json.JsonSerializer.Serialize(draft.Blurred);
    }

    [TestMethod]
    public void Cam11_NoBannersIsAnAnswerToo()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Assert.AreEqual("Баннеры не отмечены", Notes);
        Press(CameraButton.Banners, CameraButton.BlurRight, CameraButton.BlurRight, CameraButton.BlurRight);
        Assert.AreEqual("Сцена 4 из 4. Есть ли здесь баннеры?", page.Title);
        Press(CameraButton.BlurRight);
        Assert.AreEqual((CameraStage.Sum, ""), (page.Stage, Notes));
    }

    [TestMethod]
    [DataRow(CameraButton.BlurSo, "screen ad ad2")]
    [DataRow(CameraButton.BlurAsBefore, "screen ad")]
    public void Cam10_ChangedPlacesAreAskedAbout(CameraButton answer, string blurred)
    {
        Answer(CameraButton.NoWindow, 1, 2, 3);
        Answer(CameraButton.Face, 4);
        Blur(1, Ad);
        Press(CameraButton.Banners);
        page.Open(At(4));
        Draw(Ad);
        page.Open(At(2));
        Draw(Ad2);
        Assert.AreEqual("screen ad", Blurred);
        Press(CameraButton.EndBanners);
        Assert.AreEqual((CameraStage.Finish, "Сцена 2 из 4. Вы меняли места на этой сцене. Сохранить их?"), (page.Stage, page.Title));
        Assert.AreEqual("Раньше вы ответили: размывать 1 место. Если вернуть, пропадёт то, что вы обвели или сдвинули: 1 место.", page.Below);
        Assert.AreEqual("Размывать так: 2 места, Вернуть как было", string.Join(", ", page.Buttons.Select(b => b.Text)));
        Press(answer);
        Assert.AreEqual(("Если не сохранять, на этой сцене ничего не размоется.", At(4)), (page.Below, page.Now.At));
        Press(CameraButton.BlurAsBefore);
        Assert.AreEqual((CameraStage.Sum, blurred), (page.Stage, Blurred));
        Assert.IsTrue(Save());
    }

    [TestMethod]
    public void Cam10_SaveAsksAboutChangedPlacesToo()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Press(CameraButton.Banners);
        Draw(Ad);
        page = Make(CameraDraft.Parse(page.Draft.ToJson())); // CAM-12: the program was closed
        Assert.AreEqual(CameraStage.Sum, page.Stage);
        Assert.IsFalse(page.Save()); // CAM-8: at once it is held
        Assert.AreEqual(CameraStage.Sum, page.Stage);
        Assert.IsFalse(Save());
        Assert.AreEqual(CameraStage.Finish, page.Stage);
        Press(CameraButton.BlurSo);
        Assert.IsTrue(Save());
        Assert.AreEqual("screen ad", Blurred);
    }

    [TestMethod]
    public void Cam11_NoWindowAtAll()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Assert.AreEqual(CameraKind.None, page.Kind); // suggested by the answers
        Answer(CameraButton.Face, 2);
        Assert.AreEqual(CameraKind.NoWindow, page.Kind);
        Assert.AreEqual(607, page.ClipOf(page.Draft.Scenes[1])[0].From.Width);
        Assert.AreEqual("face", page.Draft.Banners(page.Draft.Scenes[1]));
        page.SetKind(CameraKind.None); // LAY-7: a face is a part of the screen
        Assert.AreEqual((1920, "screen", "Окошка нет, экран целиком"), (page.ClipOf(page.Draft.Scenes[1])[0].From.Width, page.Draft.Banners(page.Draft.Scenes[1]), page.Cards[1].Answer));
        Assert.AreEqual(CameraKind.None, page.Draft.Camera.Kind);
        Mark(1, A);
        Assert.IsNull(page.Kind);
        Assert.AreEqual(CameraKind.Places, page.Draft.Camera.Kind);
    }

    private static readonly Profile Marked = Profile.Parse("""{"name": "channel_one"}""") with
    {
        Camera = new(CameraKind.Places, [A, B]),
        Banners = new Dictionary<string, IReadOnlyList<Rect>> { ["screen_cam0"] = [Ad], ["screen_cam1"] = [Ad2], ["face"] = [Ad] },
    };

    private void Again(bool onlyBanners = false, int scenes = 4) => page = Make(Few(scenes, CameraDraft.Of(Marked, null, "2", Length, onlyBanners)));

    /// <summary>What the program has told about the frame it asks about.</summary>
    private void Tell(string? kind)
    {
        var question = page.Asks!;
        page.Told(question, kind);
        Assert.AreNotEqual(question.At, page.Asks?.At); // it is not asked again
    }

    [TestMethod]
    public void Chn4_AnotherRecording()
    {
        Again();
        CollectionAssert.AreEqual(new[] { A, B }, page.Asks!.Camera.Places.ToArray());
        Tell("screen_cam0");
        Assert.AreEqual((A, "Окошко стояло здесь на прежней записи. Проверьте рамку."), (page.Now.Place, page.Below));
        Tell("face");
        Tell(null); // it fell or hung
        page.Open(At(4));
        var late = page.Asks!;
        Press(CameraButton.NoWindow);
        page.Told(late, "screen_cam1"); // after the answer and against it
        Assert.AreEqual((CameraAnswer.NoWindow, null), (page.Draft.Scenes[3].Answer, page.Draft.Scenes[3].Place));
        foreach (var scene in new[] { 2, 3 })
        {
            page.Open(At(scene));
            Assert.EndsWith("Есть ли здесь окошко с камерой?", page.Title); // no word about a face
            Assert.IsNull(page.Now.Place);
            Press(CameraButton.NoWindow);
        }

        page.Open(At(1));
        Press(CameraButton.Right);
        CollectionAssert.AreEqual(new[] { A, B }, Windows); // the second one was not met
        Assert.AreEqual("Размытие будет не везде; Окошко с прежней записи здесь не встретилось; Баннеры с прежней записи останутся", Notes);
        Assert.IsFalse(Save()); // the banners that came with it need an answer
        Assert.AreEqual((CameraStage.Banners, At(1), "Сцена 1 из 4. Размыть эти места?"), (page.Stage, page.Now.At, page.Title));
        Press(CameraButton.BlurRight, CameraButton.EndBanners);
        Assert.IsTrue(Save());
        Assert.AreEqual("face ad; screen_cam0 ad; screen_cam1 ad2", Blurred);

        var saved = page.Draft.ToSave(null);
        CollectionAssert.AreEqual(new[] { false, true }, saved.Windows.Select(w => w.IsFormer).ToArray());
        var again = Make(saved);
        again.Open(At(1));
        clock.Add(TimeSpan.FromSeconds(0.9));
        again.Press(CameraButton.NoWindow); // the window that was met here goes away like any other
        CollectionAssert.AreEqual(new[] { B }, again.Draft.Camera.Places.ToArray());

        page.RemoveWindow(page.Notes.Single(n => n.Window is not null).Window!.Value);
        CollectionAssert.AreEqual(new[] { A }, Windows);
        Assert.AreEqual("face ad; screen_cam0 ad", Blurred);
    }

    [TestMethod]
    public void Chn4_ANewFrameNearAFormerWindow()
    {
        Again();
        Mark(1, A with { X = 97 });
        Assert.AreEqual((1, A), (page.Draft.Scenes[0].Window, page.Draft.Scenes[0].Place));
        Mark(2, B with { X = B.X + 10 });
        Assert.EndsWith("что на прежней записи?", page.Title);
        Assert.AreEqual("То же, взять прежнюю рамку", page.Buttons[0].Text);
        Press(CameraButton.Same);
        CollectionAssert.AreEqual(new[] { A, B }, Windows);
    }

    [TestMethod]
    public void Chn4_TheSameRecordingAndAProfileWithoutAMarking()
    {
        Mark(1, A);
        Answer(CameraButton.Face, 2, 3, 4);
        var saved = page.Draft.ToSave(null).ToJson();
        var profile = Marked with { Camera = page.Draft.Camera, Banners = null };
        var again = CameraDraft.Of(profile, saved, "1", Length, onlyBanners: false);
        Assert.AreEqual(saved, again.ToJson());
        Assert.AreEqual(CameraStage.Sum, Make(again).Stage);
        var other = CameraDraft.Of(profile, saved, "2", Length, onlyBanners: false);
        Assert.AreEqual((8, 0, 1), (other.Scenes.Count, other.Scenes.Count(s => s.Answer is not null), other.Windows.Single().Number));
        CollectionAssert.AreEqual(new[] { 1, 2 }, CameraDraft.Saved(Marked, null).Windows.Select(w => w.Number).ToArray());
        Assert.IsEmpty(CameraDraft.Of(Marked with { Camera = null, Banners = null }, null, "1", Length, false).Windows);
    }

    [TestMethod]
    public void Cam9_ABannerRemovedUnderTheHand()
    {
        Answer(CameraButton.NoWindow, 1, 2, 3, 4);
        Press(CameraButton.Banners);
        Draw(Ad);
        Draw(Ad2);
        page.Down(Ad2.X + 100, Ad2.Y + 30, 5);
        page.Move(Ad2.X + 150, Ad2.Y + 30);
        page.Remove();
        page.Move(Ad2.X + 200, Ad2.Y + 30);
        page.Up();
        Assert.AreEqual(Ad, page.Draft.List(page.Now).Places.Single().Place);
    }

    /// <summary>CAM-10, CH-6: `channel set` has changed the banners and so cleared the marking, while the banners were being marked here.</summary>
    [TestMethod]
    public void Chn4_TheNumbersOfTheWindowsStayWithTheirBanners()
    {
        var marked = CameraDraft.Saved(Marked, null);
        marked = marked with { LastWindow = 3, Windows = [marked.Windows[0], marked.Windows[1] with { Number = 3 }], Lists = marked.Lists.ToDictionary(l => l.Key == "w2" ? "w3" : l.Key, l => l.Value) };
        var draft = CameraDraft.Of(Marked, marked.ToJson(), "2", Length, onlyBanners: true);
        var saved = draft.ToSave(CameraDraft.Saved(Marked, null));
        Assert.AreEqual(3, saved.LastWindow);
        page = Make(CameraDraft.Of(Marked, saved.ToJson(), "3", Length, onlyBanners: false));
        Assert.AreEqual("face ad; screen_cam0 ad; screen_cam1 ad2", Blurred);
    }

    [TestMethod]
    public void Chn4_OnlyTheBanners()
    {
        var draft = Few(4, CameraDraft.Of(Marked, null, "2", Length, onlyBanners: true));
        page = Make(draft with { Scenes = [.. draft.Scenes.Select((s, i) => i < 3 ? draft.Told(s, new[] { "screen_cam1", "screen", "face" }[i]) : s)] });
        Assert.HasCount(3, page.Scenes); // the kind of the fourth is not known
        Assert.AreEqual((CameraStage.Banners, At(1)), (page.Stage, page.Now.At)); // the places are confirmed, but not on these frames
        Press(CameraButton.BlurRight);
        Assert.EndsWith("Если здесь это не так, возьмите другой кадр этой сцены.", page.Below);
        Draw(Ad);
        Press(CameraButton.BlurRight, CameraButton.BlurRight);
        Assert.AreEqual((CameraStage.Sum, "face ad; screen ad; screen_cam0 ad; screen_cam1 ad2"), (page.Stage, Blurred));
        CollectionAssert.AreEqual(new[] { A, B }, Windows);
        Assert.IsNull(page.Kind);

        page.Press(CameraButton.Find); // "Добавить сцену" of the sum
        Assert.IsNull(page.Asks);
        foreach (var (at, kind) in new (double, string?)[] { (1000, null), (1010, "screen_cam0") })
        {
            page.LookAt(at);
            page.Found(at, Empty);
            Press(CameraButton.AddScene);
            Assert.AreEqual((at, true), (page.Asks!.At, page.IsWaiting));
            Tell(kind);
            Assert.AreEqual(kind is null ? (3, "Этот кадр не получился. Сдвиньте ползунок.") : (4, page.Below), (page.Scenes.Count, page.Below));
        }

        Assert.AreEqual((1010, "screen_cam0"), (page.Now.At, page.Draft.Banners(page.Now)));
        page.LookAt(1050);
        page.Found(1050, Empty);
        Press(CameraButton.AddScene);
        var late = page.Asks!;
        page.Open(At(2)); // the user does not wait
        page.Told(late, "face");
        Assert.AreEqual((At(2), 5), (page.Now.At, page.Scenes.Count));
        var former = CameraDraft.Saved(Marked, null);
        var saved = page.Draft.ToSave(former);
        Assert.AreEqual((former.Recording, 0, 2), (saved.Recording, saved.Scenes.Count, saved.Windows.Count)); // the marking of the camera is as it was
        CollectionAssert.AreEquivalent(new[] { "w1", "w2", "face", "screen" }, saved.Lists.Keys.ToArray());
    }

    /// <summary>
    /// Section 10 of SCREENS_SPEC, four rows of the table: a scene is not there (N = 1), banners on four kinds, one more banner,
    /// marked again by another recording.
    /// </summary>
    [TestMethod]
    public void Acceptance_NoMoreActionsThanPromised()
    {
        // A scene is not there: 13 + N.
        page = Make(CameraDraft.New("1", Length));
        Draw(A);
        Press([CameraButton.Right, .. Enumerable.Repeat(CameraButton.NoWindow, 6)]);
        page.LookAt(1550); // the slider
        actions++;
        page.Found(1550, Empty);
        Press(CameraButton.AddScene);
        Draw(B);
        Press(CameraButton.Right, CameraButton.NoWindow); // the new one and the eighth
        Assert.AreEqual((true, 13 + 1), (Save(), actions));

        // Banners on four kinds of scenes, one on each.
        page = Make(CameraDraft.New("1", Length));
        Draw(A);
        Press(CameraButton.Right);
        Draw(B);
        Press([CameraButton.Right, CameraButton.Face, .. Enumerable.Repeat(CameraButton.NoWindow, 5)]);
        actions = 0;
        Press(CameraButton.Banners);
        while (page.Stage == CameraStage.Banners)
        {
            if (page.Boxes.Count == 0)
                Draw(Ad);
            Press(CameraButton.BlurRight);
        }

        Assert.IsTrue(Save());
        Assert.AreEqual("face ad; screen ad; screen_cam0 ad; screen_cam1 ad", Blurred);
        Assert.AreEqual(14, actions);

        // One more banner.
        actions = 0;
        Press(CameraButton.Banners);
        page.Open(At(2));
        actions++;
        Draw(Ad2);
        Press(CameraButton.BlurRight);
        Assert.AreEqual((true, 5), (Save(), actions));
        Assert.AreEqual("face ad; screen ad; screen_cam0 ad; screen_cam1 ad ad2", Blurred);

        // Marked again, every scene is asked about its banners: no kind without a former list, the screen at the end, the screen between the windows and the face.
        string[] all = ["screen_cam0", "screen_cam1", "face"], windows = ["screen_cam0", "screen_cam1"];
        foreach (var (kinds, lists) in new[]
        {
            (new[] { "screen_cam0", "screen_cam1", "face", "face" }, all),
            (new[] { "screen_cam0", "screen_cam1", "face", null }, all),
            (new[] { "screen_cam0", null, "screen_cam1", "face" }, windows),
        })
        {
            var former = Marked with { Banners = Marked.Banners!.Where(b => lists.Contains(b.Key)).ToDictionary() };
            page = Make(CameraDraft.Of(former, null, "2", Length, onlyBanners: false));
            var told = Enumerable.Range(0, 8).Select(i => kinds[Math.Min(i, 3)]).ToArray();
            foreach (var kind in told)
                Tell(kind);
            actions = 1; // "Изменить отметку"
            Press([.. told.Select(k => k switch { null => CameraButton.NoWindow, "face" => CameraButton.Face, _ => CameraButton.Right })]);
            Assert.IsFalse(Save()); // it leads to the former banners
            while (page.Stage == CameraStage.Banners)
                Press(page.Buttons[0].Button);
            Assert.AreEqual((true, 19), (Save(), actions));
            Assert.AreEqual((lists == all ? "face ad; " : "") + "screen_cam0 ad; screen_cam1 ad2", Blurred);
        }
    }
}
