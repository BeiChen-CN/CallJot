using CallJot.Detection;
using CallJot.Diagnostics;

namespace CallJot.Tests;

[TestClass]
public class DetectionRulesTests
{
    private const string Custom = """
        {
          "version": 1,
          "callWindowClasses": ["mmui::NewVOIPWindow", "mmui::VOIPSmallWindow"],
          "trayWindowClasses": ["mmui::VOIPIncomingWindow"],
          "durationClasses": ["mmui::VOIPTimer", "mmui::VOIPDurationView"],
          "videoViewClasses": ["mmui::VOIPVideoSurface"],
          "videoActions": ["Disable Camera"],
          "callerNameIds": ["voip_peer_name"],
          "confirmationSamples": 3,
          "endGraceSeconds": 4,
          "staleSeconds": 7
        }
        """;

    private string directory = null!;
    private string Bundled => Path.Combine(directory, "bundle.json");
    private string User => Path.Combine(directory, "user.json");

    [TestInitialize]
    public void CreateDirectory() => directory = Directory.CreateTempSubdirectory().FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(directory, true);

    [TestMethod]
    public void OverrideReplacesOnlyExactCallMarkersWithoutExposingLabelsInDiagnostics()
    {
        File.WriteAllText(Bundled, Custom.Replace("VOIPSmallWindow", "VOIPOldWindow"));
        File.WriteAllText(User, Custom);
        var rules = DetectionRules.Load(Bundled, User);
        Assert.IsTrue(rules.IsCallWindow("mmui::VOIPSmallWindow"));
        Assert.IsFalse(rules.IsCallWindow("mmui::VOIPOldWindow"));
        Assert.IsFalse(rules.IsCallWindow("mmui::VOIPIncomingWindow"));
        Assert.IsTrue(rules.IsTray("mmui::VOIPIncomingWindow"));
        Assert.IsTrue(rules.DurationClasses.Contains("mmui::VOIPTimer"));
        Assert.IsTrue(CallControls.IsCallerField("toolbar.voip_peer_name", rules));
        Assert.IsFalse(CallControls.IsCallerField("other_voip_peer_name", rules));
        Assert.IsFalse(CallControls.IsCallerField("voip_caller_name", rules));
        var controls = new CallControls(rules);
        controls.AddAction("Disable Camera Later");
        controls.AddView("mmui::VOIPVideoStreamView");
        Assert.IsFalse(controls.IsVideo);
        controls.AddAction(" disable camera ");
        Assert.IsTrue(controls.IsVideo);
        controls = new(rules);
        controls.AddView("mmui::VOIPVideoSurface");
        Assert.IsTrue(controls.IsVideo);
        var report = new DiagnosticReport(rules).Format(null);
        StringAssert.Contains(report, "用户规则");
        Assert.IsFalse(report.Contains(directory, StringComparison.Ordinal));
        Assert.IsFalse(report.Contains("Disable Camera", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("\"version\": 1", "\"version\": 2")]
    [DataRow("\"version\": 1", "\"version\": 1, \"version\": 1")]
    [DataRow("\"version\": 1", "\"version\": 1, \"process\": \"other.exe\"")]
    [DataRow("mmui::NewVOIPWindow", "mmui::MainWindow")]
    [DataRow("mmui::NewVOIPWindow", "mmui::VOIPIncomingWindow")]
    [DataRow("mmui::VOIPTimer", "mmui::VOIPButton")]
    [DataRow("voip_peer_name", "voip_.*name")]
    [DataRow("[\"voip_peer_name\"]", "[null]")]
    [DataRow("[\"Disable Camera\"]", "null")]
    [DataRow("[\"Disable Camera\"]", "[]")]
    [DataRow("\"confirmationSamples\": 3", "\"confirmationSamples\": 1")]
    [DataRow("\"endGraceSeconds\": 4,", "")]
    [DataRow("\"staleSeconds\": 7", "\"staleSeconds\": -1")]
    public void UnsafeOrIncompleteOverrideFallsBackAsAWhole(string original, string replacement)
    {
        File.WriteAllText(Bundled, Custom.Replace("voip_peer_name", "voip_saved_name"));
        File.WriteAllText(User, Custom.Replace(original, replacement));
        var rules = DetectionRules.Load(Bundled, User);
        Assert.IsTrue(rules.IsCallerField("voip_saved_name"));
        Assert.IsFalse(rules.IsCallerField("voip_peer_name"));
        StringAssert.Contains(rules.Status, "用户规则无效");
        StringAssert.Contains(rules.Status, "随附规则");
    }

    [TestMethod]
    public void MissingOverrideIsOptionalAndDamagedFilesRetainSafeBuiltInDetection()
    {
        File.WriteAllText(Bundled, Custom);
        var rules = DetectionRules.Load(Bundled, User);
        Assert.IsTrue(rules.IsCallerField("voip_peer_name"));
        Assert.IsFalse(rules.Status.Contains("用户规则", StringComparison.Ordinal));
        File.WriteAllText(User, Custom.PadRight(20000));
        File.WriteAllText(Bundled, "{bad");
        rules = DetectionRules.Load(Bundled, User);
        Assert.IsTrue(rules.IsCallWindow("mmui::VOIPWindow"));
        Assert.IsFalse(rules.IsCallWindow("mmui::VOIPSmallWindow"));
        Assert.IsTrue(rules.IsCallerField("voip_caller_name"));
        StringAssert.Contains(rules.Status, "内置规则");
    }

    [TestMethod]
    public void ConfirmationProgressStalenessAndEndGraceUseTheSameLoadedRules()
    {
        File.WriteAllText(Bundled, Custom);
        var rules = DetectionRules.Load(Bundled, User);
        var machine = new CallStateMachine(rules);
        var ready = new CallObservation(42, DateTime.UnixEpoch, 7, true, true, true, true, false, false, true);
        CallPhase At(int ms, CallObservation value) => machine.Observe(value, TimeSpan.FromMilliseconds(ms));
        Assert.AreEqual(CallPhase.Pending, At(0, ready));
        Assert.AreEqual(CallPhase.Pending, At(500, ready));
        var report = new DiagnosticReport(rules);
        var status = new CallStatus(new(42, DateTime.UnixEpoch), CallPhase.Pending, null);
        report.Record(new(DateTimeOffset.UnixEpoch, [new(status, ready, "mmui::NewVOIPWindow")
            { Confirmations = machine.Confirmations }], false));
        Assert.AreEqual("2 / 3", report.Rows[0].Confirmation);
        Assert.AreEqual(CallPhase.Connected, At(1000, ready));
        var hidden = ready with { IsHidden = true, HasDurationControl = false, DurationReady = false };
        At(1500, hidden);
        At(8499, hidden);
        Assert.IsFalse(machine.IsStale);
        At(8500, hidden);
        Assert.IsTrue(machine.IsStale);
        var gone = hidden with { IsHidden = false, WindowExists = false };
        At(9000, gone);
        Assert.AreEqual(CallPhase.Connected, At(12999, gone));
        Assert.AreEqual(CallPhase.Idle, At(13000, gone));
    }
}
