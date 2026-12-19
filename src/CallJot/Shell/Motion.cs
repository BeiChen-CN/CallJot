using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace CallJot.Shell;

internal sealed class Motion
{
    private Storyboard? transition;
    private static TimeSpan Duration(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds * 100 / Appearance.Current.MotionSpeed);
    private static float Amount(double distance) => (float)(distance * Appearance.Current.MotionIntensity / 100);
    private FrameworkElement? leaving;
    private FrameworkElement? arriving;

    private static void Animate(Storyboard story, DependencyObject target, string property, double from,
        double to, int milliseconds, int delay = 0, EasingFunctionBase? easing = null)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = Duration(milliseconds),
            BeginTime = Duration(delay), EasingFunction = easing
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        story.Children.Add(animation);
    }

    // Motion Prompt #1-001 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#049
    // The prompt is a standalone window. Keep the desktop unobscured and the caption stationary.
    internal static Storyboard Modal(FrameworkElement body, ScaleTransform zoom, bool entering)
    {
        var story = new Storyboard();
        var ease = new CubicEase { EasingMode = entering ? EasingMode.EaseOut : EasingMode.EaseInOut };
        int duration = entering ? 320 : 280;
        double from = entering ? 1 - Amount(.1) : zoom.ScaleX;
        double to = entering ? 1 : 1 - Amount(.1);
        Animate(story, body, "Opacity", entering ? 0 : body.Opacity, entering ? 1 : 0, duration, easing: ease);
        Animate(story, zoom, "ScaleX", from, to, duration, easing: ease);
        Animate(story, zoom, "ScaleY", from, to, duration, easing: ease);
        return story;
    }

    // Motion Prompt #1-023 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#061
    internal static void SelectChip(Button button, bool selected, bool animate)
    {
        var content = (Grid)button.Content;
        var check = content.Children[0];
        var label = content.Children[1];
        double target = selected ? 18 : 0;
        bool changed = button.Width != 56 + target;
        if (!changed) return;
        button.Width = 56 + target;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected ? "已选择" : "");
        button.Background = DesktopWindow.Brush(selected ? "Mint" : "PanelFill");
        button.BorderBrush = DesktopWindow.Brush(selected ? "Accent" : "Line");
        button.Foreground = DesktopWindow.Brush(selected ? "Accent" : "Subtle");
        var move = new TranslateTransform { X = target };
        label.RenderTransform = move;
        check.Opacity = selected ? 1 : 0;
        if (!animate || !Appearance.Animations) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var story = new Storyboard { FillBehavior = FillBehavior.Stop };
        Animate(story, check, "Opacity", selected ? 0 : 1, check.Opacity, 150, easing: ease);
        Animate(story, move, "X", 18 - target, target, 150, easing: ease);
        var width = new DoubleAnimation { From = 74 - target, To = button.Width, Duration = Duration(150),
            EnableDependentAnimation = true, EasingFunction = ease };
        Storyboard.SetTarget(width, button);
        Storyboard.SetTargetProperty(width, "Width");
        story.Children.Add(width);
        story.Begin();
    }

    // Motion Prompt #1-158 · MIT License (c) 2026 Hannah · https://kittenjam-motion-library.vercel.app/
    internal static async void CopySuccess(Button button)
    {
        var original = button.Content;
        if (original is Grid { Tag: "CopyFeedback" }) return;
        var feedback = new Grid { Tag = "CopyFeedback", MinWidth = Math.Max(62, button.ActualWidth - 24), ColumnSpacing = 6 };
        feedback.ColumnDefinitions.Add(new() { Width = new GridLength(18) });
        feedback.ColumnDefinitions.Add(new());
        var text = new TextBlock { Text = "已复制" };
        var icon = new FontIcon { Glyph = "\uE8C8", FontSize = 15 };
        var check = new FontIcon { Glyph = "\uE73E", FontSize = 15 };
        Grid.SetColumn(text, 1);
        feedback.Children.Add(text);
        feedback.Children.Add(icon);
        feedback.Children.Add(check);
        button.Content = feedback;
        bool animate = Appearance.Animations;
        if (animate)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(feedback).Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new(.3f, 1.5f), new(.5f, 1));
            void Transform(UIElement item, float start, float end, float angle, float move, Vector3 center)
            {
                var visual = ElementCompositionPreview.GetElementVisual(item);
                visual.CenterPoint = center;
                var duration = Duration(1850);
                var scale = compositor.CreateVector3KeyFrameAnimation();
                scale.Duration = duration;
                scale.InsertKeyFrame(0, new(start, start, 1));
                scale.InsertKeyFrame(350f / 1850, new(end, end, 1), ease);
                scale.InsertKeyFrame(1500f / 1850, new(end, end, 1));
                scale.InsertKeyFrame(1, new(start, start, 1), ease);
                visual.StartAnimation("Scale", scale);
                if (angle != 0 || move != 0)
                {
                    var amount = compositor.CreateScalarKeyFrameAnimation();
                    amount.Duration = duration;
                    amount.InsertKeyFrame(0, move);
                    amount.InsertKeyFrame(350f / 1850, angle, ease);
                    amount.InsertKeyFrame(1500f / 1850, angle);
                    amount.InsertKeyFrame(1, move, ease);
                    ElementCompositionPreview.SetIsTranslationEnabled(item, true);
                    visual.StartAnimation(angle != 0 ? "RotationAngleInDegrees" : "Translation.Y", amount);
                }
            }
            Transform(icon, 1, 0, 90, 0, new(9, 9, 0));
            Transform(check, 0, 1, 0, 0, new(9, 9, 0));
            Transform(text, .8f, 1, 0, 6, new(21, 10, 0));
        }
        else icon.Visibility = Visibility.Collapsed;
        await Task.Delay(animate ? Duration(1850) : TimeSpan.FromMilliseconds(1500));
        if (ReferenceEquals(button.Content, feedback)) button.Content = original;
    }

    // Motion Prompt #1-110 · MIT License (c) 2026 Hannah · https://kittenjam-motion-library.vercel.app/
    internal static void TraceBorder(Button button, Grid outline)
    {
        var edges = new ScaleTransform[4];
        for (int i = 0; i < edges.Length; i++)
        {
            var edge = outline.Children[i];
            edge.RenderTransformOrigin = i < 2 ? new(0, 0) : new(1, 1);
            edge.RenderTransform = edges[i] = new ScaleTransform { ScaleX = i % 2, ScaleY = 1 - i % 2 };
        }
        Storyboard? running = null;
        void Trace(bool draw)
        {
            double progress = edges[0].ScaleX + edges[1].ScaleY + edges[2].ScaleX + edges[3].ScaleY;
            running?.Stop();
            var story = running = new Storyboard { FillBehavior = FillBehavior.Stop };
            for (int i = 0; i < edges.Length; i++)
            {
                bool horizontal = i % 2 == 0;
                double initial = Math.Clamp(progress - i, 0, 1);
                double target = draw ? 1 : 0;
                if (horizontal) edges[i].ScaleX = target; else edges[i].ScaleY = target;
                if (!Appearance.Animations || initial == target) continue;
                int delay = (int)(180 * Math.Max(0, draw ? i - progress : progress - i - 1));
                var animation = new DoubleAnimationUsingKeyFrames();
                animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = initial });
                if (delay > 0) animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = Duration(delay), Value = initial });
                animation.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = Duration(delay + 180 * Math.Abs(initial - target)), Value = target });
                Storyboard.SetTarget(animation, edges[i]);
                Storyboard.SetTargetProperty(animation, horizontal ? "ScaleX" : "ScaleY");
                story.Children.Add(animation);
            }
            if (draw) button.Foreground = DesktopWindow.Brush("Accent");
            else button.ClearValue(Control.ForegroundProperty);
            if (story.Children.Count > 0) story.Begin();
        }
        button.PointerEntered += (_, _) => Trace(true);
        button.PointerExited += (_, _) => Trace(false);
        button.PointerCanceled += (_, _) => Trace(false);
    }

    internal static void Spin(FontIcon icon)
    {
        if (!Appearance.Animations) return;
        var visual = ElementCompositionPreview.GetElementVisual(icon);
        visual.CenterPoint = new((float)icon.ActualWidth / 2, (float)icon.ActualHeight / 2, 0);
        var rotation = visual.Compositor.CreateScalarKeyFrameAnimation();
        rotation.Duration = Duration(480);
        rotation.InsertKeyFrame(0, 0);
        rotation.InsertKeyFrame(1, 360, visual.Compositor.CreateCubicBezierEasingFunction(new(.18f, .7f), new(.25f, 1)));
        visual.StartAnimation("RotationAngleInDegrees", rotation);
    }

    // Motion Prompt #1-060 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#074
    internal static void EnterCard(UIElement card, int delay)
    {
        if (!Appearance.Animations) return;
        var move = new TranslateTransform();
        card.RenderTransform = move;
        var story = new Storyboard { FillBehavior = FillBehavior.Stop };
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        void Property(DependencyObject target, string property, int from, int to)
        {
            var animation = new DoubleAnimationUsingKeyFrames();
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
            if (delay > 0) animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = Duration(delay), Value = from });
            animation.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = Duration(700 + delay), Value = to, EasingFunction = ease });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            story.Children.Add(animation);
        }
        Property(card, "Opacity", 0, 1);
        Property(move, "Y", (int)Amount(28), 0);
        story.Begin();
    }

    internal static void Reveal(UIElement element, int delay = 0, double offset = 10)
    {
        if (!Appearance.Animations) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(.15f, .8f), new(.25f, 1));
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = Duration(215);
        fade.DelayTime = Duration(delay);
        fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1, ease);
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.DelayBehavior = fade.DelayBehavior;
        slide.DelayTime = fade.DelayTime;
        slide.Duration = Duration(280);
        slide.InsertKeyFrame(0, new(0, Amount(offset), 0));
        slide.InsertKeyFrame(1, Vector3.Zero, ease);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        visual.StartAnimation("Translation", slide);
        visual.StartAnimation("Opacity", fade);
    }

    internal static void Pulse(UIElement element, bool active)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = 0;
        if (!active || !Appearance.Animations) return;
        var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        pulse.Duration = Duration(1600);
        pulse.IterationBehavior = AnimationIterationBehavior.Forever;
        pulse.InsertKeyFrame(0, .06f);
        pulse.InsertKeyFrame(.45f, .42f);
        pulse.InsertKeyFrame(1, .06f);
        visual.StartAnimation("Opacity", pulse);
    }

    // Motion Prompt #1-019 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#057
    // NavigationView owns the selected item indicator. Only transition the content here.
    internal void Navigate(FrameworkElement from, FrameworkElement to)
    {
        Finish();
        leaving = from;
        to.Visibility = Visibility.Visible;
        if (!Appearance.Animations) { Finish(); return; }
        from.IsHitTestVisible = false;
        var outgoing = new TranslateTransform();
        var incoming = new TranslateTransform { Y = Amount(8) };
        from.RenderTransform = outgoing;
        to.RenderTransform = incoming;
        to.Opacity = 0;
        var story = transition = new Storyboard();
        Animate(story, from, "Opacity", 1, 0, 200);
        Animate(story, outgoing, "Y", 0, Amount(8), 200);
        Animate(story, to, "Opacity", 0, 1, 200, 100);
        Animate(story, incoming, "Y", Amount(8), 0, 200, 100);
        story.Completed += (_, _) => { if (transition == story) Finish(); };
        arriving = to;
        story.Begin();
    }

    private void Finish()
    {
        transition?.Stop();
        transition = null;
        if (leaving != null)
        {
            leaving.Visibility = Visibility.Collapsed;
            leaving.IsHitTestVisible = true;
            leaving.RenderTransform = null;
            leaving = null;
        }
        if (arriving != null)
        {
            arriving.Opacity = 1;
            arriving.RenderTransform = null;
            arriving = null;
        }
    }

    // Motion Prompt #1-022 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#060
    internal static void Slide(TranslateTransform position, int x, bool animate)
    {
        var start = position.X;
        position.X = x;
        if (!animate || !Appearance.Animations || start == x) return;
        var story = new Storyboard { FillBehavior = FillBehavior.Stop };
        Animate(story, position, "X", start, x, 250, easing: new CubicEase { EasingMode = EasingMode.EaseInOut });
        story.Begin();
    }

    // Motion Prompt #1-105 · MIT License (c) 2026 Emil Kowalski · https://github.com/emilkowalski/skills
    internal static void Press(Button button)
    {
        var scale = new ScaleTransform();
        button.RenderTransformOrigin = new(.5, .5);
        button.RenderTransform = scale;
        var shadow = button.Content is Border chip ? Shadow(chip, 14, 6) : null;
        button.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, (_, _) =>
        {
            if (!Appearance.Animations) return;
            bool down = button.IsPressed;
            int duration = down ? 100 : 250;
            double target = down ? 1 - Amount(.03) : 1;
            var story = new Storyboard { FillBehavior = FillBehavior.Stop };
            var start = scale.ScaleX;
            scale.ScaleX = scale.ScaleY = target;
            Animate(story, scale, "ScaleX", start, target, duration, easing: new CubicEase { EasingMode = EasingMode.EaseOut });
            Animate(story, scale, "ScaleY", start, target, duration, easing: new CubicEase { EasingMode = EasingMode.EaseOut });
            story.Begin();
            if (shadow == null) return;
            var compositor = shadow.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new(1f / 3, 1), new(2f / 3, 1));
            var blur = compositor.CreateScalarKeyFrameAnimation();
            blur.Duration = Duration(duration);
            blur.InsertKeyFrame(1, down ? 4 : 14, ease);
            shadow.StartAnimation("BlurRadius", blur);
            var offset = compositor.CreateVector3KeyFrameAnimation();
            offset.Duration = blur.Duration;
            offset.InsertKeyFrame(1, new Vector3(0, down ? 2 : 6, 0), ease);
            shadow.StartAnimation("Offset", offset);
        });
    }

    // Motion Prompt #1-115 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#081
    internal static void Lift(Button button, FrameworkElement content, Border shadowHost)
    {
        var move = new TranslateTransform();
        content.RenderTransform = move;
        var shadow = Shadow(shadowHost, 6, 2);
        shadow.Opacity = .08f;
        void Hover(bool raised)
        {
            if (!Appearance.Animations) raised = false;
            var start = move.Y;
            move.Y = raised ? -10 : 0;
            var story = new Storyboard { FillBehavior = FillBehavior.Stop };
            Animate(story, move, "Y", start, move.Y, 300, easing: new CubicEase { EasingMode = EasingMode.EaseOut });
            story.Begin();
            var c = shadow.Compositor;
            var ease = c.CreateCubicBezierEasingFunction(new(1f / 3, 1), new(2f / 3, 1));
            var duration = Duration(300);
            void Scalar(string property, float value)
            {
                var animation = c.CreateScalarKeyFrameAnimation();
                animation.Duration = duration;
                animation.InsertKeyFrame(1, value, ease);
                shadow.StartAnimation(property, animation);
            }
            Scalar("BlurRadius", raised ? 22 : 6);
            Scalar("Opacity", raised ? .22f : .08f);
            var offset = c.CreateVector3KeyFrameAnimation();
            offset.Duration = duration;
            offset.InsertKeyFrame(1, new(0, raised ? 12 : 2, 0), ease);
            shadow.StartAnimation("Offset", offset);
        }
        button.PointerEntered += (_, _) => Hover(true);
        button.PointerExited += (_, _) => Hover(false);
        button.PointerCanceled += (_, _) => Hover(false);
    }

    // Motion Prompt #1-195 · MIT License (c) 2026 Hannah · https://kittenjam-motion-library.vercel.app/
    // Only animate the cards. Keep actual totals readable, even when filtering mid-transition.
    internal static void RevealStats(Grid row)
    {
        if (!Appearance.Animations) return;
        var story = new Storyboard { FillBehavior = FillBehavior.Stop };
        for (int i = 0; i < row.Children.Count; i++)
        {
            var card = row.Children[i];
            var move = new TranslateTransform();
            card.RenderTransform = move;
            int delay = 120 * i;
            void Reveal(DependencyObject target, string property, double start, double end)
            {
                var animation = new DoubleAnimationUsingKeyFrames();
                Storyboard.SetTarget(animation, target);
                Storyboard.SetTargetProperty(animation, property);
                animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = start });
                if (delay > 0) animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = Duration(delay), Value = start });
                animation.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = Duration(delay + 600), Value = end,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                story.Children.Add(animation);
            }
            Reveal(card, "Opacity", 0, 1);
            Reveal(move, "Y", (int)Amount(30), 0);
        }
        story.Begin();
    }

    internal static DropShadow Shadow(Border element, float blur, float offset)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;
        var visual = compositor.CreateSpriteVisual();
        visual.RelativeSizeAdjustment = Vector2.One;
        var shadow = compositor.CreateDropShadow();
        shadow.Opacity = .15f;
        shadow.BlurRadius = blur;
        shadow.Offset = new(0, offset, 0);
        visual.Shadow = shadow;
        ElementCompositionPreview.SetElementChildVisual(element, visual);
        return shadow;
    }

    internal static void Pop(UIElement element)
    {
        if (!Appearance.Animations) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new((float)Math.Max(1, element is FrameworkElement fe ? fe.ActualWidth / 2 : 12),
            (float)Math.Max(1, element is FrameworkElement fe2 ? fe2.ActualHeight / 2 : 12), 0);
        var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
        anim.Duration = Duration(280);
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.2f, 1.5f), new(.4f, 1f));
        anim.InsertKeyFrame(0, new(1f, 1f, 1f));
        anim.InsertKeyFrame(.45f, new(1f + Amount(.24), 1f + Amount(.24), 1f), ease);
        anim.InsertKeyFrame(1, new(1f, 1f, 1f), ease);
        visual.StartAnimation("Scale", anim);
    }

    internal static void RollNumber(FrameworkElement element)
    {
        if (!Appearance.Animations) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.1f, .9f), new(.2f, 1f));
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = Duration(220);
        fade.InsertKeyFrame(0, .4f);
        fade.InsertKeyFrame(1, 1f, ease);
        var rise = visual.Compositor.CreateScalarKeyFrameAnimation();
        rise.Duration = Duration(220);
        rise.InsertKeyFrame(0, Amount(7));
        rise.InsertKeyFrame(1, 0f, ease);
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation.Y", rise);
    }

    internal static void StaggerIn(ItemsControl? list)
    {
        if (list == null || !Appearance.Animations) return;
        var panel = list.ItemsPanelRoot;
        if (panel == null) return;
        int limit = Math.Min(8, panel.Children.Count);
        for (int i = 0; i < limit; i++)
        {
            if (panel.Children[i] is not FrameworkElement item) continue;
            var visual = ElementCompositionPreview.GetElementVisual(item);
            ElementCompositionPreview.SetIsTranslationEnabled(item, true);
            var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.1f, .9f), new(.2f, 1f));
            var delay = Duration(i * 26);
            var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = Duration(210);
            fade.DelayTime = delay;
            fade.InsertKeyFrame(0, 0f);
            fade.InsertKeyFrame(1, 1f, ease);
            var slide = visual.Compositor.CreateScalarKeyFrameAnimation();
            slide.Duration = Duration(210);
            slide.DelayTime = delay;
            slide.InsertKeyFrame(0, Amount(10));
            slide.InsertKeyFrame(1, 0f, ease);
            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Translation.Y", slide);
        }
    }

    internal static void Breathe(UIElement element, bool active)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (!active || !Appearance.Animations)
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
            return;
        }
        var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
        anim.Duration = Duration(2200);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        anim.InsertKeyFrame(0, 1f);
        anim.InsertKeyFrame(.5f, .38f);
        anim.InsertKeyFrame(1, 1f);
        visual.StartAnimation("Opacity", anim);
    }

    internal static void Toast(FrameworkElement banner)
    {
        if (!Appearance.Animations) return;
        var visual = ElementCompositionPreview.GetElementVisual(banner);
        ElementCompositionPreview.SetIsTranslationEnabled(banner, true);
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.2f, 1.15f), new(.35f, 1f));
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = Duration(240);
        fade.InsertKeyFrame(0, 0f);
        fade.InsertKeyFrame(1, 1f, ease);
        var slide = visual.Compositor.CreateScalarKeyFrameAnimation();
        slide.Duration = Duration(240);
        slide.InsertKeyFrame(0, -Amount(14));
        slide.InsertKeyFrame(1, 0f, ease);
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation.Y", slide);
    }
}
