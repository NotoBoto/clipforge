using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>INB-1…INB-8 without a window, on the invented clips of the design.</summary>
[TestClass]
public class ClipsPageTests
{
    private static readonly Finding NoDonations = new(CheckPart.Donations, FindingCategory.DonationsNotChecked, FindingKind.Note),
        Music = new(CheckPart.Music, FindingCategory.Music, FindingKind.Note, 5), NoMusic = new(CheckPart.Music, FindingCategory.MusicNotChecked, FindingKind.Note),
        Donation = new(CheckPart.Donations, FindingCategory.DonationNotRead, FindingKind.Doubt, 20),
        Speech = new(CheckPart.Speech, FindingCategory.Hate, FindingKind.Doubt), Cut = new(CheckPart.Subtitles, FindingCategory.WordCutAtEnd, FindingKind.Refusal, 43),
        Betting = new(CheckPart.Speech, FindingCategory.Betting, FindingKind.Refusal, 12, Phrase: "ставьте всё на красное, ссылка в описании"),
        Frozen = new(CheckPart.File, FindingCategory.FrozenPicture, FindingKind.Note, 6, 34), Black = new(CheckPart.File, FindingCategory.BlackFrame, FindingKind.Refusal, 12, 30), Missing = new(CheckPart.File, FindingCategory.FileMissing, FindingKind.Refusal),
        Broken = Missing with { Category = FindingCategory.FileBroken };

    internal static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    internal static ClipItem Clip(int n, ClipState state, double score = 80, string caption = "Клип", double length = 30, double at = 1000, params Finding[] found)
    {
        var isMade = state != ClipState.Making && !found.Any(f => f.Category is FindingCategory.FileMissing);
        return new(Id(n), at, at + length, score, n % 2 == 0 ? "Спокойный, но цельный рассказ: есть начало и вывод." : "Неожиданный поворот и бурная реакция чата.", caption, isMade ? $@"D:\Primer\clips\{n}.mp4" : null)
        {
            Stored = new(Id(n), "", state, isMade ? "AA" : null, state is ClipState.Making or ClipState.Checking or ClipState.Unchecked ? null
                : new(state is ClipState.Doubt or ClipState.Refused ? state : ClipState.Waiting, [.. found.Where(f => f.Kind != FindingKind.Note)], [.. found.Where(f => f.Kind == FindingKind.Note)], Swearing.Allowed),
                null, [], false, false, state != ClipState.Making, false, "{}"),
        };
    }

    internal static RecordingItem Recording(int n, string title, string channel, DateTimeOffset started, params ClipItem[] clips)
    {
        var done = RecordingPageTests.Item(StepName.Render, StepState.Done);
        var id = $"200000000{n}";
        return done with
        {
            Row = done.Row with
            {
                Id = id,
                Steps = [.. done.Row.Steps.Where(s => s.Clip is null), .. clips.Select(c => new StepRow(c.Id.GetHashCode(), id, c.Id, StepName.Render,
                c.Stored!.State == ClipState.Making ? StepState.Queued : StepState.Done, 0, 0, 0, null, false, null, false))]
            },
            ChannelId = channel,
            Channel = channel,
            Title = title,
            StartedAt = started,
            Clips = clips,
        };
    }

    internal static ScreenState State(params RecordingItem[] items) => OverviewTests.State(items) with
    {
        Profiles = [new(new WatchedChannel("primer_kanal_1", "primer_kanal_1", true, null, false, null, false, null, null), Profile.Parse("""{"name": "primer_kanal_1"}"""))],
    };

