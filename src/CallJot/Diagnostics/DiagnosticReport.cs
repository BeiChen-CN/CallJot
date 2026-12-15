using System.Text;
using CallJot.Detection;

namespace CallJot.Diagnostics;

internal sealed class DiagnosticRow(RootSample sample, DetectionRules rules)
{
    private CallObservation Observation => sample.Observation;
    private bool RecheckingEnd => sample.Status.Phase == CallPhase.Connected &&
        ((!Observation.WindowExists && Observation.CallWindow != 0) ||
         (Observation.ReadSucceeded && Observation.WindowExists && !Observation.IsHidden &&
          !Observation.IsMinimized && !Observation.HasDurationControl));

    public string Process => $"PID {sample.Status.Root.Id}";
    public string Phase => sample.Status.Phase switch
    {
        CallPhase.Idle => "空闲",
        CallPhase.Pending => "等待接通",
        CallPhase.Connected when sample.Status.IsStale => "已接通 · 过期",
        CallPhase.Connected => "已接通",
        CallPhase.DetectionUnavailable => "暂不可读",
        _ => "微信未运行"
    };
    public string Window => Observation switch
    {
        { WindowExists: false, ReadSucceeded: false } => "读取失败",
        { WindowExists: false } => "未发现",
        { IsMinimized: true } => "已最小化",
        { IsHidden: true } => "已隐藏",
        { ReadSucceeded: false } => "读取失败",
        _ when rules.IsTray(sample.WindowClass) => "来电可见",
        _ => "通话可见"
    };
    public string Timer => Observation switch
    {
        { ReadSucceeded: false } => "未知",
        { WindowExists: false } => "—",
        _ when rules.IsTray(sample.WindowClass) => "未检查",
        { HasDurationControl: false } => "未发现",
        { DurationReady: false } => "未就绪",
        _ => "已就绪"
    };
    public string Confirmation => RecheckingEnd ? "结束复核" : sample.Status.Phase switch
    {
        CallPhase.Connected => "已确认",
        CallPhase.Pending when Observation.DurationReady => $"{sample.Confirmations} / {rules.ConfirmationSamples}",
        _ => $"0 / {rules.ConfirmationSamples}"
    };

    internal int Priority => sample.Status.IsStale ? 4 :
        !Observation.ReadSucceeded || Observation.IsHidden || Observation.IsMinimized ? 3 :
        RecheckingEnd ? 2 : sample.Status.Phase == CallPhase.Pending ? 1 : 0;

    internal string? Advice => sample.Status.IsStale ? $"超过 {rules.StaleAfter.TotalSeconds} 秒无法确认状态，仍保留通话。请恢复微信通话窗口。" :
        RecheckingEnd ? $"正在复核通话是否结束，窗口或计时控件连续消失 {rules.EndGrace.TotalSeconds} 秒后解除接通。" :
        Observation.IsHidden || Observation.IsMinimized ? "请恢复微信通话窗口，让计时控件可见。" :
        !Observation.ReadSucceeded ? "读取窗口失败，请确认微信与录音软件的运行权限一致。" :
        sample.Status.Phase != CallPhase.Pending ? null :
        Observation.DurationReady ? $"计时控件已连续 {sample.Confirmations} 次就绪，等待采样确认。" :
        rules.IsTray(sample.WindowClass) ? "检测到来电，接听前不会确认接通。" :
        "等待计时控件就绪。若已接通，请保持通话窗口可见并刷新结构。";

    internal string Description => $"{Process}　{Phase} · {Window} · 计时 {Timer} · {Confirmation}";
}

internal sealed class DiagnosticReport(DetectionRules rules)
{
    internal DiagnosticReport() : this(DetectionRules.BuiltIn) { }

