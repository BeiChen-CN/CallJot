using Forms = System.Windows.Forms;

namespace CallJot.Shell;

internal sealed class TrayController : IDisposable
{
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.ToolStripMenuItem auto = new("接通时提醒录音");
    private readonly Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon badge = new(Path.Combine(AppContext.BaseDirectory, "Assets", "CallJot.ico"), 32, 32);
    private bool hinted;

    internal TrayController(Action panel, Action<TrayTarget> open, Action<bool> toggle, Action exit)
    {
        menu.Items.Add("快捷面板", null, (_, _) => panel());
        menu.Items.Add("主窗口", null, (_, _) => open(TrayTarget.Home));
        menu.Items.Add("录音库", null, (_, _) => open(TrayTarget.Library));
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
    }

    internal void Update(bool enabled, bool recording, string status)
    {
        auto.Checked = enabled;
        auto.Enabled = !recording;
        icon.Text = "声笺 · CallJot · " + (recording ? "正在录音" : status);
    }

    internal void Hint()
    {
        if (hinted) return;
        hinted = true;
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