    private static DateTimeOffset On(int day, int hour = 19, int minute = 5) => new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(3));

    /// <summary>The clips of the design; 9 wait, 5 are not ready.</summary>
    internal static ScreenState Full(bool isJammed = false)
    {
        var state = State(
            Recording(3, "Лепим чашки", "primer_kanal_1", On(20, 17, 40), Clip(12, ClipState.Unchecked, 89, "Чашка без ручки", 30, 1900), Clip(13, ClipState.Unchecked, 82, "Глина победила", 44, 5200), Clip(14, ClipState.Unchecked, 77, "", 25, 8800)),
            Recording(2, "Чиним старый приёмник", "primer_kanal_2", On(29, 18, 0), Clip(1, ClipState.Waiting, 92, "Приёмник заговорил", 28, 3875), isJammed
                    ? Clip(2, ClipState.Checking, 81, "Ищем отвёртку", 34, 9020) with { CheckError = "распознавание речи остановилось, программа попробовала трижды" } : Clip(2, ClipState.Waiting, 81, "Ищем отвёртку", 34, 9020),
                Clip(3, ClipState.Doubt, 79, "Ответ зрителю", 41, 6130, Donation), Clip(4, ClipState.Refused, 76, "Тишина в мастерской", 36, 11240, Black), Clip(15, ClipState.Accepted, 87, "Первый звук", 26, 2050), Clip(16, ClipState.Declined, 72, "Паяльник греется", 48, 1300)),
            Recording(1, "Вечер разговоров", "primer_kanal_1", On(31), Clip(5, ClipState.Waiting, 94, "Чай остыл", 31, 4325, Music, NoDonations), Clip(6, ClipState.Waiting, 88, "", 52, 8110, NoDonations),
                Clip(7, ClipState.Doubt, 90, "Спор о занавесках", 38, 10480, Speech, NoDonations), Clip(8, ClipState.Refused, 86, "Совет напоследок", 45, 12900, Betting, Cut, NoDonations), Clip(9, ClipState.Refused, 70, "Вид из окна", 27, 14020, Missing)),
            Recording(4, "Рисуем карту города", "primer_kanal_1", On(31, 23, 10), Clip(10, ClipState.Checking, 91, "Река не на месте", 33, 2210), Clip(11, ClipState.Making, 84, "Мост в никуда", 29, 5740)));
        return isJammed ? Change(state, 11, c => c with { HasFailed = true }, StepState.Failed) : state;
    }

    /// <summary>The same with TikTok: the clips of one streamer go to an account, those of the other one nowhere; four accepted ones at every stage.</summary>
    internal static ScreenState Published(ScreenState state)
    {
        DateTimeOffset at = new(2027, 1, 5, 12, 0, 0, TimeSpan.FromHours(3));
        const string caption = "Приёмник заговорил", after = "Полные стримы — на канале, ссылка в профиле.\n#приёмник #ремонт #стрим";
        ClipItem Gone(int n, string title, ReleaseState to, string? reason = null, string? url = null) => Clip(n, ClipState.Accepted, 80, title, 30, 14000 + (100 * n)) with
        {
            Release = new(Id(n), Id(n), "", "", 0, 30, "acc_0001", to, 1, at, at, null) { Text = $"{title}\n{after}", Reason = reason, Url = url },
        };
        return state with
        {
            Accounts = [new("acc_0001", "primer_kanal_klipy_video")],
            Publish = new(new(7, at, null), true, null, [new("c1", "primer_kanal_2", "acc_0001", 1)], [new(new("acc_0001", true, 4, 120, 10, 22, "", "", null), null, 1, at.AddHours(2))], at),
            Recordings = state.Recordings with
            {
                Items = [.. state.Recordings.Items.Select(i => i with
                {
                    Clips = [.. i.Clips.Select(c => c with { Stored = c.Stored! with { Plan = i.Channel == "primer_kanal_2" ? ("acc_0001", $"{c.Caption}\n{after}", null) : (null, null, Releases.NoAccount) } })
                        .Select(c => c.Id == Id(15) ? c with { Release = Gone(15, caption, ReleaseState.Queued).Release } : c),
                        .. i.Channel != "primer_kanal_2" ? [] : new[]
                        {
                            Gone(21, "Паяем провод", ReleaseState.Unknown, "Сервис не ответил"), Gone(22, "Ручка нашлась", ReleaseState.Out, url: "https://www.tiktok.com/@primer_kanal_klipy_video/video/1"),
                            Gone(23, "Шкала светится", ReleaseState.NotOut, "Вышел срок годности: клип слишком долго ждал в очереди") is var old ? old with { Stored = old.Stored! with { Plan = ("acc_0001", $"Шкала светится\n{after}", null) } } : null!,
                        }],
                })],
            },
        };
    }

    /// <summary>Another state of one clip.</summary>
    internal static ScreenState Change(ScreenState state, int clip, Func<StoredClip, StoredClip> change, StepState? render = null) => state with
    {
        Recordings = state.Recordings with
        {
            Items = [.. state.Recordings.Items.Select(i => i with
            {
                Clips = [.. i.Clips.Select(c => c.Id == Id(clip) ? c with { Stored = change(c.Stored!) } : c)],
                Row = i.Row with { Steps = [.. i.Row.Steps.Select(s => s.Clip == Id(clip) && render is { } to ? s with { State = to, Attempts = 3, Reason = "программа закончилась с кодом 1" } : s)] },
            })],
        },
    };

    private static ScreenState To(ScreenState state, int clip, ClipState to) => Change(state, clip, c => c with { State = to });

    private readonly ManualTime clock = new();
    private readonly ClipsMemory memory = new();

    private ClipsPage Page(ClipList? list = null, int? opened = null) => new(clock, memory, list, opened is { } n ? Id(n) : null);
    private void After(double seconds) => clock.Add(TimeSpan.FromSeconds(seconds));

    /// <summary>A page that is ready for a decision.</summary>
    private ClipsPage Ready(ScreenState state, int clip, ClipList? list = null, int? opened = null)
    {
        memory.Current = Id(clip);
        var page = Page(list, opened);
        page.Look(state);
        page.Film = Film.Seen;
        After(1);
        return page;
    }

    [TestMethod]
    public void Inb1_EveryClipIsInOneList_TheReasonsAndTheButtons()
    {
        var state = Full(isJammed: true);
        var page = Page(ClipList.NotReady);
        var now = page.Look(state);
        Assert.AreEqual((8, 6, null), (now.Waiting, now.NotReady, now.Clip));
        CollectionAssert.AreEqual(new[] { "Без вас не сдвинутся", "", "Программа доделает сама" }, now.Groups.Select(g => g.Heading).ToArray());
        Assert.AreEqual(("", "Клипы сделаны до обновления, программа их ещё не проверяла.", "Проверить клипы: 3", ""), (now.Groups[0].Check, now.Groups[1].Lead, now.Groups[1].Check, now.Groups[2].Check));
        var made = now.Groups[0].Rows[0];
        Assert.AreEqual(("Мост в никуда", true, true, false), (made.Title, made.CanRetry, made.CanDecline, made.CanWatch));
        StringAssert.StartsWith(made.State, "Не собрался: ");
        var check = now.Groups[0].Rows[1];
        Assert.AreEqual(("Проверка не закончилась: распознавание речи остановилось, программа попробовала трижды", false, true, true), (check.State, check.CanRetry, check.CanDecline, check.CanWatch));
        Assert.AreEqual(("Не проверен", "primer_kanal_1 · Лепим чашки, 20\u00a0декабря,\u00a017:40".Replace('\u00a0', ' ')), (now.Groups[1].Rows[0].State, now.Groups[1].Rows[0].Below.Replace('\u00a0', ' ')));
        Assert.AreEqual("Ждёт проверки", now.Groups[2].Rows[0].State);
        Assert.AreEqual("Программа доделает, когда вы снимете паузу", page.Look(state with { Paused = true }).Groups[^1].Heading);

        // The video is gone: nothing to retry with. An edit: only here, whatever the state is. Cancelled and deleted: nowhere.
        var noVideo = state with { Recordings = state.Recordings with { Items = [.. state.Recordings.Items.Select(i => i with { VideoBytes = null })] } };
        Assert.IsFalse(page.Look(noVideo).Groups[0].Rows[0].CanRetry);
        var edit = page.Look(Change(state, 15, c => c with { HasEdit = true })).Groups[^1].Rows.Single(r => r.Id == Id(15));
        Assert.AreEqual(("Пересобирается", false, false), (edit.State, edit.CanReturn, edit.CanDecline));
        Assert.AreEqual(5, page.Look(Change(state, 11, c => c, StepState.Cancelled)).NotReady);
        Assert.AreEqual(5, page.Look(Change(state, 10, c => c with { FileDeleted = true })).NotReady);
        Assert.AreEqual(ClipList.NotReady, Page().Look(State(Recording(1, "Вечер", "a", On(1), Clip(1, ClipState.Checking)))).List); // nobody waits

        // What waits for the user is above, with a way to the recording.
        var space = Page(ClipList.NotReady).Look(Change(state, 11, c => c with { HasFailed = false }, StepState.WaitsForSwearWords)).Groups[0].Rows[0];
        Assert.AreEqual(("Ждёт словаря брани", true), (space.State, space.CanOpenRecording));

        var accepted = Page(ClipList.Accepted).Look(state);
        Assert.AreEqual(("Принят", true, true, false), accepted.Groups[0].Rows[0] is var a ? (a.State, a.CanReturn, a.CanShowInFolder, a.CanDecline) : default);
        var declined = Page(ClipList.Declined).Look(Change(state, 16, c => c with { Verdict = new(ClipState.Refused, [Missing], [], Swearing.Allowed) })).Groups[0].Rows[0];
        Assert.AreEqual(("Отклонён вами", "Файла нет", false, true), (declined.State, declined.Note, declined.CanWatch, declined.CanReturn));
    }

    [TestMethod]
    public void Inb3_TheOrder_AndANewRecordingWhileLooking()
    {
        var state = Full();
        var page = Page();
        List<string> titles = [];
        for (var i = 0; i < 9; i++)
        {
            titles.Add(page.Look(state).Clip!.Title);
            page.Step(1);
        }

        CollectionAssert.AreEqual(new[] { "Чай остыл", "Без подписи", "Спор о занавесках", "Совет напоследок", "Вид из окна", "Приёмник заговорил", "Ищем отвёртку", "Ответ зрителю", "Тишина в мастерской" }, titles);
        Assert.AreEqual("Чай остыл", page.Look(state).Clip!.Title); // in a circle
        page.Step(-1);
        Assert.AreEqual("Клип 9 из 9", page.Look(state).Clip!.Count);
        page.Step(-1);
        page.Look(state);
        After(1);
        state = To(state, 10, ClipState.Waiting);
        var now = page.Look(state).Clip!;
        Assert.AreEqual(("Ответ зрителю", "Клип 9 из 10", true), (now.Title, now.Count, page.CanDecide)); // the new one does not take its place, nor the 0.9 s
        Decide(page, page.Decline());
        Assert.AreEqual("Тишина в мастерской", page.Look(state = To(state, 3, ClipState.Declined)).Clip!.Title);
        After(1);
        Decide(page, page.Decline());
        Assert.AreEqual("Река не на месте", page.Look(To(state, 4, ClipState.Declined)).Clip!.Title); // after the last one: the first
    }

    private static void Decide(ClipsPage page, ClipOrder? order)
    {
        Assert.IsNotNull(order);
        Assert.IsFalse(page.CanDecide, "one at a time");
        page.Finish(order, ClipOutcome.Done);
    }

    [TestMethod]
    public void Inb4_NineTenthsOfASecond()
    {
        var state = Full();
        var page = Page();
        page.Look(state);
        page.Film = Film.Seen;
        After(0.89);
        Assert.IsTrue(page.Right() is null && page.Decline() is null && !page.CanDecide);
        page.Look(state); // a refresh does not begin it anew
        After(0.01);
        Assert.IsTrue(page.CanAccept);
        var order = page.Right();
        Assert.AreEqual((ClipDeed.Accept, Id(5)), (order!.Deed, order.Shown.Id));
        Assert.IsTrue(page.Right() is null && page.Decline() is null); // a double press
        page.Finish(order, ClipOutcome.Done);
        var next = page.Look(state = To(state, 5, ClipState.Accepted));
        Assert.AreEqual(("Без подписи", "Принят: Чай остыл"), (next.Clip!.Title, next.Foot.Text));
        page.Film = Film.Seen;
        Assert.IsTrue(page.Right() is null && page.Decline() is null && page.Undo(isKey: false) is null);
        Decide(page, page.Undo(isKey: true)); // does not wait
        var back = page.Look(To(state, 5, ClipState.Waiting));
        Assert.AreEqual(("Чай остыл", ""), (back.Clip!.Title, back.Foot.Text));
        Assert.IsTrue(!page.CanDecide && page.Undo(isKey: true) is null);

        // A clip from «Не готовы» whose check has ended stays; the press that was meant for something else is not taken.
        page = Ready(state, 0, ClipList.NotReady, opened: 10);
        Assert.IsTrue(page is { CanDecide: true, CanAccept: false });
        var ended = page.Look(To(state, 10, ClipState.Waiting));
        Assert.AreEqual(("Река не на месте", "", "Проверка закончилась.", ClipList.NotReady), (ended.Clip!.Title, ended.Clip.Count, ended.Foot.Said, ended.List));
        Assert.IsTrue(page.Right() is null && page.Decline() is null);
        After(0.9);
        Assert.IsTrue(page.CanAccept);

        // The rows have moved.
        page = Page(ClipList.NotReady);
        page.Look(state);
        After(1);
        Assert.IsTrue(page.CanDecide);
        page.Look(To(state, 12, ClipState.Checking));
        Assert.IsTrue(page.Decline(Id(13)) is null && page.Check(Id(13)) is null);
        After(0.9);
        Assert.AreEqual((ClipDeed.Check, Id(13)), page.Check(Id(13)) is { } check ? (check.Deed, check.Shown.Id) : default);
        Assert.IsTrue(page.Check(Id(13)) is null); // a double press

        // «Проверить клипы» is not a decision: the last one may still be undone.
        page = Ready(state, 1);
        Decide(page, page.Decline());
        page.Look(state = To(state, 1, ClipState.Declined));
        After(1);
        Decide(page, page.Check(Id(13)));
        Assert.AreEqual("Отклонён: Приёмник заговорил", page.Look(To(state, 13, ClipState.Checking)).Foot.Text);
        Assert.AreEqual(Id(1), page.Undo(isKey: true)?.Shown.Id);
    }

    [TestMethod]
    public void Inb4_TheSeparateButton()
    {
        var state = Full();
        foreach (var (n, words) in new[] { (7, "Принять, несмотря на сомнение"), (3, "Принять, несмотря на сомнение"), (8, "Принять, хотя клип не прошёл проверку"), (4, "Принять, хотя клип не прошёл проверку"), (9, "") })
        {
            var other = Ready(state, n);
            var big = other.Look(state).Clip!;
            Assert.AreEqual((words, false, ""), (big.Accept, big.HasArrow, other.Hint));
            Assert.IsNull(other.Right());
            Assert.AreEqual(n == 9 ? "Принять нечего: файла нет." : "Стрелка вправо этот клип не принимает. Принять можно кнопкой ниже.", other.Hint);
        }

        var page = Ready(state, 8);
        Watch(10, 200, 1.9);
        Assert.IsNull(page.AcceptAnyway());
        Watch(10, 200, 0.1);
        Assert.IsTrue(page.CanAcceptAnyway);
        Watch(-900, -700, 1);
        Assert.IsTrue(page.CanAcceptAnyway); // it stays on
        page.Look(Change(state, 8, c => c with { Verdict = c.Verdict! with { Reasons = [Betting] } }));
        After(1);
        Watch(10, 200, 1);
        Assert.IsFalse(page.CanAcceptAnyway); // another reason

        page = Ready(state, 8);
        Watch(10, 200, 1);
        Watch(0, 0, 1, height: 0); // the window was hidden
        Watch(10, 200, 1.9);
        Assert.IsFalse(page.CanAcceptAnyway);
        Watch(10, 200, 0.1);
        Assert.IsTrue(page.CanAcceptAnyway);

        page = Ready(state, 8);
        Watch(450, 700, 5); // not whole
        Watch(-10, 200, 5); // its beginning is above
        Assert.IsFalse(page.CanAcceptAnyway);
        Watch(10, 900, 5); // longer than the window: the beginning, then the end
        Assert.IsFalse(page.CanAcceptAnyway);
        Watch(-500, 400, 2);
        Assert.IsTrue(page.CanAcceptAnyway);

        // Two refused clips in a row: the second press in 1.5 s is not about the second one.
        Decide(page, page.AcceptAnyway());
        page.Look(state = Change(To(state, 8, ClipState.Accepted), 9, c => c with { Verdict = new(ClipState.Refused, [Cut], [], Swearing.Allowed) }));
        page.Film = Film.Seen;
        Watch(10, 200, 1.5);
        Assert.IsNull(page.AcceptAnyway());
        Assert.IsFalse(Ready(state, 4).CanAcceptAnyway); // after another screen: anew

        void Watch(double top, double bottom, double seconds, double height = 500)
        {
            page.Watch(top, bottom, height);
            After(seconds);
            page.Watch(top, bottom, height);
        }
    }

    [TestMethod]
    public void Inb2_WhatIsNotSeenIsNotAccepted()
    {
        var state = Full();
        var page = Ready(state, 5);
        foreach (var film in new[] { Film.Opening, Film.Failed })
        {
            page.Film = film;
            Assert.IsNull(page.Right());
        }

        page.Film = Film.Seen;
        Assert.IsTrue(page.CanAccept);
        page.Film = Film.Failed;
        Assert.IsNotNull(page.Decline());
        foreach (var (finding, words, hint) in new[] { (Missing, "Файла клипа нет, показать нечего.", "Принять нечего: файла нет."), (Broken, "Файл клипа повреждён, показать нечего.", "Принять нечего: файл повреждён.") })
        {
            var gone = Change(state, 4, c => c with { Verdict = new(ClipState.Refused, [finding], [], Swearing.Allowed) });
            page = Ready(gone, 4);
            page.Right();
            Assert.AreEqual((words, null, "", hint, true), page.Look(gone).Clip is { } big ? (big.Nothing, big.ClipFile, big.Accept, page.Hint, page.CanDecide) : default);
        }
    }

    [TestMethod]
    public void Clip3_AnotherFileUnderTheSameClipIsSeenAnew()
    {
        var state = Full();
        var page = Ready(state, 0, ClipList.NotReady, opened: 12);
        page.Look(state = Change(state, 12, c => c with { Sha256 = null }));
        page.Film = Film.Seen;
        page.Look(state = Change(state, 12, c => c with { Sha256 = "AA" }));
        Assert.AreEqual(Film.Seen, page.Film); // the first hash of an old clip

        page = Ready(state, 5);
        page.Look(Change(state, 5, c => c with { Sha256 = "BB" }));
        Assert.AreEqual((Film.Opening, false), (page.Film, page.CanDecide));
    }

    [TestMethod]
    public void Clip3_AnotherFile_AndAnOldScreen()
    {
        var state = Full();
        var page = Ready(state, 5);
        Decide(page, page.Decline());
        page.Look(state = To(state, 5, ClipState.Declined));
        page.Film = Film.Seen;
        After(1);
        page.Finish(page.Right()!, ClipOutcome.FileChanged);
        var now = page.Look(state = To(state, 6, ClipState.Checking));
        Assert.AreEqual(("Спор о занавесках", "Файл клипа изменился. Программа проверит его заново, он в списке «Не готовы».", "Отклонён: Чай остыл", false),
            (now.Clip!.Title, now.Foot.Said, now.Foot.Text, page.CanDecide));
        After(1);
        page.Finish(page.Decline()!, ClipOutcome.Changed);
        Assert.AreEqual(("Спор о занавесках", "Клип уже в другом состоянии. Посмотрите на него ещё раз."), (page.Look(state).Clip!.Title, page.Look(state).Foot.Said));
        Assert.IsFalse(page.CanDecide);
        After(1);
        page.Finish(page.Decline()!, ClipOutcome.NotSaved);
        Assert.AreEqual("Не сохранено: ошибка программы.", page.Look(state).Foot.Said);

        page = Ready(state, 0, ClipList.Accepted, opened: 15);
        page.Finish(page.Compare(Id(15))!, ClipOutcome.FileChanged);
        Assert.IsNull(page.Look(To(state, 15, ClipState.Checking)).Clip);
    }

    [TestMethod]
    public void Inb6_Inb7_TheMarks_AndTheCamera()
    {
        var state = Full();
        var page = Ready(state, 1);
        page.Toggle(ClipMark.Framing);
        page.Toggle(ClipMark.Boring);
        page.Toggle(ClipMark.Music);
        page.Toggle(ClipMark.Music);
        page.Step(1);
        page.Look(state);
        Assert.IsEmpty(page.Marks);
        page.Step(-1);
        page.Look(state);
        CollectionAssert.AreEqual(new[] { ClipMark.Boring, ClipMark.Framing }, page.Marks.ToList());
        After(1);
        var order = page.Decline();
        CollectionAssert.AreEqual(new[] { ClipMark.Boring, ClipMark.Framing }, order!.Marks.ToList());
        page.Finish(order, ClipOutcome.Done);
        state = Change(state, 1, c => c with { State = ClipState.Declined, Marks = order.Marks });
        Assert.AreEqual(("Отклонён: Приёмник заговорил", "Отметить камеру: primer_kanal_2", ""), page.Look(state).Foot is var foot ? (foot.Text, foot.Camera, foot.NoCamera) : default);
        Assert.AreEqual("primer_kanal_2", page.Channel);
        var noVideo = state with { Recordings = state.Recordings with { Items = [.. state.Recordings.Items.Select(i => i with { VideoBytes = null })] } };
        Assert.AreEqual(("", "Отметить камеру можно будет на следующей записи."), page.Look(noVideo).Foot is var none ? (none.Camera, none.NoCamera) : default);
        Decide(page, page.Undo(isKey: true));
        page.Look(Change(state, 1, c => c with { State = ClipState.Waiting }));
        Assert.HasCount(2, page.Marks); // seen again
    }

    [TestMethod]
    public void Inb1_AClipOpenedFromAList()
    {
        var state = Full();
        var page = Ready(state, 0, ClipList.Accepted, opened: 15);
        var now = page.Look(state).Clip!;
        Assert.AreEqual(("", false, false, false, true, true), (now.Count, now.HasOthers, now.CanMark, now.CanDecline, now.CanReturn, now.CanShowInFolder));
        Assert.IsTrue(page.Right() is null && page.Decline() is null && page.Hint == "" && page.Next is null);
        Decide(page, page.Return());
        var list = page.Look(To(state, 15, ClipState.Checking));
        Assert.AreEqual((null, "Здесь пусто", "", "Клип вернулся. Программа проверит его заново, он в списке «Не готовы»."), (list.Clip, list.Empty!.Heading, list.Foot.Text, list.Foot.Said));
    }

    [TestMethod]
    public void Inb8_Empty()
    {
        ScreenState One(ClipState state) => State(Recording(1, "Вечер", "primer_kanal_1", On(1), Clip(1, state)));
        var none = State(RecordingPageTests.Item(StepName.Speech, StepState.Running));
        EmptyClips Say(ScreenState state, ClipList list = ClipList.Waiting) => Page(list).Look(state).Empty!;
        Assert.AreEqual(new("Клипов пока нет", "Они появятся, когда программа обработает первый стрим."), Say(none));
        Assert.AreEqual(new("Клипов пока нет", "Они появятся, когда программа будет следить хотя бы за одним каналом."), Say(none with { Profiles = [] }));
        Assert.AreEqual(new("Все клипы разобраны", "Новые появятся после следующего стрима."), Say(One(ClipState.Accepted)));
        Assert.AreEqual(new("Все клипы разобраны", "Новые появятся, когда программа будет следить хотя бы за одним каналом."), Say(One(ClipState.Accepted) with { Profiles = [] }));
        Assert.AreEqual("Все клипы разобраны", Say(Change(One(ClipState.Waiting), 1, c => c with { FileDeleted = true })).Heading);
        Assert.AreEqual(new("Сейчас решать нечего", "Не готовы: 1.", "Открыть «Не готовы»"), Say(One(ClipState.Checking)));
        Assert.AreEqual(new("Здесь пусто", "Все клипы проверены."), Say(none, ClipList.NotReady));
        Assert.AreEqual(new("Здесь пусто", "Вы ещё не приняли ни одного клипа."), Say(none, ClipList.Accepted));
        Assert.AreEqual(new("Здесь пусто", "Вы ещё не отклонили ни одного клипа."), Say(none, ClipList.Declined));
    }

    [TestMethod]
    public void TheWordsOfAClip()
    {
        var state = Full();
        ClipsView Of(int n) => Ready(state, n).Look(state);
        var refused = Of(8).Clip!;
        Assert.AreEqual(("Не прошёл проверку", false, "Показать с 0:10", "Балл 86."), (refused.Heading, refused.IsDoubt, refused.Reasons[0].Show, refused.Score));
        Assert.AreEqual("Опасная фраза в речи, 0:12: «ставьте всё на красное, ссылка в описании». Похоже на рекламу ставок", refused.Reasons[0].Text);
        var doubt = Of(3).Clip!;
        Assert.AreEqual(("Сомнение", "Донат на экране не прочитан, 0:20", "Сомнение. Донат на экране не прочитан, 0:20"), (doubt.Heading, doubt.Reasons[0].Text, doubt.State));
        Assert.AreEqual("Проверки пройдены", Of(1).Clip!.Notes.Single().Text);
        CollectionAssert.AreEqual(new[] { "В клипе есть музыка, с 0:05. Есть ли на неё права, программа не знает.", "Донаты на экране не проверялись: не отмечено их место. Отметить место. Подействует со следующей записи.", "Остальные проверки пройдены" },
            Of(5).Clip!.Notes.Select(n => n.Text + n.Link + n.After).ToArray());
        var more = Change(state, 1, c => c with { Verdict = c.Verdict! with { Notes = [NoMusic, Frozen] } });
        CollectionAssert.AreEqual(new[] { "Музыка не проверялась.", "Картинка долго не меняется, 0:06–0:34.", "Остальные проверки пройдены" }, Ready(more, 1).Look(more).Clip!.Notes.Select(n => n.Text).ToArray());

        // INB-2: a hint in the speech is not "passed", whatever it is; every note with a time leads two seconds before it.
        foreach (var hint in new Finding[] { new(CheckPart.Speech, FindingCategory.Threat, FindingKind.Note, 12, Phrase: "ну ты дождёшься"), new(CheckPart.Speech, FindingCategory.Threat, FindingKind.Note, 1), new(CheckPart.Speech, FindingCategory.Unreadable, FindingKind.Note) })
        {
            var hinted = Change(state, 1, c => c with { Verdict = c.Verdict! with { Notes = [hint] } });
            var clip = Ready(hinted, 1).Look(hinted).Clip!;
            Assert.AreEqual((2, "Остальные проверки пройдены", hint.From switch { null => "", 12 => "Показать с 0:10", _ => "Показать с 0:00" }, true), (clip.Notes.Count, clip.Notes[1].Text, clip.Notes[0].Show, clip.HasArrow));
        }

        CollectionAssert.AreEqual(new[] { "Показать с 0:03", "", "" }, Of(5).Clip!.Notes.Select(n => n.Show).ToArray());
        Assert.AreEqual("×1 ×1,25 ×1,5 ×1,75 ×2 ×2,5 ×3", string.Join(' ', ClipsPage.Speeds.Select(ClipsPage.OfSpeed)));
        Assert.AreEqual((1.25, 1.0, 3.0, 2.5), (ClipsPage.Faster(1, 1), ClipsPage.Faster(1, -1), ClipsPage.Faster(3, 1), ClipsPage.Faster(3, -1)));
    }

    /// <summary>The same with a real base and file: what a press writes, and that the screens read it.</summary>
    [TestMethod]
    public void Inb4_Clip3_WithTheBase()
    {
        using var folder = new TestFolder();
        using var database = folder.OpenFilled();
        foreach (var step in Enum.GetValues<StepName>().Where(s => s <= StepName.AlertTexts))
            TestFolder.Complete(database, step);
        SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection), [TestFolder.Clip(1)], TestFolder.Settings);
        var clip = database.Connection.Query("SELECT id FROM clips", r => r.GetGuid(0)).Single();
        Directory.CreateDirectory(folder.Data.Clips);
        File.WriteAllText(folder.Data.Clip(clip), "клип");
        database.Write(t =>
        {
            ClipStates.Rendered(t, folder.Clock, clip, ClipStates.Sha256(folder.Data.Clip(clip))!);
            Steps.Complete(t, folder.Clock, TestFolder.Step(database, StepName.Render));
            foreach (var answer in VerdictTests.Answers(ClipStates.Sha256(folder.Data.Clip(clip))))
                ClipChecks.Save(t, clip, answer);
            ClipStates.Conclude(t, folder.Clock, clip, VerdictTests.Versions);
            CommonSettings.Change(t, folder.Clock, s => s with { ClipSpeed = 1.5 });
        });
        Assert.AreEqual(1.5, CommonSettings.Read(database.Connection).ClipSpeed);
        ClipItem Now() => RecordingsState.Read(database).Items.Single().Clips.Single();
        ClipOutcome Do(ClipDeed deed, params ClipMark[] marks) => ClipsPage.Do(database, new(deed, Now().Stored!, marks));
        var old = Now().Stored!;
        Assert.AreEqual(ClipState.Waiting, old.State);
        Assert.AreEqual(ClipOutcome.Done, Do(ClipDeed.Compare));
        Assert.AreEqual(ClipOutcome.Done, Do(ClipDeed.Accept, ClipMark.Start));
        Assert.AreEqual((ClipState.Accepted, 1), (Now().Stored!.State, Now().Stored!.Marks.Count));
        Assert.AreEqual(ClipOutcome.Changed, ClipsPage.Do(database, new(ClipDeed.Decline, old, []))); // by an old screen
        Assert.AreEqual((ClipOutcome.Changed, ClipOutcome.Changed), (ClipsPage.Do(database, new(ClipDeed.Undo, old, [])), ClipsPage.Do(database, new(ClipDeed.Return, old, []))));
        Assert.AreEqual(ClipOutcome.Done, Do(ClipDeed.Undo));
        Assert.AreEqual(ClipOutcome.Done, Do(ClipDeed.Decline));
        Assert.AreEqual(ClipOutcome.Done, Do(ClipDeed.Undo));
        using (File.Open(folder.Data.Clip(clip), FileMode.Open, FileAccess.Write, FileShare.None))
            Assert.AreEqual(ClipOutcome.FileBusy, Do(ClipDeed.Accept));
        File.WriteAllText(folder.Data.Clip(clip), "другой");
        Assert.AreEqual(ClipOutcome.FileChanged, Do(ClipDeed.Accept));
        Assert.AreEqual(ClipState.Checking, Now().Stored!.State);
        database.Connection.Execute("UPDATE clips SET sha256 = NULL"); // made before the update: the first count is not a change
        Assert.AreEqual(ClipOutcome.Done, Do(ClipDeed.Compare));
        database.Connection.Execute("INSERT INTO checks (clip_id, part, version, findings, error) VALUES ($id, 'Speech', '1', '[]', 'сбой')", ("$id", clip.ToString()));
        Assert.AreEqual("сбой", Now().CheckError);

        // UPD-1: a second press, from an old screen, changes nothing.
        database.Connection.Execute("UPDATE clips SET state = 'Unchecked'");
        var before = Now().Stored!;
        Assert.AreEqual(ClipOutcome.Done, Do(ClipDeed.Check));
        Assert.AreEqual(ClipState.Checking, Now().Stored!.State);
        Assert.AreEqual((ClipOutcome.Done, ClipState.Checking), (ClipsPage.Do(database, new(ClipDeed.Check, before, [])), Now().Stored!.State));
    }
}