    internal string RuleStatus => $"识别规则 · {rules.Status}。每 0.5 秒采样，计时控件连续 {rules.ConfirmationSamples} 次就绪后确认接通。" +
        $"结束复核 {rules.EndGrace.TotalSeconds} 秒，状态不可读 {rules.StaleAfter.TotalSeconds} 秒后提示。";
    private const int Capacity = 40;
    private readonly Queue<string> changes = new(Capacity);
    internal DetectorSample? Current { get; private set; }
    internal DiagnosticRow[] Rows { get; private set; } = [];
    internal string Summary { get; private set; } = "等待检测数据";
    internal string Advice { get; private set; } = "正在等待微信检测器的下一次采样。";
    internal string History => string.Join(Environment.NewLine, changes.Reverse());

    // Compare process identities, not enumeration order or PID alone.
    internal bool Record(DetectorSample sample)
    {
        var previous = Current;
        Current = sample;
        bool changed = false;
        void Log(string message)
        {
            changed = true;
            if (changes.Count == Capacity) changes.Dequeue();
            changes.Enqueue($"{sample.Time:HH:mm:ss.fff}　{message}");
        }

        if (sample.EnumerationFailed && previous?.EnumerationFailed != true) Log("微信进程或窗口枚举失败");
        if (!sample.EnumerationFailed && previous?.EnumerationFailed == true) Log("微信进程和窗口枚举恢复");
        if (previous != null)
            foreach (var old in previous.Roots)
                if (!sample.Roots.Exists(r => r.Status.Root == old.Status.Root)) Log($"PID {old.Status.Root.Id}　微信进程已退出");
        if (!sample.EnumerationFailed && sample.Roots.Count == 0 && previous?.Roots.Count != 0) Log("未检测到微信进程");
        foreach (var root in sample.Roots)
            if (previous == null || !previous.Roots.Contains(root)) Log(new DiagnosticRow(root, rules).Description);
        if (!changed) return false;

        Rows = sample.Roots.OrderBy(r => r.Status.Root.Id).Select(r => new DiagnosticRow(r, rules)).ToArray();
        int connected = sample.Roots.Count(r => r.Status.Phase == CallPhase.Connected);
        Summary = sample.EnumerationFailed ? "微信检测暂不可用" : Rows.Length switch
        {
            0 => "未检测到微信",
            1 => Rows[0].Phase,
            _ => $"{Rows.Length} 个微信进程组 · {connected} 路已接通"
        };
        if (sample.EnumerationFailed) Advice = "无法枚举微信进程或窗口，请检查微信是否正常运行。";
        else if (Rows.Length == 0) Advice = "请打开电脑端微信，登录后发起或接听通话。";
        else
        {
            var focus = Rows.MaxBy(row => row.Priority)!;
            Advice = focus.Advice is { } advice ? (Rows.Length > 1 ? focus.Process + " · " : "") + advice :
                connected > 0 ? "接通已确认。是否正在录音，请查看主窗口。" : "微信正在运行，等待来电或拨号窗口。";
        }
        return true;
    }

    internal string Format(string? inspection)
    {
        var text = new StringBuilder("微信通话识别诊断").AppendLine().AppendLine(RuleStatus);
        if (Current is { } sample)
        {
            text.AppendLine($"采样时间 {sample.Time:yyyy-MM-dd HH:mm:ss.fff zzz}　{Summary}").AppendLine(Advice);
            foreach (var root in sample.Roots)
            {
                var o = root.Observation;
                text.AppendLine(new DiagnosticRow(root, rules).Description)
                    .AppendLine($"RootStartedUtc={root.Status.Root.StartedUtc:O} Phase={root.Status.Phase} IsStale={root.Status.IsStale}")
                    .AppendLine($"HWND=0x{o.CallWindow:X} ClassName={WindowInspection.Identifier(root.WindowClass ?? "")} WindowExists={o.WindowExists} IsMinimized={o.IsMinimized} IsHidden={o.IsHidden}")
                    .AppendLine($"ReadSucceeded={o.ReadSucceeded} HasDurationControl={o.HasDurationControl} DurationReady={o.DurationReady}");
            }
            text.AppendLine().AppendLine("[状态变化 · 新到旧]").AppendLine(History);
        }
        if (inspection != null) text.AppendLine().AppendLine(inspection);
        return text.ToString();
    }
}
