using System.Windows.Automation;

namespace CallJot.Detection;

internal enum CallSource { Weixin, QQ, TencentMeeting, Feishu, DingTalk, Discord, Teams }

internal static class SourceLabel
{
    internal static string DisplayName(this CallSource source, bool english) => !english ? source.Label() : source switch
    {
        CallSource.Weixin => "WeChat", CallSource.Feishu => "Feishu", CallSource.TencentMeeting => "Tencent Meeting",
        CallSource.DingTalk => "DingTalk", _ => source.Label()
    };

    internal static string Label(this CallSource source) => source switch
    {
        CallSource.Weixin => "微信", CallSource.QQ => "QQ", CallSource.TencentMeeting => "腾讯会议", CallSource.Feishu => "飞书",
        CallSource.DingTalk => "钉钉",
        CallSource.Discord => "Discord", CallSource.Teams => "Teams",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };
    internal static bool ValidAccount(this CallSource source, string? key) => source switch
    {
        CallSource.Weixin => key is { Length: > 5 and <= 64 } && key.StartsWith("wxid_", StringComparison.Ordinal) &&
            key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'),
        CallSource.QQ => key is { Length: >= 5 and <= 10 } && key[0] != '0' && key.All(char.IsAsciiDigit) && uint.TryParse(key, out _),
        _ => false
    };

    internal static string Image(this CallSource source) => source switch
    {
        CallSource.Weixin => "Weixin.exe", CallSource.QQ => "QQ.exe", CallSource.TencentMeeting => "wemeetapp.exe", CallSource.Feishu => "Feishu.exe",
        CallSource.DingTalk => "DingTalk.exe",
        CallSource.Discord => "Discord.exe", CallSource.Teams => "ms-teams.exe",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };
}

internal sealed record WindowEvidence(bool CallWindow, bool HasTimer, bool Ready, string ClassName,
    bool Video = false, string? Contact = null, string? ContactId = null, QqEvidence Evidence = QqEvidence.None,
    ContactConfidence Confidence = ContactConfidence.Unknown)
{
    public override string ToString() => $"CallWindow={CallWindow} HasTimer={HasTimer} Ready={Ready} Video={Video}";
}

internal interface ICallAdapter
{
    CallSource Source { get; }
    WindowEvidence? Inspect(AutomationElement window, int pid, bool visible);
    CallDetails ReadDetails(AutomationElement window, CallObservation observed, WindowEvidence evidence);
}

internal sealed class WeixinAdapter(DetectionRules rules) : ICallAdapter
{
    public CallSource Source => CallSource.Weixin;
    private readonly Condition duration = DurationCondition(rules.DurationClasses);
    private readonly CallDetailsReader reader = new(rules);
    internal void Reset() => reader.Reset();
    private static Condition DurationCondition(IReadOnlyList<string> classes)
    {
        static Condition Match(string name) => new PropertyCondition(AutomationElement.ClassNameProperty, name);
        return classes.Count == 1 ? Match(classes[0]) : new OrCondition(classes.Select(Match).ToArray());
    }

    public WindowEvidence? Inspect(AutomationElement window, int pid, bool visible)
    {
        var cls = window.Current.ClassName;
        bool isCall = rules.IsCallWindow(cls);
        if (!isCall && !rules.IsTray(cls)) return null;
        var timer = isCall ? window.FindFirst(TreeScope.Descendants, duration) : null;
        bool ready = timer != null && timer.Current.IsEnabled && !timer.Current.IsOffscreen && timer.Current.ProcessId == pid;
        return new(isCall, timer != null, ready, cls);
    }

    public CallDetails ReadDetails(AutomationElement window, CallObservation observed, WindowEvidence evidence) =>
        reader.Read(observed, window, TimeSpan.FromMilliseconds(Environment.TickCount64));
}
