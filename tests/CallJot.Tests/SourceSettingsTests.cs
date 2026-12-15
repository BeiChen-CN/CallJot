using System.Text.Json;
using CallJot.Detection;
using CallJot.Settings;

namespace CallJot.Tests;

[TestClass]
public class SourceSettingsTests
{
    private static readonly IgnoreRule Lin = new(CallSource.Weixin, "wxid_TestOnly", "小林");
    private static readonly CallDetails Caller = new(1, 2, false, Lin.Label, Lin.ContactId);

    [TestMethod]
    public void ExistingSettingsKeepWeixinOnlyUntilTheUserChoosesAnotherSource()
    {
        var initial = JsonSerializer.Deserialize<SourceSettings>("{}")!;
        Assert.IsTrue(initial.Enabled(CallSource.Weixin));
        Assert.IsFalse(initial.Enabled(CallSource.QQ));
        Assert.IsFalse(initial.Enabled((CallSource)99));
        Assert.IsFalse(initial.Ignore(CallSource.Weixin, Caller));
        var qqOnly = initial with { Weixin = false, QQ = true, Rules = [Lin] };
        Assert.IsTrue(qqOnly.Enabled(CallSource.QQ));
        Assert.IsFalse(qqOnly.Enabled(CallSource.Weixin));
        Assert.IsFalse(qqOnly.Ignore(CallSource.Weixin, Caller));
        Assert.IsFalse(qqOnly.Ignore(CallSource.QQ, Caller));
        Assert.IsTrue((qqOnly with { QQ = false }).IsValid);
    }

    [TestMethod]
    public void IgnoreRequiresTheExactPlatformAccountAndAnUnambiguousCurrentName()
    {
        var settings = new SourceSettings { QQ = true, Rules = [Lin] };
        Assert.IsTrue(settings.Ignore(CallSource.Weixin, Caller));
        Assert.IsFalse(settings.Ignore(CallSource.QQ, Caller));
        Assert.IsFalse(settings.Ignore(CallSource.Weixin, null));
        Assert.IsFalse(settings.Ignore(CallSource.Weixin, Caller with { Contact = null }));
        Assert.IsFalse(settings.Ignore(CallSource.Weixin, Caller with { Contact = "改名后" }));
        Assert.IsFalse(settings.Ignore(CallSource.Weixin, Caller with { ContactId = null }));
        Assert.IsFalse(settings.Ignore(CallSource.Weixin, Caller with { ContactId = Lin.Label }));
        Assert.IsFalse(settings.Ignore(CallSource.Weixin, Caller with { ContactId = "wxid_testonly" }));
        Assert.IsFalse(settings.Ignore(CallSource.Weixin, Caller with { ContactId = Lin.ContactId + " " }));
    }

    [TestMethod]
    public void ConflictsOnEitherFieldRequireConfirmationRegardlessOfOrder()
    {
        IgnoreRule[] conflicts = [Lin, Lin with { Label = "另一昵称" }, Lin with { ContactId = "wxid_Other" }];
        foreach (var conflict in conflicts)
        {
            var settings = new SourceSettings { Rules = [Lin, conflict] };
            Assert.IsFalse(settings.IsValid);
            Assert.IsFalse(settings.Ignore(CallSource.Weixin, Caller));
            Assert.IsFalse((settings with { Rules = [conflict, Lin] }).Ignore(CallSource.Weixin, Caller));
        }
    }

    [TestMethod]
    public void SameNameOnAnotherPlatformSurvivesSettingsRoundTripAndIndependentRemoval()
    {
        var qq = new IgnoreRule(CallSource.QQ, "123456789", Lin.Label);
        var settings = new SourceSettings { QQ = true, Rules = [Lin, qq] };
        var restored = JsonSerializer.Deserialize<SourceSettings>(JsonSerializer.Serialize(settings))!;
        var qqCaller = Caller with { ContactId = qq.ContactId, IsVideo = true };
        Assert.IsTrue(restored.IsValid);
        Assert.IsTrue(restored.Ignore(CallSource.Weixin, Caller));
        Assert.IsTrue(restored.Ignore(CallSource.QQ, qqCaller));
        Assert.IsFalse(restored.Ignore(CallSource.QQ, Caller));
        var removed = restored with { Rules = [restored.Rules[0]] };
        Assert.IsFalse(removed.Ignore(CallSource.QQ, qqCaller));
        Assert.IsTrue(removed.Ignore(CallSource.Weixin, Caller));
    }

    [TestMethod]
    public void MalformedRulesNeverSuppressAPrompt()
    {
        IgnoreRule[] broken = [Lin with { Source = (CallSource)99 }, Lin with { ContactId = "" },
            Lin with { ContactId = "id with spaces" }, Lin with { ContactId = null! }, Lin with { Label = " " },
            Lin with { Label = "小\n林" }, Lin with { Label = null! }];
        foreach (var rule in broken)
        {
            var settings = new SourceSettings { Rules = [rule] };
            Assert.IsFalse(settings.IsValid);
            Assert.IsFalse(settings.Ignore(rule.Source, Caller with { ContactId = rule.ContactId, Contact = rule.Label }));
        }
        Assert.IsFalse(new SourceSettings { Rules = [null!] }.IsValid);
        Assert.IsFalse(new SourceSettings { Rules = null! }.IsValid);
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<SourceSettings>(
            """{"Rules":[{"Label":"小林","ContactId":"wxid_TestOnly"}]}"""));
    }

    [TestMethod]
    public void FormattingSettingsOrEvidenceDoesNotExposeTheAccountOrNickname()
    {
        var settings = new SourceSettings { Rules = [Lin] };
        var diagnostic = $"{settings} {Lin} {Caller}";
        Assert.IsFalse(diagnostic.Contains(Lin.ContactId, StringComparison.Ordinal));
        Assert.IsFalse(diagnostic.Contains(Lin.Label, StringComparison.Ordinal));
    }
}
