using System.Text.Json;
using CallJot.Settings;
using CallJot.Shell;
using System.Windows.Forms;

namespace CallJot.Tests;

[TestClass]
public class ShortcutTests
{
    [TestMethod]
    public void DefaultsReserveNothingAndCustomKeysSurviveReload()
    {
        var held = new Dictionary<int, Keys>();
        var registrations = new ShortcutRegistrations((id, chord) => { held.Add(id, chord); return 0; }, id => held.Remove(id));
        registrations.Apply(new());
        Assert.IsEmpty(held);
        var settings = new ShortcutSettings { Enabled = true, Search = Keys.Control | Keys.Shift | Keys.D0, Panel = Keys.None, Stop = Keys.None };
        var saved = JsonSerializer.Deserialize<ShortcutSettings>(JsonSerializer.Serialize(settings))!;
        registrations.Apply(saved);
        Assert.HasCount(4, held);
        Assert.AreEqual(ShortcutAction.Search, registrations.Resolve(held.Single(x => x.Value == settings.Search).Key));
        Assert.IsFalse(held.ContainsValue(Keys.None));
        registrations.Apply(saved with { Enabled = false });
        Assert.IsEmpty(held);
    }

    [TestMethod]
    public void RejectsBareKeysReservedKeysAndDuplicatesBeforeRegistration()
    {
        var settings = new ShortcutSettings { Enabled = true };
        var registrations = new ShortcutRegistrations((_, _) => throw new AssertFailedException("无效快捷键不能注册"), _ => Assert.Fail());
        foreach (var key in new[] { Keys.B, Keys.Alt, Keys.Control | Keys.F12, Keys.Shift | Keys.A, settings.Stop })
        {
            var invalid = settings with { Pause = key };
            Assert.IsFalse(invalid.IsValid);
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => registrations.Apply(invalid));
            StringAssert.Contains(error.Message, "暂停");
        }
    }

    [TestMethod]
    public void ConflictReleasesOnlyNewKeysAndKeepsOldCommandsLive()
    {
        var held = new Dictionary<int, Keys>();
        const Keys busy = Keys.Alt | Keys.F15;
        var registrations = new ShortcutRegistrations((id, chord) =>
        {
            if (chord == busy) return 1409;
            held.Add(id, chord);
            return 0;
        }, id => Assert.IsTrue(held.Remove(id)));
        var original = new ShortcutSettings { Enabled = true };
        registrations.Apply(original);
        var before = held.ToDictionary(x => x.Key, x => registrations.Resolve(x.Key));
        var edit = original with { Start = Keys.Control | Keys.F13, Pause = original.Stop, Stop = Keys.None, Search = busy };
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => registrations.Apply(edit));
        StringAssert.Contains(error.Message, "搜索录制库");
        StringAssert.Contains(error.Message, "F15");
        CollectionAssert.AreEquivalent(before.Keys.ToArray(), held.Keys.ToArray());
        foreach (var (id, action) in before) Assert.AreEqual(action, registrations.Resolve(id));
    }

    [TestMethod]
    public void SwappingActionsReusesKeysAndRemovedMessagesCannotInvokeNewActions()
    {
        var held = new Dictionary<Keys, int>();
        var registrations = new ShortcutRegistrations((id, chord) => held.TryAdd(chord, id) ? 0 : 1409,
            id => held.Remove(held.Single(x => x.Value == id).Key));
        var original = new ShortcutSettings { Enabled = true };
        registrations.Apply(original);
        int start = held[original.Start], pause = held[original.Pause], stop = held[original.Stop];
        registrations.Apply(original with { Start = original.Pause, Pause = original.Start, Stop = Keys.Alt | Keys.F14 });
        Assert.AreEqual(ShortcutAction.Start, registrations.Resolve(pause));
        Assert.AreEqual(ShortcutAction.Pause, registrations.Resolve(start));
        Assert.IsNull(registrations.Resolve(stop));
        Assert.AreEqual(ShortcutAction.Stop, registrations.Resolve(held[Keys.Alt | Keys.F14]));
        registrations.Clear();
        Assert.IsEmpty(held);
        Assert.IsNull(registrations.Resolve(start));
    }
}
