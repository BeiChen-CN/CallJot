using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using CallJot.Recording;
using CallJot.Detection;
using CallJot.Settings;
using Windows.System;

namespace CallJot.Shell;

public sealed partial class ConfirmationWindow : Window
{
    private readonly Action<bool, bool, string>? answer;
    private readonly bool english;
    private readonly RecordingOptions options;
    private readonly string windowLabel;
    private readonly bool preview;
    private bool answered, closed;
    private Storyboard? transition;
    internal long Request { get; }

    internal ConfirmationWindow(RecordingStatus? call, bool multiple, Action<bool, bool, string>? answer,
        AppSettings settings, string microphoneLabel)
    {
        InitializeComponent();
        english = settings.English;
        preview = call == null;
        this.answer = preview ? null : answer;
        Request = call?.Request ?? 0;
        var profile = call == null ? null : ContactProfile.Resolve(settings, call.Id, call.Details);
        options = profile?.Options(settings.Recording) ?? settings.Recording;
        Microphone.Text = microphoneLabel;
        DirectoryPath.Text = profile?.Folder is { Length: > 0 } folder ? folder : settings.OutputDirectory;
        bool noContact = call?.Id.Source is CallSource.DingTalk or CallSource.Discord or CallSource.Teams;
        if (noContact) Contact.Visibility = ContactLabel.Visibility = Visibility.Collapsed;
        Processing.Text = (noContact ? "识别时不读取联系人姓名。" : options.Template.Contains("{联系人}", StringComparison.Ordinal)
            ? "联系人会写入文件名和本机资料库。" : "联系人会记入本机资料库。") +
            (settings.ActiveAi.AutoTranscribe ? "已启用录制后自动本地转写，不会自动上传。" : "转写和摘要需手动发起，不会自动上传到远程服务。");
        if (call == null)
        {
            Title = Caption.Text = "录制确认预览";
            CallState.Text = "预览 · 不会录制";
            Question.Text = "查看录制范围";
            CallIcon.Glyph = "\uE890";
            ApplicationAudio.Text = "微信（Weixin.exe）及子进程，可能含提示音";
            windowLabel = "示例窗口";
            Decline.Content = "关闭预览";
            Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(Decline, "关闭预览 (Esc)");
        }
        else
        {
            if (multiple) Caption.Text = $"通话录制 · 进程 {call.Id.RootProcessId}";
            string app = call.Id.Source.Label();
            ApplicationAudio.Text = $"{app}（{call.Id.Source.Image()}，PID {call.Id.RootProcessId}）及子进程，可能含提示音";
            CallState.Text = $"{app}通话已接通";
            if (call is { Active: true, Stale: false, State: RecordingState.AwaitingConfirmation,
                Details: { Window: not 0, WindowPid: > 0 } details })
            {
                windowLabel = $"0x{details.Window:X}（PID {details.WindowPid}）";
                if (!noContact)
                {
                    Contact.Text = details.Contact ?? "";
                    if (details.IsSuggested)
                    {
                        Recall.Text = english
                            ? "Suggested name from call window (account unverified — please check)."
                            : "建议昵称（未核验账号，请核对后再录制；不会自动匹配历史承诺或忽略规则）。";
                        Recall.Visibility = Visibility.Visible;
                    }
                }
                Choices.Visibility = details.IsVideo ? Visibility.Visible : Visibility.Collapsed;
                if (details.IsVideo)
                {
                    CallIcon.Glyph = "\uE714";
                    CallState.Text = $"{app}视频通话已接通";
                    Question.Text = "选择录制方式";
                }
            }
            else
            {
                windowLabel = "无法确认";
                CallState.Text = "通话状态已失效";
                Question.Text = "请恢复通话窗口";
                Choices.Visibility = Visibility.Collapsed;
                Accept.IsEnabled = false;
            }
        }
        Contact.TextChanging += (_, _) =>
        {
            Recall.Visibility = Visibility.Collapsed;
            Recall.Text = "";
        };
        UpdateScope();

        if (english)
        {
            Root.Language = "en-US";
            Title = Caption.Text = preview ? "Recording preview" : "Record a call";
            string app = (call?.Id.Source ?? CallSource.Weixin).DisplayName(true);
            bool video = call?.Details?.IsVideo == true;
            CallState.Text = preview ? "Preview only" : !Accept.IsEnabled ? "Call unavailable" : video ? $"{app} video call connected" : $"{app} call connected";
            Question.Text = preview ? "Recording scope" : !Accept.IsEnabled ? "Restore the call window" : video ? "Choose what to record" : "Record this call?";
            if (preview || !Accept.IsEnabled) windowLabel = preview ? "Example window" : "Unconfirmed";
            ApplicationAudio.Text = (preview ? "WeChat" : $"{app} (PID {call!.Id.RootProcessId})") + " and child processes, including alerts";
            if (settings.MicrophoneDeviceId == null) Microphone.Text = "Default input";
            Processing.Text = (noContact ? "Call detection skips contact names. " : options.Template.Contains("{联系人}", StringComparison.Ordinal)
                ? "Name saved in filename and library. " : "Name saved in library. ") +
                (settings.ActiveAi.AutoTranscribe ? "Automatic local transcription. " : "Manual transcription. ") + "No automatic uploads.";
            Contact.PlaceholderText = "Unknown contact";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Contact, "Contact");
            AudioOnly.Content = "Audio only";
            WithVideo.Content = "Video and audio";
            Decline.Content = preview ? "Close preview" : "Don’t record";
            Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(Decline, Decline.Content + " (Esc)");
            ContactLabel.Text = "Contact";
            AudioLabel.Text = "App audio";
            WindowLabel.Text = "Window";
            MicLabel.Text = "Microphone";
            ModeLabel.Text = "Format";
            FolderLabel.Text = "Folder";
            ProcessLabel.Text = "Processing";
            ConsentNote.Text = "Get everyone’s consent first. Your microphone may pick up background sounds.";
            UpdateScope();
        }
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Header);
        DesktopWindow.Center(this, 556, 606, true);
        RefreshArt();
        Appearance.Changed += RefreshArt;
        Motion.Press(Decline);
        Motion.Press(Accept);
        Body.Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            closed = true;
            Appearance.Changed -= RefreshArt;
            transition?.Stop();
            if (answered) return;
            answered = true;
            this.answer?.Invoke(false, false, "");
        };
    }

    private void RefreshArt()
    {
        Appearance.ShowArtwork(Art, Appearance.CurrentScene);
        var tone = ((Microsoft.UI.Xaml.Media.LinearGradientBrush)DesktopWindow.Brush("StudioFill")).GradientStops[0].Color;
        TextShade.Color = tone;
        tone.A = 0;
        TextFade.Color = tone;
        MinimalIcon.Visibility = Art.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Body.Loaded -= OnLoaded;
        if (closed || answered) return;
        Decline.Focus(FocusState.Programmatic);
        if (!Appearance.Animations) return;
        transition = Motion.Modal(Body, Zoom, true);
        transition.Begin();
        var art = ElementCompositionPreview.GetElementVisual(Illustration);
        art.CenterPoint = new(232, 56, 0);
        var settle = art.Compositor.CreateVector3KeyFrameAnimation();
        settle.Duration = TimeSpan.FromMilliseconds(480);
        settle.InsertKeyFrame(0, new(.88f, .88f, 1));
        settle.InsertKeyFrame(1, System.Numerics.Vector3.One,
            art.Compositor.CreateCubicBezierEasingFunction(new(.22f, 1.4f), new(.48f, 1)));
        art.StartAnimation("Scale", settle);
        Motion.Reveal(CallBadge, 35, 6);
        Motion.Reveal(Question, 65, 8);
        Motion.Reveal(Scope, 95, 8);
        Motion.Reveal(Actions, 120, 8);
    }

    private void HandleKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape) return;
        args.Handled = true;
        Decide(false);
    }

    private void VideoChanged(object sender, RoutedEventArgs args) => UpdateScope();

    internal void ShowRecall(string expectedName, string[] tasks)
    {
        if (closed || answered || Contact.Text != expectedName) return;
        Recall.Text = (english ? "Open tasks\n" : "未决事项\n") + string.Join("\n", tasks);
        Recall.Visibility = Visibility.Visible;
    }

    private void UpdateScope()
    {
        bool video = WithVideo.IsChecked == true;
        WindowScope.Text = windowLabel + (video ? " · 仅录此窗口画面" : " · 不录画面");
        string format = video ? options.Video.ToString() : options.Audio.ToString();
        OutputMode.Text = format.ToUpperInvariant() + (options.SplitChannels
            ? " · 分轨，左声道对方，右声道麦克风" : " · 通话声音与麦克风混音");
        AcceptLabel.Text = preview ? "模拟确认" : video ? "确认录视频" : "确认录音";
        if (english)
        {
            WindowScope.Text = windowLabel + (video ? " · This window only" : " · No video");
            OutputMode.Text = format.ToUpperInvariant() + (options.SplitChannels ? " · Left: call, right: microphone" : " · Mixed call and microphone");
            AcceptLabel.Text = preview ? "Simulate" : video ? "Record video" : "Record audio";
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Accept, AcceptLabel.Text);
    }

    private void AcceptClick(object sender, RoutedEventArgs args) => Decide(true);
    private void DeclineClick(object sender, RoutedEventArgs args) => Decide(false);

    private void Decide(bool accept)
    {
        if (answered || closed) return;
        answered = true;
        // Start or decline immediately. Visual feedback never gates the recorder.
        answer?.Invoke(accept, WithVideo.IsChecked == true, Contact.Text.Trim());
        if (closed) return;
        if (!Appearance.Animations) { Close(); return; }
        Body.IsHitTestVisible = false;
        var exit = Motion.Modal(Body, Zoom, false);
        transition?.Stop();
        transition = exit;
        exit.Completed += (_, _) => { if (!closed) Close(); };
        exit.Begin();
    }

    internal void Dismiss(bool immediately = true)
    {
        if (closed || (answered && !immediately)) return;
        answered = true;
        Close();
    }
}
