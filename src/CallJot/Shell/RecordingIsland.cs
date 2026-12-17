// Motion Prompt #1-238 · MIT License (c) 2026 Lorenzo Cabra · https://github.com/cabralorenzo/bencho
// Motion Prompt #1 068–077 · 087 · 091–095 · 097 · 124–135 · 140–142 · 149–158 · 160–161 · 165–166 · 176–196 · 231–259 · MIT License (c) 2026 Seokwoooo · https://lucianlabs.dev/uxui-prompt/
// Also: MIT License (c) 2026 Hannah · https://kittenjam-motion-library.vercel.app/ (#1 075–077 · 087 · 097 · 130–135 · 140–142 · 152–158 · 193–196)
// Also: MIT License (c) 2026 sadjjk · https://github.com/sadjjk/motion-prompt-zh (#1 165–166 · 176–178)
// Also: MIT License (c) 2026 Lorenzo Cabra · https://github.com/cabralorenzo/bencho (#1 231–253)
// Also: MIT License (c) 2026 holo-card-3d contributors · https://github.com/deepslit/holo-card-3d (#1 254–259)
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Imaging.Effects;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using CallJot.Settings;
using Forms = System.Windows.Forms;

namespace CallJot.Shell;

internal sealed class RecordingIsland : IDisposable
{
    private readonly IslandWindow window;
    private readonly Forms.Timer timer = new() { Interval = 15 };
    private readonly Forms.Timer edgeDelay = new() { Interval = 1500 };
    private bool tucked;
    private Surface? surface;
    private string? status;
    private string elapsed = "";
    private bool expanded;
    private long? started;
    private double progress, velocity, opacity;
    private double initialProgress, initialVelocity, initialOpacity;
    private long? fadeStarted;
    private double visibility, initialVisibility;
    private bool hiding;
    private bool reversing;
    private readonly Forms.Timer preview = new() { Interval = 1000 };
    private int previewSeconds, previewRemaining;
    private readonly Forms.Timer feedback = new() { Interval = 1400 };
    private bool canControl, paused, canResume;
    internal bool English
    {
        get;
        set
        {
            if (value == field) return;
            field = value;
            if (showingPreview) DrawPreview(paused);
            else if (status != null) Render();
        }
    }
    private string? notice;
    private string? warning;
    private float voice, mic;
    private float shownVoice, shownMic, feedbackProgress;
    private long lastFrame, feedbackStart;
    private IslandAction hovered;
    private bool tracking;
    private IslandSettings options = new();
    private Forms.Screen? display;
    private uint displayDpi;
    private bool designing, showingPreview, dragging;
    private Point? pressed;
    private PointF grab;
    private Point dragCursor;
    private IslandAction ripple;
    private PointF ripplePoint;
    private long rippleStart;
    internal event Action<IslandSettings>? Moved;
    internal event Action? ShowPanel;
    internal event Action? StopRequested;
    internal event Action? PauseRequested;
    internal event Action? MarkRequested;
    internal event Action? NoteRequested;
    internal event Action? SnapshotRequested;
    internal bool SnapshotEnabled { get; set; }
    internal bool Locked
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (value)
            {
                Caption = null;
                notice = null;
                feedback.Stop();
                if (showingPreview) { designing = false; EndPreview(); }
            }
            Render();
        }
    }
    internal string? Caption
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Render();
        }
    }
    internal event Action? CaptionRequested;

    internal RecordingIsland()
    {
        window = new IslandWindow(this);
        Appearance.Changed += RefreshColors;
        timer.Tick += (_, _) => Render();
        edgeDelay.Tick += (_, _) =>
        {
            edgeDelay.Stop();
            // A stationary pointer can already be over a newly shown or moved island.
            if (surface != null && !surface.Contains(Forms.Cursor.Position)) tucked = true;
            Render();
        };
        preview.Tick += (_, _) =>
        {
            if (!designing && !pressed.HasValue && --previewRemaining <= 0) { EndPreview(); return; }
            if (paused) return;
            previewSeconds++;
            DrawPreview(false);
        };
        feedback.Tick += (_, _) => { feedback.Stop(); notice = null; Render(); };
    }

    private void RefreshColors()
    {
        surface?.Dispose();
        surface = null;
        if (status != null) Render();
    }

    internal void Configure(IslandSettings value)
    {
        if (options == value) return;
        if (value.Monitor != options.Monitor) display = null;
        options = value;
        ResetEdge();
        if (status != null) Render();
    }

    internal void BeginDesign()
    {
        designing = true;
        if (status != null && !hiding) Render();
        else Preview();
    }

    internal void EndDesign()
    {
        designing = false;
        if (showingPreview) EndPreview();
        else Render();
    }

    private void EndPreview()
    {
        preview.Stop();
        if (!showingPreview) return;
        showingPreview = false;
        Update(null, "");
    }

    internal void Preview()
    {
        if (status != null && !hiding && !showingPreview) return;
        ShowPreview();
    }

    private void ShowPreview()
    {
        preview.Stop();
        showingPreview = true;
        previewSeconds = 0;
        previewRemaining = 6;
        DrawPreview(false);
        preview.Start();
    }

    private void DrawPreview(bool paused) => SetContent(English ? paused ? "Paused" : "Preview" : paused ? "预览暂停" : "预览",
        Storage.RecordingFile.FormatDuration(TimeSpan.FromSeconds(previewSeconds)), false, paused, true);

    internal void Levels(float remote, float local)
    {
        if (!canControl || paused || hiding) return;
        if (voice == remote && mic == local) return;
        voice = remote;
        mic = local;
        if (!tucked && !timer.Enabled) { lastFrame = Environment.TickCount64 - 16; Render(); }
    }

    internal void Feedback(string message)
    {
        notice = message;
        feedbackStart = Environment.TickCount64;
        feedback.Stop();
        feedback.Start();
        Render();
    }

    internal void Update(string? status, string elapsed, bool active = false, bool paused = false, bool canResume = true, string alert = "")
    {
        var next = alert.Length == 0 ? null : alert;
        if (warning != next) { warning = next; if (this.status != null) Render(); }
        if (status == null)
        {
            if (showingPreview) return;
            if (designing)
            {
                ShowPreview();
                return;
            }
            if (this.status == null || hiding) return;
            canControl = false;
            feedback.Stop();
            notice = null;
            hiding = true;
            BeginFade();
            Render();
            return;
        }
        if (showingPreview)
        {
            preview.Stop();
            showingPreview = false;
            pressed = null;
            dragging = false;
            if (GetCapture() == window.Handle) ReleaseCapture();
            expanded = false;
            started = null;
        }
        SetContent(status, elapsed, active, paused, canResume);
    }

    private void SetContent(string status, string elapsed, bool active, bool paused, bool canResume)
    {
        bool controlsChanged = this.paused != paused || this.canResume != canResume || canControl != active;
        if (!hiding && this.status == status && this.elapsed == elapsed && !controlsChanged) return;
        if (controlsChanged || hiding)
        {
            // A press that began under a different action must not invoke its replacement.
            if (!dragging && pressed.HasValue)
            {
                pressed = null;
                if (GetCapture() == window.Handle) ReleaseCapture();
            }
            voice = mic = shownVoice = shownMic = 0;
            notice = null;
            feedback.Stop();
        }
        canControl = active;
        this.paused = paused;
        this.canResume = canResume;
        bool show = this.status == null;
        this.status = status;
        this.elapsed = elapsed;
        if (show) window.Create();
        if (show || hiding)
        {
            hiding = false;
            BeginFade();
        }
        SetWindowTextW(window.Handle, $"{status} {elapsed}");
        Render();
        if (show) ShowWindow(window.Handle, 4);
    }

    private void BeginFade()
    {
        initialVisibility = visibility;
        fadeStarted = Stopwatch.GetTimestamp();
    }

    private void ResetEdge()
    {
        edgeDelay.Stop();
        tucked = false;
    }

    internal static bool CanAutoHide(IslandSettings settings, bool recording, bool warning,
        bool editing, bool interacting, bool showingText) => settings.AtEdge && settings.HideAtEdge &&
        recording && !warning && !editing && !interacting && !showingText;

    private void Hide()
    {
        timer.Stop();
        ResetEdge();
        status = null;
        started = fadeStarted = null;
        expanded = hiding = false;
        tracking = dragging = false;
        pressed = null;
        ripple = hovered = IslandAction.None;
        progress = velocity = opacity = visibility = 0;
        if (window.Handle != 0) window.DestroyHandle();
        surface?.Dispose();
        surface = null;
    }

    public void Dispose()
    {
        Appearance.Changed -= RefreshColors;
        preview.Dispose();
        feedback.Dispose();
        Hide();
        edgeDelay.Dispose();
        timer.Dispose();
    }

    private void Down()
    {
        if (hiding || surface == null) return;
        if (tucked) { ResetEdge(); Render(); return; }
        edgeDelay.Stop();
        pressed = Forms.Cursor.Position;
        grab = new((pressed.Value.X - surface.TopLeft.X) / (float)surface.Bubble.Width,
            (pressed.Value.Y - surface.TopLeft.Y) / (float)surface.Bubble.Height);
        dragging = false;
        SetCapture(window.Handle);
    }

    private void Move(Point client)
    {
        if (pressed is not Point down || surface == null) { Hover(client); return; }
        var cursor = Forms.Cursor.Position;
        if (!dragging && Math.Abs(cursor.X - down.X) + Math.Abs(cursor.Y - down.Y) < 5) return;
        dragging = true;
        dragCursor = cursor;
        Render();
    }

    private void Up(Point client)
    {
        if (!pressed.HasValue) return;
        bool moved = dragging;
        pressed = null;
        dragging = false;
        ReleaseCapture();
        if (showingPreview) previewRemaining = 6;
        if (moved)
        {
            Moved?.Invoke(options);
            if (options.HideAtEdge) Render();
        }
        else if (surface != null && surface.Contains(Point.Add(client, (Size)surface.Origin))) Click(client);
    }

    private void Click(Point point)
    {
        if (hiding || status == null) return;
        if (expanded && surface != null)
        {
            var action = surface.ActionAt(point);
            if (action != IslandAction.None)
            {
                if (started.HasValue || !CanInvoke(action)) return;
                if (Appearance.Animations)
                {
                    ripple = action;
                    ripplePoint = surface.LogicalPoint(point);
                    rippleStart = Environment.TickCount64;
                    timer.Start();
                }
                if (action == IslandAction.Panel) ShowPanel?.Invoke();
                else if (showingPreview)
                {
                    if (action == IslandAction.Stop) { if (designing) Toggle(); else EndPreview(); }
                    else if (action == IslandAction.Pause) DrawPreview(!paused);
                    else Feedback(English ? "Marked" : "标记预览");
                }
                else if (action == IslandAction.Stop) StopRequested?.Invoke();
                else if (action == IslandAction.Pause) PauseRequested?.Invoke();
                else if (action == IslandAction.Caption) CaptionRequested?.Invoke();
                else if (action == IslandAction.Note) NoteRequested?.Invoke();
                else if (action == IslandAction.Picture) SnapshotRequested?.Invoke();
                else MarkRequested?.Invoke();
                return;
            }
        }
        Toggle();
    }

    private enum IslandAction { None, Panel, Bookmark, Pause, Stop, Note, Picture, Caption }

    private bool CanInvoke(IslandAction action) => action switch
    {
        IslandAction.Panel => true,
        _ when Locked && action != IslandAction.Stop => false,
        IslandAction.Bookmark => (canControl || showingPreview) && !paused,
        IslandAction.Note => canControl && !paused,
        IslandAction.Caption => canControl && !paused,
        IslandAction.Picture => canControl && !paused && SnapshotEnabled,
        IslandAction.Pause => (canControl || showingPreview) && (!paused || canResume),
        IslandAction.Stop => canControl || showingPreview,
        _ => false
    };

    private void Toggle()
    {
        if (hiding || status == null) return;
        reversing = started.HasValue;
        expanded = !expanded;
        ripple = IslandAction.None;
        hovered = IslandAction.None;
        initialProgress = progress;
        initialVelocity = velocity;
        initialOpacity = opacity;
        started = Stopwatch.GetTimestamp();
        Render();
    }

    private void Render()
    {
        if (status == null) return;
        double target = expanded ? 1 : 0;
        bool animate = Appearance.Animations;
        // Motion Prompt #1-010 · MIT License (c) 2026 Emil Kowalski · https://github.com/emilkowalski/skills
        if (fadeStarted is long fade)
        {
            double amount = animate ? Math.Min(1, Stopwatch.GetElapsedTime(fade).TotalMilliseconds / (hiding ? 200 : 250)) : 1;
            visibility = hiding ? initialVisibility * (1 - amount * amount * amount)
                : 1 - (1 - initialVisibility) * Math.Pow(1 - amount, 3);
            if (amount >= 1)
            {
                fadeStarted = null;
                if (hiding) { Hide(); return; }
            }
        }
        double t = started is long stamp ? Stopwatch.GetElapsedTime(stamp).TotalSeconds - (reversing ? 0 : .08) : 1;
        double tap = 1;
        if (t < .60 && animate)
        {
            // UXB_press peaks 80 ms after pointer down and releases over 140 ms.
            if (!reversing) tap -= .03 * (t < 0 ? 1 + t / .08 : Math.Max(0, 1 - t / .14));
            // DI_step with the current displacement and velocity retained on reversal.
            const double decay = (34 - .4 * 16) / (2 * .9);
            double frequency = Math.Sqrt(380 / .9 - decay * decay);
            double time = Math.Max(0, t);
            double a = initialProgress - target, b = (initialVelocity + decay * a) / frequency;
            var (sin, cos) = Math.SinCos(frequency * time);
            double envelope = Math.Exp(-decay * time);
            progress = target + envelope * (a * cos + b * sin);
            velocity = frequency * envelope * (b * cos - a * sin) - decay * (progress - target);
            opacity = initialOpacity + (target - initialOpacity) * Ease((t - (reversing ? 0 : .06)) / .22);
        }
        else
        {
            started = null;
            progress = opacity = target;
            velocity = 0;
        }

        long now = Environment.TickCount64;
        var dt = Math.Clamp(now - lastFrame, 1, 100);
        lastFrame = now;
        float Smooth(float current, float next)
        {
            if (!animate || Math.Abs(next - current) < .008f) return next;
            return next + (current - next) * MathF.Exp(-dt / (next > current ? 34f : 104f));
        }
        shownVoice = Smooth(shownVoice, voice);
        shownMic = Smooth(shownMic, mic);
        feedbackProgress = notice == null || !animate ? 1 : Math.Clamp((now - feedbackStart) / 320f, 0, 1);
        if (now - rippleStart >= 800 || !animate) ripple = IslandAction.None;
        timer.Enabled = started.HasValue || fadeStarted.HasValue || feedbackProgress < 1 || shownVoice != voice || shownMic != mic || ripple != IslandAction.None;
        tap *= .95 + .05 * visibility;
        if (!CanAutoHide(options, recording: canControl && !paused, warning: warning != null,
            editing: designing || showingPreview || pressed.HasValue || dragging,
            interacting: tracking || expanded || started.HasValue || hiding || fadeStarted.HasValue,
            showingText: notice != null || Caption != null)) ResetEdge();
        else if (!tucked && !edgeDelay.Enabled) edgeDelay.Start();

        var screen = dragging ? Forms.Screen.FromPoint(dragCursor) : display ??
            (options.Monitor == null ? null : Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == options.Monitor))
            ?? Forms.Screen.PrimaryScreen!;
        var work = screen.WorkingArea;
        if (display?.DeviceName != screen.DeviceName)
        {
            // The layered HWND may still be on the previous monitor when the cursor crosses a seam.
            display = screen;
            if (GetDpiForMonitor(MonitorFromPoint(work.Location, 2), 0, out displayDpi, out _) != 0)
                displayDpi = GetDpiForWindow(window.Handle);
        }
        float factor = Math.Min(displayDpi / 96f * options.Scale / 100, Math.Min(work.Width / 396f, work.Height / 148f));
        if (surface == null || surface.Scale != factor || surface.Style != options.Style)
        {
            surface?.Dispose();
            surface = new Surface(factor, options.Style);
        }
        bool mini = options.Style == IslandStyle.Compact;
        var width = mini ? 132 + 216 * progress : 192 + 156 * progress;
        var height = mini ? 32 + 80 * progress : 40 + 72 * progress;
        if (dragging)
        {
            var bubble = Size.Round(new SizeF((float)(width * tap) * factor, (float)(height * tap) * factor));
            var point = new Point(dragCursor.X - (int)Math.Round(grab.X * bubble.Width),
                dragCursor.Y - (int)Math.Round(grab.Y * bubble.Height));
            options = options.MoveTo(work, bubble, surface.Inset, point, screen.DeviceName);
        }
        surface.Draw(window.Handle, (float)(width * tap), (float)(height * tap), (float)tap, (float)opacity,
            (byte)Math.Round(255 * visibility), this, work);
    }

    // UXA_bz(.25, .1, .25, 1). Invert the x component before evaluating y.
    private static double Ease(double x)
    {
        if (x <= 0 || x >= 1) return Math.Clamp(x, 0, 1);
        double s = x;
        for (int i = 0; i < 8; i++)
        {
            double error = .75 * s * (1 - s) + s * s * s - x;
            s = Math.Clamp(s - error / (.75 - 1.5 * s + 3 * s * s), 0, 1);
        }
        return .3 * s * (1 - s) * (1 - s) + 3 * s * s * (1 - s) + s * s * s;
    }

    private void Hover(Point client)
    {
        if (surface == null || hiding || (!expanded && !(options.AtEdge && options.HideAtEdge))) return;
        if (!tracking)
        {
            var request = new MouseTracking { Size = (uint)Marshal.SizeOf<MouseTracking>(), Flags = 2, Window = window.Handle };
            tracking = TrackMouseEvent(ref request);
        }
        if (tucked) { ResetEdge(); Render(); return; }
        if (!expanded || started.HasValue) return;
        var hit = surface.ActionAt(client);
        if (hit == hovered) return;
        hovered = hit;
        Render();
    }

    private sealed class IslandWindow(RecordingIsland owner) : Forms.NativeWindow
    {
        internal void Create() => CreateHandle(new Forms.CreateParams
        {
            Style = unchecked((int)0x80000000), // WS_POPUP
            ExStyle = 0x08000000 | 0x80000 | 0x80 | 0x08, // NOACTIVATE | LAYERED | TOOLWINDOW | TOPMOST
            Width = 1, Height = 1
        });

        protected override void WndProc(ref Forms.Message m)
        {
            switch (m.Msg)
            {
                case 0x0021: // WM_MOUSEACTIVATE
                    m.Result = 3; // MA_NOACTIVATE
                    return;
                case 0x0084 when owner.surface != null: // WM_NCHITTEST, leave the shadow click-through
                    m.Result = owner.surface.Contains(new Point(unchecked((int)m.LParam))) ? 1 : -1;
                    return;
                case 0x0020 when (m.LParam & 0xffff) == 1: // WM_SETCURSOR, HTCLIENT
                    Forms.Cursor.Current = Forms.Cursors.Hand;
                    m.Result = 1;
                    return;
                case 0x0200: // WM_MOUSEMOVE
                    owner.Move(new Point(unchecked((int)m.LParam)));
                    return;
                case 0x02a3: // WM_MOUSELEAVE
                    owner.tracking = false;
                    if (owner.hovered != IslandAction.None || owner.options.HideAtEdge)
                    {
                        owner.hovered = IslandAction.None;
                        owner.Render();
                    }
                    return;
                case 0x0201: // WM_LBUTTONDOWN
                case 0x0203: // WM_LBUTTONDBLCLK
                    owner.Down();
                    return;
                case 0x0202: // WM_LBUTTONUP
                    owner.Up(new Point(unchecked((int)m.LParam)));
                    return;
                case 0x0215: // WM_CAPTURECHANGED
                    if (owner.pressed.HasValue && owner.options.HideAtEdge) owner.timer.Start();
                    owner.pressed = null;
                    owner.dragging = false;
                    return;
                case 0x02e0: // WM_DPICHANGED
                case 0x007e: // WM_DISPLAYCHANGE
                case 0x001a: // WM_SETTINGCHANGE (work area)
                    owner.display = null;
                    if (owner.status != null) owner.timer.Start(); // Reposition after the display change completes.
                    break;
            }
            base.WndProc(ref m);
        }
    }

    // The premultiplied DIB is both the GDI+ destination and the layered window's source.
    private sealed class Surface : IDisposable
    {
        internal float Scale => scale;
        internal IslandStyle Style { get; }
        internal Point Origin => origin;
        internal Point TopLeft { get; private set; }
        internal Size Bubble { get; private set; }
        internal int Inset => (int)Math.Round(8 * scale);
        private readonly float scale;
        private readonly Size size;
        private readonly nint dc, dib, original;
        private readonly Bitmap frame, backdrop, layer;
        private readonly BlurEffect shadowBlur;
        private readonly GraphicsPath pill = new();
        private readonly SolidBrush shadow = new(Color.FromArgb(89, 40, 10, 60));
        private readonly SolidBrush signal = new(Color.FromArgb(255, 99, 111));
        private readonly SolidBrush remote = new(Color.FromArgb(100, 235, 191));
        private readonly SolidBrush local = new(Color.FromArgb(125, 187, 255));
        private readonly SolidBrush control = new(Color.FromArgb(49, 50, 57));
        private readonly SolidBrush stop = new(Color.FromArgb(100, 38, 46));
        private readonly SolidBrush hover = new(Color.FromArgb(72, 76, 87));
        private readonly SolidBrush hotStop = new(Color.FromArgb(159, 41, 57));
        private readonly SolidBrush halo = new(Color.FromArgb(45, 255, 99, 111));
        private readonly SolidBrush secondary = new(Color.FromArgb(210, Color.White));
        private readonly Color topColor, bottomColor;
        private Brush Ink => Appearance.HighContrast ? secondary : Style == IslandStyle.Porcelain ? Brushes.Black : Brushes.White;
        private readonly Font small = new("Consolas", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font large = new("Consolas", 25, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font label = new("Microsoft YaHei UI", 12, GraphicsUnit.Pixel);
        private readonly Font actionLabel = new("Segoe UI", 10, GraphicsUnit.Pixel);
        private readonly Pen? outline;
        private readonly StringFormat align = new(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter
        };
        private Point origin;
        private float Width, Height;
        // Keep the top fixed while the lower edge follows the expansion spring.
        private float CenterY => 8 + Height / 2;
        private static readonly RectangleF PanelArea = new(-152, 4, 40, 36);
        private static readonly RectangleF MarkArea = new(-108, 4, 40, 36);
        private static readonly RectangleF NoteArea = new(-64, 4, 40, 36);
        private static readonly RectangleF PictureArea = new(-20, 4, 40, 36);
        private static readonly RectangleF CaptionArea = new(24, 4, 40, 36);
        private static readonly RectangleF PauseArea = new(68, 4, 40, 36);
        private static readonly RectangleF StopArea = new(112, 4, 40, 36);

        internal PointF LogicalPoint(Point point) => new((point.X - size.Width / 2f) / scale, point.Y / scale - CenterY);
        internal IslandAction ActionAt(Point client)
        {
            var point = LogicalPoint(client);
            float x = point.X, y = point.Y;
            if (PanelArea.Contains(x, y)) return IslandAction.Panel;
            if (MarkArea.Contains(x, y)) return IslandAction.Bookmark;
            if (CaptionArea.Contains(x, y)) return IslandAction.Caption;
            if (NoteArea.Contains(x, y)) return IslandAction.Note;
            if (PictureArea.Contains(x, y)) return IslandAction.Picture;
            if (PauseArea.Contains(x, y)) return IslandAction.Pause;
            if (StopArea.Contains(x, y)) return IslandAction.Stop;
            return IslandAction.None;
        }

        internal Surface(float factor, IslandStyle style)
        {
            Style = style;
            scale = factor;
            (topColor, bottomColor) = style switch
            {
                IslandStyle.Porcelain => (Color.White, Color.FromArgb(222, 232, 247)),
                IslandStyle.Aurora => (Color.FromArgb(16, 95, 95), Color.FromArgb(42, 22, 90)),
                IslandStyle.Sunset => (Color.FromArgb(144, 51, 48), Color.FromArgb(55, 20, 59)),
                IslandStyle.Compact => (Color.FromArgb(17, 24, 39), Color.FromArgb(14, 44, 53)),
                _ => (Color.FromArgb(34, 35, 42), Color.FromArgb(9, 10, 14))
            };
            if (style == IslandStyle.Porcelain)
            {
                secondary.Color = Color.FromArgb(43, 54, 78);
                remote.Color = Color.FromArgb(0, 119, 88);
                local.Color = Color.FromArgb(26, 88, 194);
                control.Color = Color.FromArgb(204, 215, 231);
                hover.Color = Color.FromArgb(173, 194, 218);
                signal.Color = Color.Crimson;
            }
            else if (style is IslandStyle.Aurora or IslandStyle.Sunset)
            {
                control.Color = Color.FromArgb(88, 8, 12, 33);
                hover.Color = Color.FromArgb(88, 255, 255, 255);
                if (style == IslandStyle.Sunset) { remote.Color = Color.PeachPuff; local.Color = Color.LightPink; }
            }
            if (Appearance.HighContrast)
            {
                static Color Opaque(Windows.UI.Color c) => Color.FromArgb(c.R, c.G, c.B);
                topColor = bottomColor = control.Color = Opaque(Appearance.ContrastBackground);
                secondary.Color = remote.Color = local.Color = signal.Color = Opaque(Appearance.ContrastForeground);
                hover.Color = stop.Color = hotStop.Color = Opaque(Appearance.ContrastSelection);
                halo.Color = Opaque(Appearance.ContrastSelectionText);
                shadow.Color = Color.Transparent;
                outline = new Pen(secondary.Color, 1);
            }
            size = new Size((int)Math.Ceiling(396 * scale), (int)Math.Ceiling(148 * scale));
            var header = new BitmapHeader { Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, Bits = 32 };
            dc = CreateCompatibleDC(0);
            dib = CreateDIBSection(dc, ref header, 0, out var pixels, 0, 0);
            original = SelectObject(dc, dib);
            if (original == 0)
            {
                DeleteObject(dib);
                DeleteDC(dc);
                throw new Win32Exception();
            }
            frame = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, pixels);
            backdrop = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            layer = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            shadowBlur = new BlurEffect(16 * scale, false);
        }

        internal bool Contains(Point screen)
        {
            float x = (screen.X - origin.X - size.Width / 2f) / scale;
            float y = (screen.Y - origin.Y) / scale - CenterY;
            return pill.IsVisible(x, y);
        }

        private void Center(Graphics graphics)
        {
            graphics.TranslateTransform(size.Width / 2f, CenterY * scale);
            graphics.ScaleTransform(scale, scale);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        internal void Draw(nint hwnd, float width, float height, float tap, float open, byte visibility, RecordingIsland model, Rectangle work)
        {
            var fullSize = Size.Round(new SizeF(width * scale, height * scale));
            if (model.tucked) width = height = 26;
            if (width != Width || height != Height)
            {
                pill.Reset();
                float diameter = Math.Min(Style == IslandStyle.Compact ? 22 : Style == IslandStyle.Porcelain ? 38 : 68, height);
                pill.AddArc(-width / 2, -height / 2, diameter, diameter, 180, 90);
                pill.AddArc(width / 2 - diameter, -height / 2, diameter, diameter, 270, 90);
                pill.AddArc(width / 2 - diameter, height / 2 - diameter, diameter, diameter, 0, 90);
                pill.AddArc(-width / 2, height / 2 - diameter, diameter, diameter, 90, 90);
                pill.CloseFigure();
                Width = width;
                Height = height;
                using (var g = Graphics.FromImage(backdrop))
                {
                    g.Clear(Color.Transparent);
                    Center(g);
                    g.TranslateTransform(0, 5);
                    g.FillPath(shadow, pill);
                }
                if (outline == null) backdrop.ApplyEffect(shadowBlur);
                using var background = Graphics.FromImage(backdrop);
                Center(background);
                using var gradient = new LinearGradientBrush(pill.GetBounds(), topColor, bottomColor,
                    Style is IslandStyle.Aurora or IslandStyle.Sunset ? 22f : 84f);
                background.FillPath(gradient, pill);
                using var edge = new Pen(Appearance.HighContrast ? secondary.Color : Color.FromArgb(46, Color.White), 1);
                background.DrawPath(edge, pill);
            }
            using (var g = Graphics.FromImage(frame))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImageUnscaled(backdrop, 0, 0);
                g.CompositingMode = CompositingMode.SourceOver;
                Center(g);
                g.SetClip(pill);
                if (model.tucked) Indicator(g, model, 0, 0);
                else
                {
                    g.ResetTransform();
                    DrawContent(g, false, 1 - open, tap, model);
                    DrawContent(g, true, open, tap, model);
                }
            }
            Bubble = model.tucked ? Size.Round(new SizeF(width * scale, height * scale)) : fullSize;
            TopLeft = model.tucked ? model.options.TabPosition(work, fullSize, Bubble) : model.options.Place(work, Bubble, Inset);
            origin = new Point(TopLeft.X - (size.Width - Bubble.Width) / 2, TopLeft.Y - Inset);
            Point source = default;
            uint blend = 0x01000000 | (uint)visibility << 16;
            if (!UpdateLayeredWindow(hwnd, 0, in origin, in size, dc, in source, 0, in blend, 2))
                throw new Win32Exception();
        }

        private void DrawContent(Graphics frameGraphics, bool open, float alpha, float tap, RecordingIsland model)
        {
            if (alpha <= .003f) return;
            if (alpha >= .999f)
            {
                Center(frameGraphics);
                Paint(frameGraphics, open, tap, model);
                return;
            }
            using (var g = Graphics.FromImage(layer))
            {
                g.Clear(Color.Transparent);
                Center(g);
                float zoom = .92f + .08f * alpha;
                g.ScaleTransform(zoom, zoom);
                Paint(g, open, tap, model);
            }
            using var blur = new BlurEffect(6 * scale * (1 - alpha), false);
            layer.ApplyEffect(blur);
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(new ColorMatrix { Matrix33 = alpha });
            frameGraphics.DrawImage(layer, new Rectangle(Point.Empty, size), 0, 0, size.Width, size.Height,
                GraphicsUnit.Pixel, attributes);
        }

        private void Indicator(Graphics g, RecordingIsland model, float x, float y)
        {
            if (model.paused)
            {
                g.FillRectangle(Ink, x - 5, y - 5, 3, 10);
                g.FillRectangle(Ink, x + 2, y - 5, 3, 10);
                return;
            }
            if (model.canControl && !Appearance.HighContrast) g.FillEllipse(halo, x - 7, y - 7, 14, 14);
            g.FillEllipse(model.canControl ? signal : remote, x - 4, y - 4, 8, 8);
        }

        private void Paint(Graphics g, bool open, float tap, RecordingIsland model)
        {
            g.ScaleTransform(tap, tap);
            if (model.Caption is { } caption && model.warning == null && model.notice == null)
            {
                float width = open ? 270 : Style == IslandStyle.Compact ? 90 : 148;
                Indicator(g, model, open ? -146 : Style == IslandStyle.Compact ? -50 : -80, 0);
                g.TranslateTransform(8, 0);
                int newline = caption.IndexOf('\n');
                if (newline < 0) g.DrawString(caption, label, Ink, new RectangleF(-width / 2, open ? -41 : -15, width, open ? 40 : 30), align);
                else
                {
                    float top = open ? -41 : -17;
                    g.DrawString(caption[..newline], label, Ink, new RectangleF(-width / 2, top, width, 17), align);
                    g.DrawString(caption[(newline + 1)..], label, secondary, new RectangleF(-width / 2, top + 17, width, 17), align);
                }
                if (!open) return;
                g.TranslateTransform(-8, 0);
                PaintButtons(g, model);
                return;
            }
            if (!open && Style == IslandStyle.Compact)
            {
                Indicator(g, model, -50, 0);
                var hint = model.warning ?? model.notice;
                g.DrawString(hint ?? model.elapsed, hint == null ? small : label, Ink, new RectangleF(-42, -12, 84, 24), align);
                float h = 4 + 13 * MathF.Sqrt(Math.Clamp(Math.Max(model.shownVoice, model.shownMic), 0, 1));
                g.FillRoundedRectangle(remote, new RectangleF(48, -h / 2, 4, h), new SizeF(2, 2));
                return;
            }
            float y = open ? -24 : 0;
            float dot = open ? -146 : -80;
            Indicator(g, model, dot, y);
            float rise = (1 - model.feedbackProgress) * (1 - model.feedbackProgress) * 8;
            string? message = model.warning ?? model.notice;
            var textArea = open ? new RectangleF(-137, y - 15 + rise, 80, 30) : new RectangleF(-73, y - 12 + rise, 56, 24);
            var foreground = model.warning != null && !Appearance.HighContrast ? Style == IslandStyle.Porcelain ? Brushes.DarkRed : Brushes.Gold : model.notice == null ? secondary : remote;
            g.DrawString(message ?? model.status, model.English && !open ? actionLabel : label, foreground, textArea, align);
            g.DrawString(model.elapsed, open ? large : small, Ink, new PointF(open ? 3 : 19, y), align);
            if (!open)
            {
                for (int i = 0; i < 5; i++)
                {
                    float level = i % 2 == 0 ? model.shownVoice : model.shownMic;
                    float h = 4 + MathF.Sqrt(Math.Clamp(level, 0, 1)) * (i is 0 or 4 ? 9 : 17);
                    g.FillRoundedRectangle(i % 2 == 0 ? remote : local, new RectangleF(62 + 5 * i, -h / 2, 3, h), new SizeF(1.5f, 1.5f));
                }
                return;
            }
            Meter(g, model.English ? "Call" : "对方", remote, model.shownVoice, -33);
            Meter(g, model.English ? "Mic" : "麦克风", local, model.shownMic, -15);
            PaintButtons(g, model);
        }

        private void PaintButtons(Graphics g, RecordingIsland model)
        {
            float lift = (1 - (float)model.opacity) * 12;
            g.TranslateTransform(0, lift);
            bool en = model.English;
            Button(g, PanelArea, en ? "Panel" : "面板", model, IslandAction.Panel);
            Button(g, MarkArea, en ? "Mark" : "书签", model, IslandAction.Bookmark);
            Button(g, NoteArea, en ? "Note" : "备注", model, IslandAction.Note);
            Button(g, PictureArea, en ? "Snap" : "截帧", model, IslandAction.Picture);
            Button(g, CaptionArea, model.Caption == null ? en ? "CC" : "字幕" : en ? "Hide" : "隐藏", model, IslandAction.Caption);
            Button(g, PauseArea, model.paused ? en ? "Resume" : "继续" : en ? "Pause" : "暂停", model, IslandAction.Pause);
            Button(g, StopArea, model.showingPreview ? en ? "End" : "结束" : en ? "Save" : "保存", model, IslandAction.Stop);
        }

        private void Button(Graphics g, RectangleF rect, string text, RecordingIsland model, IslandAction action)
        {
            bool enabled = model.CanInvoke(action), hot = enabled && model.hovered == action;
            bool danger = enabled && action == IslandAction.Stop;
            var background = danger ? (hot ? hotStop : stop) : (hot ? hover : control);
            var foreground = !enabled ? Brushes.Gray : Appearance.HighContrast ? (hot || danger ? halo : Ink) : danger ? Brushes.White : Ink;
            g.FillRoundedRectangle(background, rect, new SizeF(14, 14));
            if (outline != null && enabled) g.DrawRoundedRectangle(outline, rect, new SizeF(14, 14));
            // Motion Prompt #1-104 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#085
            if (model.ripple == action)
            {
                var p = model.ripplePoint;
                float t = (Environment.TickCount64 - model.rippleStart) / 1000f;
                float dx = Math.Max(p.X - rect.Left, rect.Right - p.X), dy = Math.Max(p.Y - rect.Top, rect.Bottom - p.Y);
                float radius = MathF.Sqrt(dx * dx + dy * dy) * (1 - MathF.Pow(1 - Math.Min(1, t / .6f), 3));
                using var splash = new SolidBrush(Color.FromArgb((int)(102 * Math.Clamp((.8f - t) / .5f, 0, 1)), Color.White));
                using var clip = new GraphicsPath();
                clip.AddRoundedRectangle(rect, new SizeF(14, 14));
                var state = g.Save();
                g.SetClip(clip, CombineMode.Intersect);
                g.FillEllipse(splash, p.X - radius, p.Y - radius, radius * 2, radius * 2);
                g.Restore(state);
            }
            g.DrawString(text, model.English ? actionLabel : label, foreground, rect, align);
        }

        private void Meter(Graphics g, string text, Brush color, float value, float y)
        {
            g.DrawString(text, label, secondary, new PointF(88, y), align);
            g.FillRectangle(control, 112, y - 2, 40, 4);
            if (outline != null) g.DrawRectangle(outline, 111, y - 3, 42, 6);
            g.FillRectangle(color, 112, y - 2, 40 * MathF.Sqrt(Math.Clamp(value, 0, 1)), 4);
        }

        public void Dispose()
        {
            align.Dispose();
            label.Dispose();
            actionLabel.Dispose();
            outline?.Dispose();
            large.Dispose();
            small.Dispose();
            secondary.Dispose();
            signal.Dispose();
            remote.Dispose();
            local.Dispose();
            control.Dispose();
            stop.Dispose();
            hotStop.Dispose();
            hover.Dispose();
            halo.Dispose();
            shadow.Dispose();
            pill.Dispose();
            shadowBlur.Dispose();
            layer.Dispose();
            backdrop.Dispose();
            frame.Dispose();
            SelectObject(dc, original);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapHeader
    {
        public int Size, Width, Height;
        public ushort Planes, Bits;
    }

    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowTextW(nint hwnd, string text);
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseTracking { public uint Size, Flags; public nint Window; public uint HoverTime; }
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref MouseTracking request);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(nint hwnd, nint destDC,
        in Point dest, in Size size, nint sourceDC, in Point source, uint colorKey, in uint blend, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header,
        uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
}
