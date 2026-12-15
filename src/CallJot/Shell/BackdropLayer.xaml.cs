using System.Runtime.InteropServices;
using CallJot.Settings;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using static CallJot.Shell.Appearance;

namespace CallJot.Shell;

public sealed partial class BackdropLayer : Microsoft.UI.Xaml.Controls.UserControl
{
    public BackdropLayer()
    {
        InitializeComponent();
        ImageLayer.Fill = Picture;
    }

    internal void Refresh()
    {
        bool custom = Photo != null;
        bool scene = !custom && !SeeThrough && CurrentScene.Art != null;
        if (HighContrast || !(custom || scene || SeeThrough))
        {
            Picture.ImageSource = null;
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        ImageLayer.Visibility = custom || scene ? Visibility.Visible : Visibility.Collapsed;
        if (custom)
        {
            Picture.ImageSource = Photo;
            Picture.Stretch = Current.BackgroundFit switch
            {
                BackgroundFit.Contain => Stretch.Uniform,
                BackgroundFit.Stretch => Stretch.Fill,
                _ => Stretch.UniformToFill
            };
            Picture.AlignmentX = AlignmentX.Center;
            Picture.Opacity = Current.BackgroundOpacity / 100d;
        }
        else if (scene)
        {
            Picture.ImageSource = ArtworkSource(Picture.ImageSource, CurrentScene);
            Picture.Stretch = Stretch.UniformToFill;
            Picture.AlignmentX = AlignmentX.Right;
            Picture.Opacity = Current.Style == VisualStyle.Classic ? .16 : Dark ? .30 : .24;
        }
        else Picture.ImageSource = null;

        // Tint the navigation and title areas. Leave the far edge clear for the transparent material.
        bool contrast = custom || SeeThrough;
        HeaderShade.Visibility = contrast ? Visibility.Visible : Visibility.Collapsed;
        var color = Dark ? CurrentScene.Dark : CurrentScene.Light;
        Header.Color = Rgb(color, 184);
        Fade.Color = Rgb(color, 0);
        Leading.Color = Rgb(color, contrast ? (byte)206 : (byte)84);
        Middle.Color = Rgb(color, contrast ? (byte)140 : (byte)16);
        Trailing.Color = Rgb(color, custom ? (byte)76 : (byte)0);
    }
}

// SystemBackdrop uses Windows.UI.Composition, independently of WinUI's XAML compositor.
// Only the main HWND opts into DWM alpha. Text and controls keep their own opacity and hit testing.
internal sealed partial class DesktopTransparency(nint hwnd, Action unavailable) : SystemBackdrop
{
    private Windows.UI.Composition.Compositor? compositor;
    private bool enabled;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        try
        {
            DispatcherQueue.EnsureSystemDispatcherQueue();
            compositor = new();
            target.SystemBackdrop = compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
            if (SetWindowSubclass(hwnd, Erase, 1, 0))
            {
                var options = new BlurBehind { Flags = 1, Enabled = 1 };
                enabled = DwmEnableBlurBehindWindow(hwnd, ref options) >= 0;
                InvalidateRect(hwnd, 0, true);
            }
        }
        catch (COMException) { unavailable(); return; }
        if (!enabled) unavailable();
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        RemoveWindowSubclass(hwnd, Erase, 1);
        if (enabled)
        {
            var options = new BlurBehind { Flags = 1 };
            DwmEnableBlurBehindWindow(hwnd, ref options);
            InvalidateRect(hwnd, 0, true);
            enabled = false;
        }
        var brush = target.SystemBackdrop;
        target.SystemBackdrop = null;
        brush?.Dispose();
        compositor?.Dispose();
        compositor = null;
        base.OnTargetDisconnected(target);
    }

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    private static readonly SubclassProc Erase = EraseBackground;

    private static nint EraseBackground(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        // WM_ERASEBKGND must clear the redirection bitmap to transparent black, including after resize.
        if (message == 0x0014 && GetClientRect(window, out var rect) &&
            PatBlt((nint)wParam, 0, 0, rect.Right, rect.Bottom, 0x00000042 /* BLACKNESS */)) return 1;
        return DefSubclassProc(window, message, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlurBehind { internal uint Flags; internal int Enabled; internal nint Region; internal int Transition; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { internal int Left, Top, Right, Bottom; }

    [DllImport("dwmapi")] private static extern int DwmEnableBlurBehindWindow(nint window, ref BlurBehind options);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint window, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(nint window, SubclassProc proc, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern bool InvalidateRect(nint window, nint rect, bool erase);
    [DllImport("gdi32")] private static extern bool PatBlt(nint dc, int x, int y, int width, int height, uint operation);
}
