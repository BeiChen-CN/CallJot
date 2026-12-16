using Forms = System.Windows.Forms;

namespace CallJot.Shell;

internal sealed class TrayController : IDisposable
{
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.ToolStripMenuItem auto = new("接通时提醒录音");
    private readonly Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon badge = new(Path.Combine(AppContext.BaseDirectory, "Assets", "CallJot.ico"), 32, 32);
    private bool hinted;
    private TrayTarget notificationTarget = TrayTarget.Home;

    internal TrayController(Action panel, Action<TrayTarget> open, Action<bool> toggle, Action exit)
    {
        menu.Items.Add("快捷面板", null, (_, _) => panel());
        menu.Items.Add("主窗口", null, (_, _) => open(TrayTarget.Home));
        menu.Items.Add("录制库", null, (_, _) => open(TrayTarget.Library));
        menu.Items.Add(new Forms.ToolStripSeparator());
        auto.Click += (_, _) => toggle(!auto.Checked);
        menu.Items.Add(auto);
        menu.Items.Add("设置", null, (_, _) => open(TrayTarget.Settings));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => exit());
        icon = new Forms.NotifyIcon
        {
            Icon = badge, ContextMenuStrip = menu,
            Text = "声笺 · CallJot · 等待通话", Visible = true
        };
        icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) panel(); };
        icon.BalloonTipClicked += (_, _) =>
        {
            var action = resultAction;
            resultAction = null;
            if (action != null) action(); else open(notificationTarget);
        };
    }

    internal void Update(bool enabled, bool recording, string status)
    {
        auto.Checked = enabled;
        auto.Enabled = !recording;
        icon.Text = "声笺 · " + status;
    }

    private Action? resultAction;
    internal void Transcribed(Action action)
    {
        resultAction = action;
        icon.ShowBalloonTip(5000, "转写完成", "点击查看逐字稿", Forms.ToolTipIcon.Info);
    }

    internal void Finished(bool saved, bool english)
    {
        resultAction = null;
        notificationTarget = saved ? TrayTarget.Library : TrayTarget.Home;
        string title = saved ? (english ? "Recording saved" : "录制已保存") : (english ? "Recording interrupted" : "录制中断");
        string action = saved ? (english ? "Open the recording library" : "点击打开录制库") :
            (english ? "View details and retry if the call is active" : "点击查看原因，通话仍在进行时可重新确认录制");
        icon.ShowBalloonTip(5000, title, action, saved ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
    }

    internal void Hint()
    {
        if (hinted) return;
        hinted = true;
        resultAction = null;
        notificationTarget = TrayTarget.Home;
        icon.ShowBalloonTip(3000, "声笺 · CallJot", "点击托盘图标打开快捷面板", Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        badge.Dispose();
        menu.Dispose();
    }
}
