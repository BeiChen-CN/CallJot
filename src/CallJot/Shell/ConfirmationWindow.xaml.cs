using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using CallJot.Recording;
using Windows.System;

namespace CallJot.Shell;

public sealed partial class ConfirmationWindow : Window
{
    private readonly Action<bool, bool, string>? answer;
    private bool answered, closed;
    private Storyboard? transition;
    internal long Request { get; }

    internal ConfirmationWindow() : this(null, false, null) { }

    internal ConfirmationWindow(RecordingStatus? call, bool multiple, Action<bool, bool, string>? answer)
    {
        InitializeComponent();
        this.answer = answer;
        Request = call?.Request ?? 0;
        if (call == null)
        {
            Title = "录制确认预览";
            Caption.Text = "通话录制预览";
            CallState.Text = "预览 · 不会录制";
            CallIcon.Glyph = "\uE890";
        }
        else
        {
            if (multiple) Caption.Text = $"通话录制 · 进程 {call.Id.RootProcessId}";
            Contact.Text = call.Details?.Contact ?? "";
            if (call.Details?.IsVideo == true)
            {
                CallIcon.Glyph = "\uE714";
                CallState.Text = "视频通话已接通";
                Question.Text = "选择录制方式";
            }
            if (call.Details == null || call.Details.Window == 0) Choices.Visibility = Visibility.Collapsed;
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Header);
        DesktopWindow.Center(this, 486, 402, true);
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
            answer?.Invoke(false, false, "");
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

    private void VideoChanged(object sender, RoutedEventArgs args)
    {
        bool video = WithVideo.IsChecked == true;
        Sources.Text = video ? "录制微信通话窗口、微信声音和麦克风" : "录制微信声音和麦克风";
        AcceptLabel.Text = video ? "确认录视频" : "确认录音";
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
