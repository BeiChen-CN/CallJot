using CallJot.Settings;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class InferencePlanTests
{
    private static readonly ModelService Local = new() { Enabled = true, Url = "http://127.0.0.1:1234/v1", Model = "local" };
    private static readonly ModelService Remote = new() { Enabled = true, Url = "https://audio.example.test/v1", Model = "remote" };

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void EachStageUsesItsOwnServiceAndCanBeSuppressedIndependently(bool remoteAudio, bool remoteSummary)
    {
        var speech = remoteAudio ? Remote : new ModelService();
        var digest = remoteSummary ? Remote with { Url = "https://summary.example.test/v1" } : Local;
        var settings = new ModelSettings { Hotwords = "小林\n风筝", SummaryPreset = "会议纪要" }.WithServices(speech, digest);
        var plan = InferencePlan.Create(settings, "列出截止日期", false);
        Assert.AreEqual(remoteAudio, plan.Speech != null);
        Assert.AreEqual(digest.Url + "/chat/completions", plan.Summary!.Endpoint().AbsoluteUri);
        Assert.AreEqual("会议纪要", plan.Summary.ActivePreset);
        Assert.AreEqual("小林、风筝", plan.SpeechPrompt);
        Assert.AreEqual("列出截止日期", plan.SummaryPrompt);
        if (plan.Speech != null)
        {
            var message = plan.Consent(plan.Speech, "样本.wav");
            Assert.Contains("https://audio.example.test/v1/audio/transcriptions", message);
            Assert.Contains("小林、风筝", message);
            Assert.DoesNotContain("列出截止日期", message);
            Assert.DoesNotContain("summary.example.test", message);
        }
        var consent = plan.Consent(plan.Summary, "样本.wav", 2);
        Assert.Contains("2 个重点标记", consent);
        Assert.DoesNotContain("小林", consent);
        var offline = InferencePlan.Create(settings, "仅生成摘要", true);
        Assert.IsNull(offline.Speech);
        Assert.AreEqual(!remoteSummary, offline.Summary != null);
        Assert.AreEqual("小林、风筝", offline.SpeechPrompt);
    }

    [TestMethod]
    public void LegacyKeysRemainBoundToTheirOriginalStageAfterRoundTrip()
    {
        var path = Path.GetTempFileName();
        try
        {
            foreach (var kind in new[] { ModelMode.Audio, ModelMode.Chat })
            {
                var legacy = new ModelSettings().Edit(kind, Remote.Url, "old", "sample-key", false);
                var other = kind == ModelMode.Audio ? ModelMode.Chat : ModelMode.Audio;
                Assert.IsFalse(legacy.Service(other).Enabled);
                Assert.IsNull(legacy.Service(other).EncryptedKey);
                var split = legacy.WithServices(legacy.Service(ModelMode.Audio), legacy.Service(ModelMode.Chat));
                new AppSettings { Ai = split }.Save(path);
                var restored = AppSettings.Load(path, out var warning).Ai;
                Assert.IsNull(warning);
                Assert.IsNull(restored.EncryptedKey);
                Assert.IsNull(restored.Service(other).EncryptedKey);
                var request = restored.Service(kind).Request(kind);
                Assert.AreEqual("sample-key", request.ReadKey());
                Assert.ThrowsExactly<ArgumentException>(() => request.Edit(kind, Local.Url, "local", "", false));
                Assert.IsNull(request.Edit(kind, Local.Url, "local", "", true).ReadKey());
                Assert.DoesNotContain("sample-key", File.ReadAllText(path));
            }
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void LocalSpeechServiceRemainsAvailableOfflineWithNoSummary()
    {
        var settings = new ModelSettings { Hotwords = "北京\n上海" }.WithServices(Local, new());
        var plan = InferencePlan.Create(settings, "地名", true);
        Assert.AreEqual("http://127.0.0.1:1234/v1/audio/transcriptions", plan.Speech!.Endpoint().AbsoluteUri);
        Assert.AreEqual("北京、上海\n地名", plan.SpeechPrompt);
        Assert.IsNull(plan.Summary);
        Assert.AreEqual("", plan.SummaryPrompt);
    }
}
