namespace CallJot.Plugins;

public sealed class StatusAdapterPlugin : ICallSignalAdapter
{
    public string Describe(CallSignal signal)
    {
        string state = !signal.Readable ? "无法读取" : !signal.Visible ? "窗口隐藏" :
            !signal.HasTimer ? "等待计时" : !signal.Connected ? "接通确认中" : signal.Video ? "视频已接通" : "语音已接通";
        return $"{signal.Source} · {state}";
    }
}
