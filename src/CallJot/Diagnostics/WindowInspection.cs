using System.Text;
using System.Windows.Automation;
using CallJot.Detection;

namespace CallJot.Diagnostics;

internal static class WindowInspection
{
    internal static string Capture(CancellationToken token, DetectionRules rules)
    {
        var result = new StringBuilder().AppendLine($"[窗口结构 · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}]");
        try
        {
            var windows = WeixinCallDetector.WindowsByRoot();
            if (windows.Count == 0) return result.Append("未检测到微信进程").ToString();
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
                result.AppendLine($"微信根 PID {root.Id} · {handles.Count} 个顶层窗口");
                foreach (var hwnd in handles)
                {
                    token.ThrowIfCancellationRequested();
                    if (remaining-- == 0) return result.Append("已达到 200 项显示上限").ToString();
                    try
                    {
                        var window = AutomationElement.FromHandle(hwnd);
                        var cls = window.Cached.ClassName;
                        result.Append($"HWND=0x{hwnd:X} ");
                        Describe(window, result);
                        // Never walk the main window, chat or contact lists.
                        if (!cls.StartsWith("mmui::VOIP", StringComparison.OrdinalIgnoreCase) &&
                            !rules.IsCallWindow(cls) && !rules.IsTray(cls)) continue;
                        foreach (AutomationElement child in window.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                        {
                            token.ThrowIfCancellationRequested();
                            if (remaining-- == 0) return result.Append("已达到 200 项显示上限").ToString();
                            Describe(child, result.Append("  "));
                        }
                    }
                    catch (Exception e) when (WeixinCallDetector.IsAccessError(e))
                    {
                        result.AppendLine("窗口已关闭或暂不可读");
                    }
                }
            }
        }
        catch (Exception e) when (WeixinCallDetector.IsAccessError(e))
        {
            result.AppendLine("无法读取微信进程或窗口，请稍后刷新。");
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
        value.StartsWith("voip_", StringComparison.OrdinalIgnoreCase) ? Identifier(value) : "已省略";

    internal static string Identifier(string value)
    {
        if (string.IsNullOrEmpty(value)) return "—";
        if (value.Length > 80 || value.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)) return "已省略";
        foreach (char c in value)
            if (!char.IsAsciiLetter(c) && c is not ('_' or ':' or '.' or '-')) return "已省略";
        return value;
    }
}
