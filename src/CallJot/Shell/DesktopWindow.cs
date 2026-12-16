using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace CallJot.Shell;

internal static class DesktopWindow
{
    [DllImport("user32")] internal static extern uint GetDpiForWindow(nint hwnd);
    internal static void Center(Window window, int width, int height, bool prompt = false)
    {
        var app = window.AppWindow;
        Appearance.Attach(window);
        app.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "CallJot.ico"));
        var work = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96d;
        int w = Math.Min(work.Width, (int)Math.Round(width * scale));
        int h = Math.Min(work.Height, (int)Math.Round(height * scale));
        app.MoveAndResize(new(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));
        if (app.Presenter is OverlappedPresenter presenter && prompt)
        {
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
    }

    internal static void SetMinimumSize(Window window, int width, int height, Func<(int Width, int Height)>? dynamicSize = null)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        window.AppWindow.Changed += (app, e) =>
        {
            if (!e.DidSizeChange || app.Presenter.Kind != AppWindowPresenterKind.Overlapped ||
                app.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored }) return;
            var work = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Primary).WorkArea;
            double scale = GetDpiForWindow(hwnd) / 96d;
            var min = dynamicSize?.Invoke() ?? (width, height);
            int w = Math.Min(work.Width, (int)Math.Round(min.Item1 * scale));
            int h = Math.Min(work.Height, (int)Math.Round(min.Item2 * scale));
            if (app.Size.Width < w || app.Size.Height < h)
                app.Resize(new(Math.Max(w, app.Size.Width), Math.Max(h, app.Size.Height)));
        };
    }

    internal static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
}
