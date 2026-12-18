using System.Text;
using CallJot.Detection;

namespace CallJot.Diagnostics;

internal sealed class DiagnosticRow(RootSample sample, DetectionRules weixinRules)
{
    private readonly DetectionRules rules = sample.Status.Root.Source == CallSource.Weixin ? weixinRules : DetectionRules.BuiltIn;
    private CallObservation Observation => sample.Observation;
    private bool RecheckingEnd => sample.Status.Phase == CallPhase.Connected &&
        ((!Observation.WindowExists && Observation.CallWindow != 0) ||
         (Observation.ReadSucceeded && Observation.WindowExists && !Observation.IsHidden &&
          !Observation.IsMinimized && !Observation.HasDurationControl));

    private string App => sample.Status.Root.Source.Label();
    public string Process => $"{App} · PID {sample.Status.Root.Id}";
    public string Phase => sample.Status.Phase switch
    {
        CallPhase.Idle => "空闲",
        CallPhase.Pending => "等待接通",
        CallPhase.Connected when sample.Status.IsStale => "已接通 · 过期",
        CallPhase.Connected when sample.Video => "视频已接通",
        CallPhase.Connected => "已接通",
        CallPhase.DetectionUnavailable => "暂不可读",
        _ => $"{App}未运行"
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

    internal int Priority => sample.Status.IsStale ? 5 :
        !Observation.ReadSucceeded || Observation.IsHidden || Observation.IsMinimized ? 4 :
        RecheckingEnd ? 3 : sample.Status.Phase == CallPhase.Pending ? 2 : sample.Status.Phase == CallPhase.Connected ? 1 : 0;

    private string? DingTalkHint => Observation.QqEvidence switch
    {
        QqEvidence.OtherPage when !Observation.ReadSucceeded => "检测到多个钉钉通话或会议窗口，无法确定录制目标。请只保留一个。",
        QqEvidence.OtherPage => "钉钉已离开通话或会议界面。",
        QqEvidence.Inactive => "钉钉正在等待接通、预览或已结束，或窗口内的通话控件有冲突。",
        _ when Observation.ReadSucceeded && !Observation.WindowExists => "未匹配钉钉独立通话或会议窗口。请检查客户端版本和窗口结构。",
        _ when Observation.ReadSucceeded && !Observation.DurationReady => "请显示钉钉通话或会议窗口中的计时、麦克风和挂断或离会按钮。",
        _ => null
    };

    private string? QqHint => sample.Status.Root.Source is CallSource.Feishu or CallSource.TencentMeeting or CallSource.Discord or CallSource.Teams
        ? Observation.DurationReady ? null : $"无法确认{App}通话，请只保留一个独立通话窗口，并显示计时、麦克风和离开按钮。"
        : Observation.QqEvidence switch
    {
        QqEvidence.Inactive => "QQ 正在呼叫、等待接听或已结束。",
        QqEvidence.NoHangUp => "QQ 窗口已匹配，未找到可用的挂断按钮。",
        QqEvidence.NoTimer => "QQ 窗口已匹配，缺少有效计时或麦克风控件。",
        QqEvidence.Voice => "QQ 计时和挂断按钮已就绪，未检测到视频操作。",
        QqEvidence.Video => "QQ 计时、挂断和视频操作已就绪。",
        QqEvidence.OtherPage => "QQ 已离开单人通话界面。",
        _ when sample.Status.Root.Source == CallSource.QQ && Observation.ReadSucceeded && !Observation.WindowExists =>
            "未匹配到 QQ 单人通话窗口。若正在通话，请检查客户端版本并读取窗口结构。",
        _ => null
    };

    internal string? Advice => sample.Status.IsStale ? $"超过 {rules.StaleAfter.TotalSeconds} 秒无法确认状态，仍保留通话。请恢复{App}通话窗口。" :
        RecheckingEnd ? $"正在复核通话是否结束，窗口或计时控件连续消失 {rules.EndGrace.TotalSeconds} 秒后解除接通。" :
        Observation.IsHidden || Observation.IsMinimized ? $"请恢复{App}通话窗口，让计时控件可见。" :
        sample.Status.Root.Source == CallSource.DingTalk && DingTalkHint is { } dingTalk ? dingTalk :
        !Observation.ReadSucceeded ? $"读取窗口失败，请确认{App}与录音软件的运行权限一致。" :
        QqHint is { } hint ? hint :
        sample.Status.Phase != CallPhase.Pending ? null :
        Observation.DurationReady ? $"计时控件已连续 {sample.Confirmations} 次就绪，等待采样确认。" :
        rules.IsTray(sample.WindowClass) ? "检测到来电，接听前不会确认接通。" :
        "等待计时控件就绪。若已接通，请保持通话窗口可见并刷新结构。";

    internal string Description => $"{App} · {Phase} · {Window} · 计时 {Timer} · {Confirmation}";
}

internal sealed class DiagnosticReport(DetectionRules rules)
{
    internal DiagnosticReport() : this(DetectionRules.BuiltIn) { }

