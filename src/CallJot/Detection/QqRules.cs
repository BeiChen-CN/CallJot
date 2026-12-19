using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CallJot.Settings;

namespace CallJot.Detection;

internal sealed class QqRules
{
    private const string FileName = "qq.rules.json";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        MaxDepth = 5
    };

    internal sealed record Profile(
        string Name,
        string? MinVersion,
        string? MaxVersion,
        string[] WindowClasses,
        string[] CallTitles,
        string[] HangUpActions,
        string[] HangUpClasses,
        string[] MicrophoneActions,
        string[] VideoActions,
        string[] SwitchToVideoActions,
        string[] GroupActions,
        string[] GroupTexts,
        string[] InactiveActions,
        string[] InactiveTexts,
        string[] AvatarContainerClasses)
    {
        internal bool Matches(Version? version)
        {
            if (version == null) return true;
            if (MinVersion != null && (!Version.TryParse(MinVersion, out var min) || version < min)) return false;
            if (MaxVersion != null && (!Version.TryParse(MaxVersion, out var max) || version > max)) return false;
            return true;
        }

        private static bool ValidList(string[]? list, int min = 1, int max = 64) =>
            list != null && list.Length >= min && list.Length <= max &&
            list.All(v => !string.IsNullOrWhiteSpace(v) && v.Length <= 80 && !v.Any(char.IsControl));

        internal bool IsValid() =>
            !string.IsNullOrWhiteSpace(Name) && Name.Length <= 64 &&
            (MinVersion == null || Version.TryParse(MinVersion, out _)) &&
            (MaxVersion == null || Version.TryParse(MaxVersion, out _)) &&
            ValidList(WindowClasses) && ValidList(CallTitles) &&
            ValidList(HangUpActions) && ValidList(HangUpClasses, 0) &&
            ValidList(MicrophoneActions) && ValidList(VideoActions) &&
            ValidList(SwitchToVideoActions) && ValidList(GroupActions) &&
            ValidList(GroupTexts) && ValidList(InactiveActions) &&
            ValidList(InactiveTexts) && ValidList(AvatarContainerClasses, 0);
    }

    private sealed record RuleSet(int Version, Profile[] Profiles)
    {
        internal bool IsValid() => Version == 1 && Profiles is { Length: >= 1 and <= 16 } && Profiles.All(p => p != null && p.IsValid());
    }

    internal static readonly Profile DefaultProfile = new(
        "QQ NT 9.9+", "9.9.0.0", null,
        ["Chrome_WidgetWin_1"],
        ["语音通话", "视频通话", "音视频通话", "通话",
         "QQ语音通话", "QQ 语音通话", "QQ视频通话", "QQ 视频通话",
         "QQ音视频通话", "QQ 音视频通话", "QQ通话", "QQ 通话",
         "Voice Call", "Video Call", "QQ Call"],
        ["挂断", "结束通话", "退出通话", "End Call", "Leave Call", "Hang up"],
        ["hangup-icon"],
        ["静音", "取消静音", "关闭麦克风", "开启麦克风", "打开麦克风", "Mute", "Unmute"],
        ["关闭摄像头", "关闭视频", "切换到语音通话", "切换为语音通话", "切换到语音", "Turn Off Camera", "Switch to Voice"],
        ["开启视频", "开启摄像头", "切换到视频通话", "切换为视频通话", "切换到视频", "Turn On Camera", "Switch to Video"],
        ["成员列表", "查看成员", "群成员", "全员静音", "Members"],
        ["群通话", "群语音", "群视频", "群语音通话", "群视频通话", "多人通话", "Group Call"],
        ["接听", "拒绝", "拒接", "取消", "取消呼叫", "回拨", "重新拨打", "Accept", "Decline", "Cancel"],
        ["等待对方接听", "正在呼叫", "呼叫中", "连接中",
         "未接来电", "未接听", "无人接听", "已取消", "已拒绝", "对方已拒绝", "通话已结束", "通话结束"],
        ["avatar-container"]);

    internal static QqRules BuiltIn { get; } = new([DefaultProfile], "QQ 内置规则");
    private readonly Profile[] profiles;
    internal string Status { get; }

    private QqRules(Profile[] profiles, string status) => (this.profiles, Status) = (profiles, status);

    internal Profile Select(Version? version) =>
        profiles.FirstOrDefault(p => p.Matches(version)) ?? profiles[0];

    internal static Version? RunningVersion()
    {
        var processes = Process.GetProcessesByName("QQ");
        try
        {
            Version? version = null;
            foreach (var process in processes)
            {
                if (!Version.TryParse(process.MainModule?.FileVersionInfo.FileVersion, out var next) || version != null && next != version) return null;
                version = next;
            }
            return version;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static QqRules Load() =>
        Load(Path.Combine(AppContext.BaseDirectory, "Detection", FileName), Path.Combine(UserPaths.Data, FileName));

    internal static QqRules Load(string bundledPath, string userPath)
    {
        if (Read(userPath, out var userError) is { } user) return new(user.Profiles, "QQ 用户规则");
        var warning = userError == null ? "" : $"QQ 用户规则{userError}，";
        if (Read(bundledPath, out var error) is { } bundled) return new(bundled.Profiles, warning + "QQ 随附规则");
        return new([DefaultProfile], $"{warning}QQ 随附规则{error ?? "缺失"}，使用内置规则");
    }

    private static RuleSet? Read(string path, out string? error)
    {
        error = null;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length <= 32 * 1024 && JsonSerializer.Deserialize<RuleSet>(stream, Options) is { } set && set.IsValid())
                return set;
            error = "无效";
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException) { error = "无效"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = "无法读取"; }
        return null;
    }
}
