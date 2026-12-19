using System.Net;
using System.Net.Http.Json;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public class CallReviewTests
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private readonly DateTimeOffset start = new(2026, 12, 31, 23, 59, 30, TimeSpan.Zero);
    [TestCleanup] public void Cleanup() => folder.Delete(true);
    private ReviewCall Sample(string text, int minutes = 0)
    {
        string path = Path.Combine(folder.FullName, $"{minutes}.wav");
        using (var wav = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(8000, 16, 1)))
            wav.Write(new byte[90 * 16000]);
        var file = RecordingStore.Read(new FileInfo(path)) with { Created = start.AddMinutes(minutes), Source = "微信" };
        var draft = new TranscriptVersion(Guid.NewGuid(), file.RecordingId, file.MediaId, start, "Base", text,
            [new(0, 600, text, SpeechChannel.Remote, TimingPrecision.Segment), new(25000, 26000, "确认交付时间", SpeechChannel.Microphone, TimingPrecision.Segment)]);
        return new(file, draft, [], null, false);
    }
    private static ReviewScope Scope(params ReviewCall[] calls) => new(calls.Select(c => c.File.RecordingId).ToHashSet(), new(2026,12,31), new(2027,1,2), TimeZoneInfo.Utc);

    [TestMethod]
    public void EditableTreesAndCopyOnlyDraftsUseTheSelectedEvidence()
    {
        var db = new LibraryDatabase(folder.FullName);
        var call = Sample("本周五报价2.5万元。暂不签约。");
        db.Import(call.File);
        var draft = call.Draft!;
        db.SaveVersion(draft);
        var nodes = db.Outline(draft);
        Assert.AreEqual(draft.Lines.Length, nodes.Sum(n => n.Children.Length));
        nodes[0] = nodes[0] with { Text = "修改标题" };
        db.SaveOutline(draft, nodes);
        Assert.AreEqual("修改标题", db.Outline(draft)[0].Text);
        Assert.AreEqual(draft.Lines[0].Id, db.Outline(draft)[0].Children[0].Line);
        var markdown = CallDrafts.Markdown(draft, db.Outline(draft));
        Assert.Contains("修改标题", markdown);
        Assert.Contains("00:00:25", markdown);
        nodes[0] = nodes[0] with { Line = Guid.NewGuid() };
        Assert.ThrowsExactly<InvalidDataException>(() => db.SaveOutline(draft, nodes));
        string reply = CallDrafts.Reply("小林", "正式", draft.Lines[..1]);
        Assert.Contains("小林，您好", reply);
        Assert.Contains("本周五报价2.5万元。暂不签约。", reply);
        Assert.DoesNotContain("确认交付时间", reply);
        Assert.ThrowsExactly<InvalidOperationException>(() => CallDrafts.Reply("", "简短", Array.Empty<TranscriptLine>()));
    }

    [TestMethod]
    public void RepeatedRestoreKeepsMapChaptersTasksAndProjectOwnershipPerCopy()
    {
        var db = new LibraryDatabase(folder.FullName);
        var original = Sample("周五交付");
        db.Import(original.File);
        var draft = original.Draft!;
        db.SaveVersion(draft);
        db.SaveChapters(draft, db.Chapters(draft), false);
        var nodes = db.Outline(draft);
        nodes[0] = nodes[0] with { Text = "复盘" };
        db.SaveOutline(draft, nodes);
        var task = Commitment.From(draft, draft.Lines[0], original.File.Created) with { ReviewedNumbers = "合同号 C-0007" };
        db.ConfirmTask(task);
        db.TrackPromise(task, "交付目标");
        db.SaveCard(original, "进展", false);
        db.SetLabels(original.File, new("资料", "备份", false, false, 6));
        db.SetProject("首期", new HashSet<Guid> { original.File.RecordingId });
        var archive = Path.Combine(folder.FullName, "portable.zip");
        db.Backup(archive, new());
        db.Restore(archive, folder.FullName);
        var copies = db.Review(ProjectReview.AllDates(db.ProjectMembers("首期")));
        Assert.HasCount(2, copies);
        foreach (var copy in copies)
        {
            Assert.AreEqual("进展", copy.Card);
            Assert.AreEqual(6, copy.File.LabelColor);
            var v = copy.Draft!;
            Assert.AreEqual("复盘", db.Outline(v)[0].Text);
            Assert.AreEqual(v.Lines[0].Id, db.Outline(v)[0].Line);
            Assert.AreEqual(v.Lines[0].Id, copy.Tasks.Single().LineId);
            Assert.AreEqual("合同号 C-0007", copy.Tasks.Single().Numbers);
            Assert.AreEqual("交付目标", db.PromiseTopic(copy.Tasks.Single()));
        }
    }

    [TestMethod]
    public void AutomaticCandidatesNeverApplyBeforeReviewOrOverwriteConfirmedStatus()
    {
        var db = new LibraryDatabase(folder.FullName);
        var sample = Sample("请周五提交报价");
        var version = sample.Draft!;
        db.Import(sample.File);
        db.SaveVersion(version);
        db.ProposeReview(sample.File, version.Id);
        var proposed = db.Candidates(version.Id)!;
        Assert.IsNull(db.Query().Single().Title);
        Assert.IsEmpty(db.Tasks());
        Assert.IsNull(db.Versions(sample.File.MediaId).First().Summary);
        var task = Commitment.From(version, version.Lines[0], sample.File.Created) with { Done = true };
        db.ConfirmTask(task);
        db.SetProtection(sample.File, true);
        Assert.IsNull(db.Candidates(version.Id));
        Assert.ThrowsExactly<InvalidDataException>(() => db.ApplyCandidates(sample.File, version.Id, proposed.Title, proposed.Summary, proposed.Tasks));
        db.SetProtection(sample.File, false);
        Assert.ThrowsExactly<InvalidDataException>(() => db.ApplyCandidates(sample.File, version.Id, proposed.Title, proposed.Summary, [version.Lines[1].Id]));
        Assert.IsEmpty(db.Summaries(version.Id));
        db.ApplyCandidates(sample.File, version.Id, proposed.Title, proposed.Summary, proposed.Tasks);
        Assert.ThrowsExactly<InvalidDataException>(() => db.ApplyCandidates(sample.File, version.Id, "重复", proposed.Summary, proposed.Tasks));
        Assert.AreEqual(proposed.Title, db.Query().Single().Title);
        Assert.IsTrue(db.Tasks().Single().Done);
        Assert.AreEqual(proposed.Summary, db.Summaries(version.Id).Single().Text);
        Assert.IsNull(db.Candidates(version.Id));
        db.SetProtection(sample.File, true);
        db.ProposeReview(sample.File, version.Id);
        Assert.IsNull(db.Candidates(version.Id));
    }

    [TestMethod]
    public void MidnightAndTwoFilesDoNotDoubleCountDurationOrCallStarts()
    {
        var call = Sample("测试");
        var info = CallReview.Daily(new[] { call, call with { File = call.File with { MediaId = Guid.NewGuid() } } }, Scope(call)).ToArray();
        Assert.HasCount(2, info);
        Assert.AreEqual(1, info.Sum(d => d.Calls));
        Assert.AreEqual(TimeSpan.FromSeconds(30), info[0].Duration);
        Assert.AreEqual(TimeSpan.FromSeconds(60), info[1].Duration);
        Assert.IsEmpty(CallReview.Daily(new[] { call }, Scope()));
    }

    [TestMethod]
    [DataRow("protect")]
    [DataRow("hide")]
    [DataRow("recycle")]
    [DataRow("unlink")]
    public void VersionsAreScopedAndWithdrawnWhenOneSourceIsRevoked(string operation)
    {
        var db = new LibraryDatabase(folder.FullName);
        var a = Sample("项目资料");
        var b = Sample("交付确认", 3);
        db.Import(a.File);
        db.Import(b.File);
        db.SaveVersion(a.Draft!);
        db.LinkContact(a.File, new() { Name = "本人" });
        var scope = Scope(a, b);
        var first = ReviewReport.Generate(db.Review(scope), scope, true, start);
        db.SaveReport(scope, true, first);
        db.SaveCard(a, "更改内容", false);
        Assert.ThrowsExactly<InvalidDataException>(() => db.SaveReport(scope, true, first));
        var second = ReviewReport.Generate(db.Review(scope), scope, true, start);
        db.SaveReport(scope, true, second);
        Assert.IsEmpty(db.Reports(scope, false));
        Assert.IsEmpty(db.Reports(Scope(a), true));
        Assert.IsEmpty(db.Reports(scope with { From = scope.From.AddDays(1) }, true));
        var reopened = new LibraryDatabase(folder.FullName);
        var history = reopened.Reports(scope, true);
        Assert.Contains("更改内容", history[0].Text);
        Assert.DoesNotContain("更改内容", history[1].Text);
        Assert.AreNotEqual(history[0].Id, history[1].Id);
        reopened.DeleteReport(history[0].Id);
        Assert.AreEqual(history[1], reopened.Reports(scope, true).Single());
        switch (operation)
        {
            case "protect": reopened.SetProtection(a.File, true); reopened.SetProtection(a.File, false); break;
            case "hide": reopened.SaveCard(a, null, true); reopened.SaveCard(a, null, false); break;
            case "recycle": reopened.Recycle(a.File); break;
            case "unlink": reopened.LinkContact(a.File, null); break;
        }
        Assert.IsEmpty(reopened.Reports(scope, true));
    }

    [TestMethod]
    public void MidnightBoundaryAndHiddenCallsCannotLeakIntoAdjacentDailyReport()
    {
        var a = Sample("预算");
        a = a with { File = a.File with { Length = TimeSpan.FromSeconds(30) }, Card = "前日资料" };
        var b = Sample("交付", 1) with { Card = "当日资料" };
        var hidden = Sample("隐藏", 2) with { Card = "不应出现", Hidden = true };
        var scope = Scope(a, b, hidden) with { From = new(2027, 1, 1) };
        var report = ReviewReport.Generate([a, b, hidden], scope, false, start);
        Assert.DoesNotContain("前日资料", report.Text);
        Assert.DoesNotContain("不应出现", report.Text);
        Assert.Contains("当日资料", report.Text);
        Assert.Contains("1 次开始", report.Text);
    }

    [TestMethod]
    public void RemovingAConfirmedPairWithdrawsJointHistoryAndRejectsStaleSelectionsOnly()
    {
        var db = new LibraryDatabase(folder.FullName);
        var wx = new ContactProfile { Name = "小林" };
        var qq = new ContactProfile { Name = "小林", Source = "QQ" };
        var a = Sample("微信资料");
        var b = Sample("QQ 资料", 1);
        b = b with { File = b.File with { Source = "QQ" } };
        var extra = Sample("未关联的同名录制", 2);
        db.ImportMany([a.File, b.File, extra.File]);
        db.LinkContact(a.File, wx);
        db.LinkContact(b.File, qq);
        db.Pair(wx, qq);
        var scope = Scope(a, b) with { Profile = wx.Id, Partner = qq.Id };
        var single = Scope(a) with { Profile = wx.Id };
        Assert.HasCount(2, db.Review(Scope(a, b, extra) with { Profile = wx.Id, Partner = qq.Id }));
        var joint = ReviewReport.Generate(db.Review(scope), scope, false, start);
        db.SaveReport(scope, false, joint);
        db.SaveReport(single, false, ReviewReport.Generate(db.Review(single), single, false, start));
        db.Pair(qq, wx);
        db.LinkContact(a.File, wx);
        Assert.AreEqual(joint.Text, db.Reports(scope, false).Single().Text);
        Assert.IsEmpty(db.Reports(scope with { Partner = null }, false));
        Assert.IsEmpty(db.Reports(single with { Profile = qq.Id }, false));
        db.Pair(qq, null);
        Assert.IsEmpty(db.Review(scope));
        Assert.IsEmpty(db.Reports(Scope(a, b), false));
        Assert.ThrowsExactly<InvalidDataException>(() => db.SaveReport(scope, false, joint));
        db.Pair(wx, qq);
        Assert.IsEmpty(db.Reports(scope, false));
        Assert.AreEqual(a.File.RecordingId, db.Review(single).Single().File.RecordingId);
        Assert.HasCount(1, db.Reports(single, false));
    }

    [TestMethod]
    public void OriginalSourcesRemainSeparateAndWithdrawalExcludesEvidenceAndCards()
    {
        var db = new LibraryDatabase(folder.FullName);
        var wx = new ContactProfile { Name = "同名" };
        var qq = new ContactProfile { Name = "同名", Source = "QQ" };
        Assert.IsNull(db.Partner(wx.Id));
        db.Pair(wx, qq);
        Assert.AreEqual(wx.Id, db.Partner(qq.Id));
        db.Pair(qq, null);
        Assert.IsNull(db.Partner(wx.Id));
        var call = Sample("报价为2万元");
        db.Import(call.File);
        db.LinkContact(call.File, wx);
        db.SaveVersion(call.Draft!);
        db.SaveCard(call, "报价记录", false);
        var results = db.Review(Scope(call));
        Assert.AreEqual(wx.Id, results.Single().File.ContactProfileId);
        Assert.AreEqual(call.Draft!.Id, CallReview.Ask(results, "报价多少").Single().Call.Draft!.Id);
        Assert.Contains("报价记录", CallReview.Report(results, Scope(call), start));
        Assert.IsEmpty(db.Review(Scope()));
        db.SaveCard(call, "报价记录", true);
        Assert.IsEmpty(db.Review(Scope(call)));
        Assert.IsTrue(db.Review(Scope(call), true).Single().Hidden);
        db.SaveCard(call, null, false);
        db.SetProtection(call.File, true);
        Assert.IsEmpty(db.Review(Scope(call)));
        db.SetProtection(call.File, false);
        db.Recycle(db.Query().Single());
        Assert.IsEmpty(db.Review(Scope(call)));
        db.Purge(db.Query(true).Single());
        Assert.IsEmpty(db.Review(Scope(call)));
    }

    [TestMethod]
    public void ReTranscriptionKeepsEditedCardLinkedToTheOriginalButQuestionsUseTheLatestVersion()
    {
        var db = new LibraryDatabase(folder.FullName);
        var call = Sample("原始报价");
        db.Import(call.File);
        var first = call.Draft!;
        db.SaveVersion(first);
        db.SaveCard(call, "人工核对的结论", false);
        var newLine = first.Lines[0] with { Id = Guid.NewGuid(), Text = "最新报价" };
        var latest = first with { Id = Guid.NewGuid(), Text = newLine.Text, Lines = [newLine] };
        db.SaveVersion(latest);
        var reopened = new LibraryDatabase(folder.FullName);
        var scope = Scope(call);
        var card = reopened.Review(scope, true).Single();
        Assert.AreEqual("人工核对的结论", card.CardPreview());
        Assert.AreEqual(first.Id, card.Draft!.Id);
        var calls = reopened.Review(scope);
        Assert.AreEqual(latest.Id, CallReview.Ask(calls, "最新报价").Single().Call.Draft!.Id);
        Assert.Contains("人工核对的结论", CallReview.Report(calls, scope, start));
        reopened.SaveCard(card, null, false);
        Assert.AreEqual(latest.Id, reopened.Review(scope, true).Single().Draft!.Id);
    }

    [TestMethod]
    public void RecallRequiresConsentAndShowsOnlyLinkedVisibleOpenTasksWithVerifiedChanges()
    {
        var db = new LibraryDatabase(folder.FullName);
        var profile = new ContactProfile { Name = "小林", Account = "wxid_example", AllowRecall = true };
        var older = Sample("提交报价", 1);
        var recent = Sample("更新报价", 2);
        foreach (var call in new[] { older, recent })
        {
            db.Import(call.File);
            db.LinkContact(call.File, profile);
            db.SaveVersion(call.Draft!);
            var task = Commitment.From(call.Draft!, call.Draft!.Lines[0], call.File.Created) with { Due = call == older ? "周一" : "周三" };
            db.ConfirmTask(task);
            db.TrackPromise(task, "报价");
        }
        Assert.IsEmpty(db.Recall(profile with { AllowRecall = false }, false));
        Assert.IsEmpty(db.Recall(profile with { Account = "" }, false));
        Assert.IsEmpty(db.Recall(profile with { Enabled = false }, false));
        Assert.IsEmpty(db.Recall(profile with { Id = Guid.NewGuid() }, false));
        Assert.IsEmpty(db.Recall(profile with { Source = "QQ" }, false));
        var notes = db.Recall(profile, false);
        Assert.Contains("变更待核对 · 更新报价 · 周三", notes[0]);
        Assert.Contains("提交报价 · 周一", notes[1]);
        db.ConfirmTask(db.Tasks(older.File.MediaId).Single() with { Done = true });
        Assert.Contains("Check changes", db.Recall(profile, true).Single());
        db.SetProtection(older.File, true);
        Assert.DoesNotContain("变更", db.Recall(profile, false).Single());
        Assert.AreEqual(recent.File.MediaId, db.Tasks(contactId: profile.Id).Single().MediaId);
        db.SaveCard(recent, "不公开", true);
        Assert.IsEmpty(db.Recall(profile, false));
        Assert.IsEmpty(db.Tasks(contactId: profile.Id));
        Assert.AreEqual("更新报价", db.Tasks(recent.File.MediaId).Single().Title);
        db.SaveCard(recent, null, false);
        Assert.AreEqual(recent.File.MediaId, db.Tasks(contactId: profile.Id).Single().MediaId);
        db.Recycle(db.Query().Single(f => f.MediaId == recent.File.MediaId));
        Assert.IsEmpty(db.Recall(profile, false));
    }

    [TestMethod]
    public void ProjectChangesAreReversibleAndReportHasOnlyApprovedLinks()
    {
        var db = new LibraryDatabase(folder.FullName);
        var a = Sample("报价 10 元，联系 13812345678");
        var b = Sample("报价 20 元", 1);
        foreach (var call in new[] { a, b }) { db.Import(call.File); db.SaveVersion(call.Draft!); }
        var id = new ContactProfile { Name = "同名" };
        db.LinkContact(a.File, id);
        db.SetProject("项目", new HashSet<Guid> { a.File.RecordingId, b.File.RecordingId });
        var scope = ProjectReview.AllDates(db.ProjectMembers("项目"));
        var cases = db.Review(scope);
        Assert.HasCount(2, cases);
        var evidence = ProjectReview.Compare(cases);
        Assert.HasCount(4, evidence);
        Assert.AreEqual(2, evidence.Count(e => e.Detail.StartsWith("报价") && e.Detail.Contains("冲突", StringComparison.Ordinal)));
        Assert.AreEqual(2, evidence.Count(e => e.Detail == "交付"));
        db.SetProject("项目", new HashSet<Guid> { a.File.RecordingId });
        Assert.AreEqual(id.Id, db.Review(ProjectReview.AllDates(db.ProjectMembers("项目"))).Single().File.ContactProfileId);
        var parts = ProjectReview.Parts(db, cases).Where(p => p.Name.EndsWith(".md", StringComparison.Ordinal)).ToArray();
        string path = Path.Combine(folder.FullName, "report.zip");
        db.ExportBundle(path, parts, default);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(path))
        {
            Assert.HasCount(4, archive.Entries);
            using var index = new StreamReader(archive.GetEntry("index.md")!.Open());
            string links = index.ReadToEnd();
            foreach (var part in parts)
            {
                Assert.Contains($"({part.Name})", links);
                using var input = new StreamReader(archive.GetEntry(part.Name)!.Open());
                Assert.DoesNotContain("13812345678", input.ReadToEnd());
            }
        }
        db.SetProtection(a.File, true);
        Assert.ThrowsExactly<IOException>(() => db.ExportBundle(path + ".second", parts, default));
        Assert.IsFalse(File.Exists(path + ".second"));
        db.SetProject("项目", new HashSet<Guid>());
        Assert.IsEmpty(db.Projects());
    }

    [TestMethod]
    public void IdenticalEvidenceOnOverlappingChannelsHasDistinctOrigins()
    {
        var call = Sample("会议地点在北京");
        var line = call.Draft!.Lines[0] with { StartMs = 1000, EndMs = 1400 };
        var remote = new ReviewCitation(call, line, "报价");
        var microphone = remote with { Line = line with { Channel = SpeechChannel.Microphone } };
        Assert.Contains("00:00:01 · 对方 · 报价", remote.Origin);
        Assert.Contains("00:00:01 · 我方 · 报价", microphone.Origin);
        Assert.Contains(line.Text, microphone.ToString());
    }
    [TestMethod]
    public void MetricsNeverMixCurrenciesTopicsOrUnits()
    {
        var hits = CallReview.Metrics(new[] { Sample("预算2万元"), Sample("预算100美元", 2), Sample("报价300元", 4), Sample("预算21000元", 6) }).ToArray();
        Assert.HasCount(4, hits);
        Assert.DoesNotContain("较上次", hits[1].Detail);
        Assert.DoesNotContain("较上次", hits[2].Detail);
        Assert.Contains("+1000元", hits[^1].Detail);
        Assert.AreEqual("预算21000元", hits[^1].Line.Text);
    }

    [TestMethod]
    public void PreviewKeepsReviewedCardAndPrefersSavedSummaryToUnreviewedConclusions()
    {
        var call = Sample("决定按周交付");
        var task = Commitment.From(call.Draft!, call.Draft!.Lines[0], start) with { Title = "汇总需求", Saved = true, Done = true };
        var draft = call with { File = call.File with { Tags = "验收" }, Tasks = [task] };
        string preview = draft.CardPreview();
        Assert.Contains("主题 · 验收", preview);
        Assert.Contains("原句 · 决定按周交付", preview);
        Assert.Contains("已完成 · 待确认 · 汇总需求", preview);
        var summarized = draft with { Draft = call.Draft with { Summary = "本周验收" } };
        Assert.DoesNotContain("原句 · 决定", summarized.CardPreview());
        Assert.Contains("本周验收", summarized.CardPreview());
        Assert.AreEqual("自己的版本", (summarized with { Card = "自己的版本" }).CardPreview());
    }

    [TestMethod]
    public void GroupedAmountsAndPercentagesUseComparableUnitsAndRejectAmbiguousCurrencies()
    {
        var calls = new[] {
            Sample("报价 ￥1,200.50 元。折扣5%"),
            Sample("报价$2,000.50，折扣7.5%", 1),
            Sample("报价$3万元", 2),
            Sample("报价 0.25 万元", 3),
            Sample("报价 99999999999999999999999999999999999 元", 4),
            Sample("报价€2,100.50", 5),
            Sample("报价 0.3 万美元", 6),
            Sample("报价 0.24 万欧元", 7)
        };
        var values = CallReview.Metrics(calls).Select(c => c.Detail).ToArray();
        CollectionAssert.AreEqual(new[] { "报价 1200.5元", "折扣 5%", "报价 2000.5美元", "折扣 7.5% · 较上次 +2.5 个百分点",
            "报价 · 数值或币种待确认", "报价 2500元 · 较上次 +1299.5元", "报价 · 数值或币种待确认", "报价 2100.5欧元",
            "报价 3000美元 · 较上次 +999.5美元", "报价 2400欧元 · 较上次 +299.5欧元" }, values);
        Assert.IsEmpty(CallReview.Metrics(new[] { Sample("预算￥1,20元", 8) }));
    }

    [TestMethod]
    public void ManualChapterChangesPersistAndRepeatedApprovalNeverReplacesUserBookmarks()
    {
        var db = new LibraryDatabase(folder.FullName);
        var call = Sample("讨论费用");
        db.Import(call.File);
        var draft = call.Draft!;
        db.SaveVersion(draft);
        var chapters = db.Chapters(draft);
        Assert.HasCount(2, chapters);
        db.SaveHistory(call.File.MediaId, TimeSpan.Zero, new[] { TimeSpan.FromMilliseconds(100) });
        db.SaveBookmarkNote(call.File.MediaId, TimeSpan.FromMilliseconds(100), "手动");
        db.SaveChapters(draft, chapters[..1], false);
        Assert.HasCount(1, db.Chapters(draft));
        Assert.HasCount(1, db.LoadHistory(call.File.MediaId).Bookmarks);
        db.SaveChapters(draft, chapters, true);
        db.SaveChapters(draft, chapters, true);
        var marks = db.BookmarkNotes(call.File.MediaId);
        Assert.HasCount(2, marks);
        Assert.AreEqual("手动", marks[TimeSpan.FromMilliseconds(100)]);
        Assert.Contains("自动建议", marks[TimeSpan.FromSeconds(25)]);
    }

    private sealed class Embeddings(bool remote = false, bool ranked = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string text = await request.Content!.ReadAsStringAsync(token);
            if (request.RequestUri!.AbsoluteUri == "http://127.0.0.1:11434/api/show")
            {
                Assert.DoesNotContain("input", text);
                return new(HttpStatusCode.OK) { Content = remote
                    ? JsonContent.Create(new { capabilities = new[] { "embedding" }, remote_model = "elsewhere" })
                    : JsonContent.Create(new { capabilities = new[] { "embedding" } }) };
            }
            Assert.IsFalse(remote, "Queries and transcript text may not be sent to a remote alias.");
            Assert.AreEqual("http://127.0.0.1:11434/api/embed", request.RequestUri.AbsoluteUri);
            Assert.DoesNotContain("BLOCKED", text);
            if (ranked)
            {
                using var payload = System.Text.Json.JsonDocument.Parse(text);
                var embeddings = payload.RootElement.GetProperty("input").EnumerateArray()
                    .Select(s => s.GetString() is "query" or "last" ? new float[] { 1, 0 } : [1, 1]).ToArray();
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { embeddings }) };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { embeddings = new float[][] { [1, 0], [1, 0], [0, 1] } }) };
        }
    }

    [TestMethod, DoNotParallelize]
    public async Task OfflineSemanticSearchRequiresLocallyHostedEmbeddingCapability()
    {
        bool offline = NetworkPolicy.Offline;
        try
        {
            NetworkPolicy.Apply(true);
            var calls = new[] { Sample("会议时间") };
            using var remote = new HttpClient(new Embeddings(true));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => LocalReviewIndex.AskAsync(calls, "会议", "alias", default, remote));
            using var local = new HttpClient(new Embeddings());
            Assert.AreEqual("会议时间", (await LocalReviewIndex.AskAsync(calls, "会议", "embed", default, local)).Single().Line.Text);
            await Assert.ThrowsAsync<OperationCanceledException>(() => LocalReviewIndex.AskAsync(calls, "会议", "embed", new CancellationToken(true), local));
        }
        finally { NetworkPolicy.Apply(offline); }
    }

    [TestMethod]
    public async Task LaterSemanticBatchesCanDisplaceWeakMatchesWithoutReorderingEqualScores()
    {
        var call = Sample("query");
        var draft = call.Draft!;
        var lines = Enumerable.Range(0, 33).Select(i => draft.Lines[0] with { Text = i == 32 ? "last" : $"item-{i}", Id = Guid.NewGuid() }).ToArray();
        using var local = new HttpClient(new Embeddings(ranked: true));
        var hits = await LocalReviewIndex.AskAsync(new[] { call with { Draft = draft with { Lines = lines } } }, "query", "embed", default, local);
        CollectionAssert.AreEqual(new[] { lines[^1] }.Concat(lines.Take(29)).ToArray(), hits.Select(h => h.Line).ToArray());
    }

    [TestMethod]
    public async Task SemanticSearchNeverReceivesHiddenOrProtectedSamples()
    {
        var call = Sample("项目进展");
        var other = Sample("BLOCKED", 2);
        using var client = new HttpClient(new Embeddings());
        var hits = await LocalReviewIndex.AskAsync(new[] { call, other with { Hidden = true }, other with { File = other.File with { Protected = true } } }, "进度", "embed", default, client);
        Assert.AreEqual("项目进展", hits.Single().Line.Text);
    }
}