    internal string RuleStatus => $"微信规则 · {rules.Status}。每 0.5 秒采样，计时控件连续 {rules.ConfirmationSamples} 次就绪后确认接通。" +
        $"结束复核 {rules.EndGrace.TotalSeconds} 秒，状态不可读 {rules.StaleAfter.TotalSeconds} 秒后提示。" +
        (Current?.SourceNames.Contains("QQ", StringComparison.Ordinal) == true ? "\nQQ NT 试验规则 · 连续两次检测到计时和挂断按钮后确认接通。" : "") +
        (Current?.SourceNames.Contains("钉钉", StringComparison.Ordinal) == true ? "\n钉钉试验规则 · 尚未实机验证。独立窗口内连续两次检测到计时、麦克风和挂断或离会按钮后确认接通。" : "");
    private const int Capacity = 40;
    private readonly Queue<(DateTimeOffset Time, int? Pid, string State)> changes = new(Capacity);
    internal DetectorSample? Current { get; private set; }
    internal DiagnosticRow[] Rows { get; private set; } = [];
    internal string Summary { get; private set; } = "等待检测数据";
    internal string Advice { get; private set; } = "正在等待下一次采样。";
    internal string History => string.Join(Environment.NewLine, changes.Reverse().Select(c =>
        c.Pid is int id ? $"{c.Time:HH:mm:ss.fff}　PID {id}　{c.State}" : $"{c.Time:HH:mm:ss.fff}　{c.State}"));

    // Compare process identities, not enumeration order or PID alone.
    internal bool Record(DetectorSample sample)
    {
        var previous = Current;
        Current = sample;
        bool changed = false;
        void Log(string message, int? pid = null)
        {
            changed = true;
            if (changes.Count == Capacity) changes.Dequeue();
            changes.Enqueue((sample.Time, pid, message));
        }

        string apps = sample.SourceNames;
        if (previous?.SourceNames != apps) changed = true;
        if (sample.EnumerationFailed && previous?.EnumerationFailed != true) Log("通话进程或窗口枚举失败");
        if (!sample.EnumerationFailed && previous?.EnumerationFailed == true) Log("通话进程和窗口枚举恢复");
        if (previous != null)
            foreach (var old in previous.Roots)
                if (!sample.Roots.Exists(r => r.Status.Root == old.Status.Root)) Log(old.Status.Root.Source.Label() + "进程已退出", old.Status.Root.Id);
        if (!sample.EnumerationFailed && sample.Roots.Count == 0 && (previous?.Roots.Count != 0 || previous?.SourceNames != apps))
            Log(apps.Length == 0 ? "监听已关闭" : $"未检测到{apps}进程");
        foreach (var root in sample.Roots)
            if (previous == null || !previous.Roots.Contains(root)) Log(new DiagnosticRow(root, rules).Description, root.Status.Root.Id);
        if (!changed) return false;

        Rows = sample.Roots.OrderBy(r => r.Status.Root.Id).Select(r => new DiagnosticRow(r, rules)).ToArray();
        int connected = sample.Roots.Count(r => r.Status.Phase == CallPhase.Connected);
        Summary = sample.EnumerationFailed ? "通话检测暂不可用" : Rows.Length switch
        {
            0 => apps.Length == 0 ? "监听已关闭" : $"未检测到{apps}",
            1 => Rows[0].Phase,
            _ => $"{Rows.Length} 个进程组 · {connected} 路已接通"
        };
        if (sample.EnumerationFailed) Advice = "无法枚举进程或窗口，请检查客户端是否正常运行。";
        else if (Rows.Length == 0) Advice = apps.Length == 0 ? "请在设置中启用通话来源。" : $"请检查 {apps} 是否已启动。";
        else
        {
            var focus = Rows.MaxBy(row => row.Priority)!;
            Advice = focus.Advice is { } advice ? (Rows.Length > 1 ? focus.Process + " · " : "") + advice :
                connected > 0 ? "接通已确认。录制状态请查看主窗口。" : "客户端运行中，等待通话窗口。";
        }
        return true;
    }

    // Share only known state labels and metrics. UIA text, device IDs, process identities and timestamps stay local.
    internal string Format(QualitySnapshot? quality)
    {
        var text = new StringBuilder("通话诊断 · 脱敏报告").AppendLine().AppendLine(RuleStatus).AppendLine(Summary);
        if (quality != null)
            text.AppendLine().AppendLine("[录制质量]").AppendLine(quality.Capture).AppendLine(QualitySnapshot.Explanation)
                .AppendLine("[本进程 · 旧到新]").AppendLine(quality.Resources);
        if (Current is { } sample)
        {
            foreach (var root in sample.Roots)
            {
                var o = root.Observation;
                text.AppendLine().AppendLine(new DiagnosticRow(root, rules).Description)
                    .AppendLine($"Phase={root.Status.Phase} IsStale={root.Status.IsStale}")
                    .AppendLine($"WindowExists={o.WindowExists} IsMinimized={o.IsMinimized} IsHidden={o.IsHidden}")
                    .AppendLine($"ReadSucceeded={o.ReadSucceeded} HasDurationControl={o.HasDurationControl} DurationReady={o.DurationReady}")
                    .AppendLine($"CanConfirm={root.Signal.Connected} VideoEvidence={root.Video}");
                if (root.Status.Root.Source == CallSource.QQ) text.AppendLine($"QqEvidence={o.QqEvidence}");
            }
            text.AppendLine().AppendLine("[状态变化 · 新到旧]");
            foreach (var change in changes.Reverse()) text.AppendLine(change.State);
        }
        return text.ToString();
    }
}
