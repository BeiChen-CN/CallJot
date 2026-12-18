using CallJot.Detection;
using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class ContactProfileTests
{
    [TestMethod]
    public void SameNameDoesNotCrossPlatformsOrInferIdentityFromNickname()
    {
        var wx = new ContactProfile { Name = "小林", Account = "wxid_one", Audio = AudioFormat.Mp3 };
        var qq = new ContactProfile { Name = "小林", Source = "QQ", Account = "123456" };
        var settings = new AppSettings { Contacts = [wx, qq] };
        Assert.IsTrue(ContactProfile.Valid(settings.Contacts));
        Assert.IsFalse(ContactProfile.Valid([wx, wx with { Id = Guid.NewGuid() }]));
        var id = new CallIdentity(10, DateTime.UnixEpoch, 1);
        var peer = new CallDetails(21, 10, false, "小林", wx.Account);
        Assert.AreEqual(wx, ContactProfile.Resolve(settings, id, peer));
        Assert.IsNull(ContactProfile.Resolve(settings, id, peer with { ContactId = null }));
        Assert.IsNull(ContactProfile.Resolve(settings, id with { Source = CallSource.QQ }, peer));
        Assert.AreEqual(AudioFormat.Mp3, wx.Options(settings.Recording).Audio);
        Assert.AreEqual(settings.Recording.Video, wx.Options(settings.Recording).Video);
    }

    [TestMethod]
    public void ContactSearchUsesUserFacingFieldsWithoutMatchingPrivateConfiguration()
    {
        var contact = new ContactProfile { Name = "林同学", Source = "微信", Account = "wxid_lin", Note = "供应商",
            Tags = "Delta", Folder = @"C:\顶层机密", Template = "个人模板", Vocabulary = "内部词" };
        foreach (string key in new[] { "同学", "微信", "WXID_LIN", "delta", "供应商" }) Assert.IsTrue(contact.Matches(key));
        foreach (string key in new[] { "QQ", "顶层机密", "个人模板", "内部词" }) Assert.IsFalse(contact.Matches(key));
    }

    [TestMethod]
    public void LinkedTimelineUsesProfileOnlyUntilDisabledOrUnlinked()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var db = new LibraryDatabase(root.FullName);
            var file = new RecordingFile(Path.Combine(root.FullName,"test.wav"), TimeSpan.FromSeconds(3), 64, "已保存") { Source = "QQ" };
            db.Import(file);
            var p = new ContactProfile { Name = "小林", Source = "QQ", Vocabulary = "燕京", Template = "只整理日期" };
            Assert.ThrowsExactly<InvalidOperationException>(() => db.LinkContact(file, p with { Source = "微信" }));
            db.LinkContact(file, p);
            var linked = db.Query().Single();
            Assert.AreEqual(p.Id, linked.ContactProfileId);
            var settings = new ModelSettings { Hotwords = "北平", Mode = ModelMode.Chat, Url = "https://example.test/v1", Model = "chat" };
            var plan = InferencePlan.Create(settings, "", false);
            var personal = plan.Personalize(ContactProfile.Apply(linked, [p]));
            Assert.Contains("北平", personal.SpeechPrompt);
            Assert.Contains("燕京", personal.SpeechPrompt);
            Assert.AreEqual(p.Template, personal.Summary!.TemplateFor(personal.Summary.ActivePreset));
            Assert.AreEqual(plan, plan.Personalize(ContactProfile.Apply(linked, [p with { Enabled = false }])));
            db.LinkContact(file, null);
            Assert.IsNull(db.Query().Single().ContactProfileId);
        }
        finally { root.Delete(true); }
    }
}
