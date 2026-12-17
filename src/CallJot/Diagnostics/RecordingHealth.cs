using System.Runtime.InteropServices;

namespace CallJot.Diagnostics;

internal enum CaptureAlert { None, RemoteQuiet, MicQuiet, NoRemoteFrames, NoMicFrames, PictureStalled, Sync, Minimized, Disk }

internal static class AlertText
{
    internal static string Short(this CaptureAlert alert, bool english) => english ? alert switch
    {
        CaptureAlert.Disk => "Low disk", CaptureAlert.Minimized => "Minimized", CaptureAlert.Sync => "A/V drift",
        CaptureAlert.PictureStalled => "No video", CaptureAlert.NoMicFrames => "Mic lost",
        CaptureAlert.NoRemoteFrames => "No audio", CaptureAlert.MicQuiet => "Quiet mic",
        CaptureAlert.RemoteQuiet => "Quiet call", _ => ""
    } : alert switch
    {
        CaptureAlert.Disk => "空间不足", CaptureAlert.Minimized => "最小化", CaptureAlert.Sync => "音画偏差",
        CaptureAlert.PictureStalled => "画面停滞", CaptureAlert.NoMicFrames => "麦克断流",
        CaptureAlert.NoRemoteFrames => "对方断流", CaptureAlert.MicQuiet => "麦克安静",
        CaptureAlert.RemoteQuiet => "对方安静", _ => ""
    };
    internal static string Detail(this CaptureAlert alert, bool english = false) => english ? alert switch
    {
        CaptureAlert.Disk => "Low disk space. Free up space to continue.",
        CaptureAlert.Minimized => "Restore the call window to keep recording video.",
        CaptureAlert.Sync => "Audio and video are drifting. Check system load.",
        CaptureAlert.PictureStalled => "No new video frames. Check the call window.",
        CaptureAlert.NoMicFrames => "No microphone data. Check your device and permissions.",
        CaptureAlert.NoRemoteFrames => "No call audio data. The other person may be muted.",
        CaptureAlert.MicQuiet => "Microphone is quiet. Check the mute setting.",
        CaptureAlert.RemoteQuiet => "The call audio stream is active but quiet.",
        _ => ""
    } : alert switch
    {
        CaptureAlert.Disk => "磁盘空间不足，请释放空间",
        CaptureAlert.Minimized => "通话窗口已最小化，画面可能暂停",
        CaptureAlert.Sync => "音视频输出时间持续偏离，请检查系统负载",
        CaptureAlert.PictureStalled => "持续未收到新画面，请检查通话窗口",
        CaptureAlert.NoMicFrames => "未收到麦克风采样，请检查设备和权限",
        CaptureAlert.NoRemoteFrames => "通话进程仍在，未收到对方音频帧，可能处于静音",
        CaptureAlert.MicQuiet => "麦克风持续安静，请检查是否静音",
        CaptureAlert.RemoteQuiet => "对方持续安静，已收到音频帧",
        _ => ""
    };

    internal static string Failure(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "权限被拒绝，请检查设备与目录权限 · " + ex.Message,
        COMException { HResult: unchecked((int)0x88890004) or unchecked((int)0x88890026) } => "音频设备已断开或失效",
        _ => ex.Message
    };
}

internal readonly record struct QualitySample(long Milliseconds, long LocalFrames, long RemoteFrames, float Mic, float Remote,
    bool Video = false, bool Minimized = false, long NewPictures = 0, double SkewMs = 0, bool RemoteProcessAlive = true);

internal sealed class RecordingHealth
{
    private long lastMic, lastVoice, micSound, voiceSound, lastPicture, skewSince = -1, minimizedSince = -1;
    private long priorMic, priorVoice, priorPicture, transition;
    private CaptureAlert current, pending;
    private bool quietMicShown, quietRemoteShown;
    internal double Skew { get; private set; }
    internal long SkewDuration { get; private set; }
    internal long PeakSkewDuration { get; private set; }
    internal double PeakSkew { get; private set; }
    internal long PeakAt { get; private set; }

    internal CaptureAlert Evaluate(QualitySample s, int threshold)
    {
        long now = s.Milliseconds;
        if (s.LocalFrames > priorMic) lastMic = now;
        if (s.RemoteFrames > priorVoice) lastVoice = now;
        if (s.NewPictures > priorPicture || s.Minimized) lastPicture = now;
        priorMic = s.LocalFrames;
        priorVoice = s.RemoteFrames;
        priorPicture = s.NewPictures;
        if (s.Mic > .001f) { micSound = now; quietMicShown = false; }
        if (s.Remote > .001f) { voiceSound = now; quietRemoteShown = false; }
        if (s.Video && s.Minimized) { if (minimizedSince < 0) minimizedSince = now; }
        else minimizedSince = -1;
        Skew = s.SkewMs;
        if (s.Video && Math.Abs(Skew) > threshold)
        {
            if (skewSince < 0) skewSince = now;
            if (Math.Abs(Skew) > Math.Abs(PeakSkew)) { PeakSkew = Skew; PeakAt = now; }
        }
        else skewSince = -1;
        SkewDuration = skewSince < 0 ? 0 : now - skewSince;
        PeakSkewDuration = Math.Max(PeakSkewDuration, SkewDuration);
        var alert = minimizedSince >= 0 && now - minimizedSince >= 1000 ? CaptureAlert.Minimized :
            SkewDuration >= 3000 ? CaptureAlert.Sync :
            s.Video && now - lastPicture >= 7000 ? CaptureAlert.PictureStalled :
            now - lastMic >= 6000 ? CaptureAlert.NoMicFrames :
            s.RemoteProcessAlive && now - lastVoice >= 15000 ? CaptureAlert.NoRemoteFrames :
            !quietMicShown && now - micSound >= 30000 ? CaptureAlert.MicQuiet :
            !quietRemoteShown && s.RemoteProcessAlive && now - voiceSound >= 45000 ? CaptureAlert.RemoteQuiet : CaptureAlert.None;
        if (current is CaptureAlert.MicQuiet or CaptureAlert.RemoteQuiet && now - transition >= 5000)
        {
            if (current == CaptureAlert.MicQuiet) quietMicShown = true; else quietRemoteShown = true;
            if (current == alert) alert = CaptureAlert.None;
        }
        if (alert == current) { pending = current; return current; }
        if (alert < current && pending != alert) { pending = alert; return current; }
        transition = now;
        return current = pending = alert;
    }
}
