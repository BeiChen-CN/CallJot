using System.Diagnostics;
using System.Text.Json;
using System.Windows.Automation;
using CallJot.Detection;
using CallJot.Settings;

namespace CallJot.Diagnostics;

internal static class WindowFingerprint
{
    private static readonly HashSet<string> SafeTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "语音通话", "视频通话", "音视频通话", "通话",
        "QQ语音通话", "QQ 语音通话", "QQ视频通话", "QQ 视频通话",
        "QQ音视频通话", "QQ 音视频通话", "QQ通话", "QQ 通话",
        "QQ", "微信", "WeChat", "Weixin",
        "腾讯会议", "飞书会议", "飞书视频会议", "飞书语音通话", "飞书视频通话",
        "Discord Popout", "Discord Call", "Discord 通话",
        "Microsoft Teams Meeting", "Microsoft Teams 会议", "Meeting | Microsoft Teams",
        "Voice Call", "Video Call", "QQ Call"
    };

    private static readonly HashSet<string> SafeLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "挂断", "结束通话", "退出通话", "离开会议", "结束会议",
        "静音", "取消静音", "关闭麦克风", "开启麦克风", "打开麦克风",
        "关闭摄像头", "开启摄像头", "关闭视频", "开启视频", "摄像头已开",
        "切换到语音通话", "切换为语音通话", "切换到语音",
        "切换到视频通话", "切换为视频通话", "切换到视频",
        "屏幕共享", "停止共享", "切换至宫格模式",
        "成员列表", "查看成员", "群成员", "全员静音",
        "接听", "拒绝", "拒接", "取消", "取消呼叫", "回拨", "重新拨打",
        "等待对方接听", "正在呼叫", "呼叫中", "连接中",
        "未接来电", "未接听", "无人接听", "已取消", "已拒绝", "对方已拒绝", "通话已结束", "通话结束",
        "群通话", "群语音", "群视频", "群语音通话", "群视频通话", "多人通话",
        "Mute", "Unmute", "Leave Call", "End Call", "Hang up", "Turn Off Camera", "Turn On Camera",
        "Switch to Voice", "Switch to Voice Call", "Switch to Video", "Switch to Video Call",
        "Accept", "Decline", "Cancel", "Members", "Group Call"
    };

    internal sealed record ControlEntry(string ControlType, string ClassName, string AutomationId,
        bool IsEnabled, bool IsOffscreen, string Label);

    internal sealed record WindowEntry(string Source, string Image, string? ClientVersion,
        string WindowClass, bool IsOffscreen, string Title, ControlEntry[] Controls);

    internal static string RedactTitle(string title)
    {
        var trimmed = title.Trim();
        if (trimmed.Length == 0) return "";
        return SafeTitles.Contains(trimmed) ? trimmed : $"<title len={trimmed.Length}>";
    }

    internal static string RedactLabel(string label)
    {
        var trimmed = label.Trim();
        if (trimmed.Length == 0) return "";
        if (QqCallControls.IsElapsed(trimmed) || trimmed is "00:00" or "00:00:00") return $"<timer {trimmed.Length}>";
        if (SafeLabels.Contains(trimmed.AsSpan().TrimEnd(".…").ToString())) return trimmed;
        return $"<redacted len={trimmed.Length}>";
    }

    private static string? ProcessVersion(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.MainModule?.FileVersionInfo.FileVersion;
        }
        catch { return null; }
    }

    internal static string ExportJson(CancellationToken token, DetectionRules weixinRules, QqRules qqRules, SourceSettings sources)
    {
        var entries = new List<WindowEntry>();
        var windows = CallDetector.WindowsByRoot(sources);
        var qqProfile = qqRules.Select(QqRules.RunningVersion());
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ProcessIdProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.NameProperty);
        using var active = cache.Activate();

        foreach (var (root, handles) in windows)
        {
            string? clientVersion = ProcessVersion(root.Id);
            foreach (var hwnd in handles)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var window = AutomationElement.FromHandle(hwnd);
                    if (CallDetector.GetWindowThreadProcessId(hwnd, out int owner) == 0 || window.Cached.ProcessId != owner) continue;
                    var cls = window.Cached.ClassName;
                    var rawTitle = window.Cached.Name ?? "";
                    bool inspectChildren = root.Source switch
                    {
                        CallSource.Weixin => cls.StartsWith("mmui::VOIP", StringComparison.OrdinalIgnoreCase) || weixinRules.IsCallWindow(cls) || weixinRules.IsTray(cls),
                        CallSource.QQ => QqAdapter.IsCallWindow(cls, rawTitle, qqProfile),
                        CallSource.Feishu or CallSource.TencentMeeting => MeetingAdapter.Candidate(root.Source, cls, rawTitle),
                        CallSource.DingTalk => DingTalkWindow.Candidate(cls, rawTitle),
                        CallSource.Discord or CallSource.Teams => new ConferenceWindow(root.Source).Candidate(cls, rawTitle),
                        _ => false
                    };
                    if (!inspectChildren) continue;
                    var controls = new List<ControlEntry>(64);
                    foreach (AutomationElement child in window.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                    {
                        token.ThrowIfCancellationRequested();
                        if (controls.Count >= 120) break;
                        var c = child.Cached;
                        if (c.ProcessId != owner) continue;
                        var typeName = c.ControlType.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal);
                        if (typeName is "Image") continue;
                        controls.Add(new(
                            typeName,
                            WindowInspection.Identifier(c.ClassName),
                            WindowInspection.ControlId(c.AutomationId),
                            c.IsEnabled,
                            c.IsOffscreen,
                            RedactLabel(c.Name ?? "")));
                    }
                    entries.Add(new(
                        root.Source.Label(),
                        root.Source.Image(),
                        clientVersion,
                        WindowInspection.Identifier(cls),
                        window.Cached.IsOffscreen,
                        RedactTitle(rawTitle),
                        controls.ToArray()));
                }
                catch (Exception e) when (CallDetector.IsAccessError(e)) { }
            }
        }
        return JsonSerializer.Serialize(new
        {
            schema = 1,
            capturedAt = DateTimeOffset.Now.ToString("O"),
            redacted = true,
            windows = entries
        }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
}
