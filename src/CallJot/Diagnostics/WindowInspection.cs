using System.Text;
using System.Windows.Automation;
using CallJot.Detection;

namespace CallJot.Diagnostics;

internal static class WindowInspection
{
    internal static string Capture(CancellationToken token, DetectionRules rules, Settings.SourceSettings sources)
    {
        var result = new StringBuilder().AppendLine($"[窗口结构 · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}]");
        try
        {
            var windows = CallDetector.WindowsByRoot(sources);
            if (windows.Count == 0) return result.Append("未检测到已启用的通话来源").ToString();
            var cache = new CacheRequest();
            cache.Add(AutomationElement.ProcessIdProperty);
            cache.Add(AutomationElement.ClassNameProperty);
            cache.Add(AutomationElement.AutomationIdProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.IsEnabledProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            using var active = cache.Activate();
            int remaining = 200;
            foreach (var (root, handles) in windows)
            {
                result.AppendLine($"{root.Source.Label()} 根 PID {root.Id} · {handles.Count} 个顶层窗口");
                foreach (var hwnd in handles)
                {
                    token.ThrowIfCancellationRequested();
                    if (remaining-- == 0) return result.Append("已达到 200 项显示上限").ToString();
                    try
                    {
                        var window = AutomationElement.FromHandle(hwnd);
                        if (CallDetector.GetWindowThreadProcessId(hwnd, out int owner) == 0 || window.Cached.ProcessId != owner) continue;
                        var cls = window.Cached.ClassName;
                        result.Append($"HWND=0x{hwnd:X} ");
                        if (root.Source is CallSource.Discord or CallSource.Teams)
                        {
                            var signals = new ConferenceWindow(root.Source).Inspect(window, cls, owner, !window.Cached.IsOffscreen);
                            result.AppendLine(signals == null ? "未匹配独立通话窗口" : $"{root.Source.Label()} · Ready={signals.Ready} Video={signals.Video}");
                            continue;
                        }
                        if (root.Source == CallSource.DingTalk)
                        {
                            // Do not dump a participant list or dynamic identifiers, even for local inspection.
                            var match = DingTalkWindow.Inspect(window, cls, owner, !window.Cached.IsOffscreen);
                            result.AppendLine(match == null ? "未匹配钉钉独立通话或会议窗口" :
                                $"钉钉 · ClassName={match.ClassName} IsOffscreen={window.Cached.IsOffscreen} Ready={match.Ready} Video={match.Video}");
                            continue;
                        }
                        Describe(window, result);
                        // Never walk the main window, chat or contact lists.
                        if (root.Source is CallSource.Feishu or CallSource.TencentMeeting)
                        {
                            if (!MeetingAdapter.Candidate(root.Source, cls, window.Current.Name)) continue;
                        }
                        else if (root.Source == CallSource.QQ)
                        {
                            bool match = QqAdapter.IsCallWindow(cls, window.Current.Name);
                            result.AppendLine(match ? "  QQ 单人通话窗口匹配" : "  未匹配 QQ 通话窗口，已跳过内容");
                            if (!match) continue;
                        }
                        else if (!cls.StartsWith("mmui::VOIP", StringComparison.OrdinalIgnoreCase) &&
                                 !rules.IsCallWindow(cls) && !rules.IsTray(cls)) continue;
                        foreach (AutomationElement child in window.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                        {
                            token.ThrowIfCancellationRequested();
                            if (remaining-- == 0) return result.Append("已达到 200 项显示上限").ToString();
                            if (child.Cached.ProcessId == owner) Describe(child, result.Append("  "));
                        }
                    }
                    catch (Exception e) when (CallDetector.IsAccessError(e))
                    {
                        result.AppendLine("窗口已关闭或暂不可读");
                    }
                }
            }
        }
        catch (Exception e) when (CallDetector.IsAccessError(e))
        {
            result.AppendLine("无法读取通话进程或窗口，请稍后刷新。");
        }
        return result.ToString();
    }

    private static void Describe(AutomationElement element, StringBuilder result)
    {
        var info = element.Cached;
        result.Append($"PID={info.ProcessId} ClassName={Identifier(info.ClassName)} AutomationId={ControlId(info.AutomationId)} ");
        result.AppendLine($"ControlType={info.ControlType.ProgrammaticName} IsEnabled={info.IsEnabled} IsOffscreen={info.IsOffscreen}");
    }

    // Automation IDs can be assigned dynamically by Weixin. Only expose call-control tokens.
    internal static string ControlId(string value) => string.IsNullOrEmpty(value) ? "—" :
        value is "call-duration" or "call-timer" or "call-status" or "call-peer-name" or "call-peer-uin" ? value :
        value.StartsWith("voip_", StringComparison.OrdinalIgnoreCase) ? Identifier(value) : "已省略";

    internal static string Identifier(string value)
    {
        if (string.IsNullOrEmpty(value)) return "—";
        if (value == "Chrome_WidgetWin_1") return value;
        if (value.Length > 80 || value.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)) return "已省略";
        foreach (char c in value)
            if (!char.IsAsciiLetter(c) && c is not ('_' or ':' or '.' or '-')) return "已省略";
        return value;
    }
}
