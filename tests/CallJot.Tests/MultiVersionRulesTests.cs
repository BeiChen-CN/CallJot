using System.Text.Json;
using CallJot.Detection;
using CallJot.Diagnostics;
using CallJot.Plugins;

namespace CallJot.Tests;

[TestClass]
public class MultiVersionRulesTests
{
    [TestMethod]
    public void QqRulesSelectsMatchingVersionRangeAndSupportsUserOverride()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string bundled = Path.Combine(dir.FullName, "qq.rules.json");
            string user = Path.Combine(dir.FullName, "user-qq.rules.json");
            File.WriteAllText(bundled, """
                {
                  "version": 1,
                  "profiles": [
                    {
                      "name": "Legacy",
                      "minVersion": "9.0.0.0",
                      "maxVersion": "9.8.9.9",
                      "windowClasses": ["Chrome_WidgetWin_1"],
                      "callTitles": ["旧版通话"],
                      "hangUpActions": ["挂断"],
                      "hangUpClasses": [],
                      "microphoneActions": ["静音"],
                      "videoActions": ["关闭摄像头"],
                      "switchToVideoActions": ["开启视频"],
                      "groupActions": ["成员列表"],
                      "groupTexts": ["群通话"],
                      "inactiveActions": ["接听"],
                      "inactiveTexts": ["正在呼叫"],
                      "avatarContainerClasses": []
                    },
                    {
                      "name": "Modern",
                      "minVersion": "9.9.0.0",
                      "maxVersion": null,
                      "windowClasses": ["Chrome_WidgetWin_1"],
                      "callTitles": ["语音通话", "视频通话"],
                      "hangUpActions": ["退出通话"],
                      "hangUpClasses": ["hangup-icon"],
                      "microphoneActions": ["关闭麦克风"],
                      "videoActions": ["关闭视频"],
                      "switchToVideoActions": ["开启视频"],
                      "groupActions": ["成员列表"],
                      "groupTexts": ["群通话"],
                      "inactiveActions": ["接听"],
                      "inactiveTexts": ["正在呼叫"],
                      "avatarContainerClasses": ["avatar-container"]
                    }
                  ]
                }
                """);
            var loaded = QqRules.Load(bundled, user);
            Assert.AreEqual("Legacy", loaded.Select(new Version(9, 8, 1, 0)).Name);
            Assert.AreEqual("Modern", loaded.Select(new Version(9, 9, 38, 55173)).Name);

            File.WriteAllText(user, "{invalid json");
            var fallback = QqRules.Load(bundled, user);
            StringAssert.Contains(fallback.Status, "无效");
            Assert.AreEqual("Modern", fallback.Select(new Version(9, 9, 38, 55173)).Name);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void QqControlsSupportStructuralHangUpClassAndSuggestedNicknameConfidence()
    {
        var controls = new QqCallControls();
        controls.AddAction("未知文案", enabled: true, className: "icon hangup-icon");
        controls.AddAction("关闭麦克风");
        controls.AddText("", "01:12");
        controls.AddSuggestedContact("林晓");
        var ev = controls.Evidence("Chrome_WidgetWin_1")!;
        Assert.IsTrue(ev.Ready);
        Assert.AreEqual("林晓", ev.Contact);
        Assert.IsNull(ev.ContactId);
        Assert.AreEqual(ContactConfidence.Suggested, ev.Confidence);

        // Control labels, timers, numbers and conflicting names must never become suggested contacts.
        var bad = new QqCallControls();
        bad.AddAction("退出通话");
        bad.AddAction("关闭麦克风");
        bad.AddText("", "01:12");
        bad.AddSuggestedContact("关闭麦克风");
        bad.AddSuggestedContact("01:12");
        bad.AddSuggestedContact("12345678");
        bad.AddSuggestedContact("语音通话");
        Assert.IsNull(bad.Evidence("Chrome_WidgetWin_1")!.Contact);
        Assert.AreEqual(ContactConfidence.Unknown, bad.Evidence("Chrome_WidgetWin_1")!.Confidence);

        // Verified requires both explicit peer name and valid UIN.
        var verified = new QqCallControls();
        verified.AddAction("End Call");
        verified.AddAction("Mute");
        verified.AddText("call-timer", "00:35");
        verified.AddText("call-peer-name", "林晓");
        verified.AddText("call-peer-uin", "22334455");
        var vEv = verified.Evidence("Chrome_WidgetWin_1")!;
        Assert.IsTrue(vEv.Ready);
        Assert.AreEqual(ContactConfidence.Verified, vEv.Confidence);
        Assert.AreEqual("22334455", vEv.ContactId);
    }

    [TestMethod]
    public void WeixinSignedProfileSetMatchesVersionRange()
    {
        using var signer = new SignedFixture();
        var rules = JsonSerializer.Deserialize<JsonElement>("""
            {
              "version": 2,
              "profiles": [
                {
                  "version": 1,
                  "minVersion": "4.2.0.0",
                  "maxVersion": "4.3.9.9",
                  "callWindowClasses": ["mmui::VOIPWindow"],
                  "trayWindowClasses": ["mmui::VOIPTrayWindow"],
                  "durationClasses": ["mmui::VOIPDurationTextView"],
                  "videoViewClasses": ["mmui::VOIPVideoStreamView"],
                  "videoActions": ["关闭摄像头"],
                  "callerNameIds": ["voip_caller_name"],
                  "confirmationSamples": 2,
                  "endGraceSeconds": 2,
                  "staleSeconds": 5
                }
              ]
            }
            """);
        var release = new ReleaseIndex(Updates.Current, "", []) { WeixinClient = new Version(4, 2, 1, 52), WeixinRules = rules };
        var proof = signer.Envelope(release);
        var matched = DetectionRules.FromSigned(proof, new Version(4, 2, 5, 10), signer.Trust);
        StringAssert.Contains(matched.Status, "4.2.5.10");
        Assert.ThrowsExactly<InvalidDataException>(() => DetectionRules.FromSigned(proof, new Version(4, 4, 0, 0), signer.Trust));
    }

    [TestMethod]
    public void FingerprintRedactsPersonalTitlesNamesAndIds()
    {
        Assert.AreEqual("语音通话", WindowFingerprint.RedactTitle("语音通话"));
        Assert.AreEqual("视频通话", WindowFingerprint.RedactTitle("视频通话"));
        Assert.AreEqual("<title len=5>", WindowFingerprint.RedactTitle("张三的聊天"));

        Assert.AreEqual("退出通话", WindowFingerprint.RedactLabel("退出通话"));
        Assert.AreEqual("<timer 5>", WindowFingerprint.RedactLabel("02:18"));
        Assert.AreEqual("<redacted len=2>", WindowFingerprint.RedactLabel("林晓"));
        Assert.AreEqual("<redacted len=9>", WindowFingerprint.RedactLabel("123456789"));
        Assert.AreEqual("已省略", WindowInspection.Identifier("wxid_secret123"));
    }
}
