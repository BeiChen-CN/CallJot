using System.Windows.Forms;
using CallJot.Shell;

namespace CallJot.Settings;

internal sealed record ShortcutSettings
{
    public bool Enabled { get; init; }
    public Keys Palette { get; init; } = Keys.Control | Keys.K;
    public Keys Start { get; init; } = Keys.Control | Keys.Alt | Keys.R;
    public Keys Pause { get; init; } = Keys.Control | Keys.Alt | Keys.P;
    public Keys Stop { get; init; } = Keys.Control | Keys.Alt | Keys.S;
    public Keys Bookmark { get; init; } = Keys.Control | Keys.Alt | Keys.B;
    public Keys Panel { get; init; } = Keys.Control | Keys.Alt | Keys.J;
    public Keys Search { get; init; } = Keys.Control | Keys.Alt | Keys.F;

    internal IEnumerable<(ShortcutAction Action, string Label, Keys Chord)> Bindings()
    {
        yield return (ShortcutAction.Start, "开始录制（确认）", Start);
        yield return (ShortcutAction.Pause, "暂停或继续", Pause);
        yield return (ShortcutAction.Stop, "停止录制", Stop);
        yield return (ShortcutAction.Bookmark, "添加书签", Bookmark);
        yield return (ShortcutAction.Panel, "快捷面板", Panel);
        yield return (ShortcutAction.Search, "搜索录制库", Search);
    }

    internal static readonly Dictionary<Keys, string> Modifiers = new()
    {
        [Keys.Control | Keys.Alt] = "Ctrl + Alt",
        [Keys.Control | Keys.Shift] = "Ctrl + Shift",
        [Keys.Alt | Keys.Shift] = "Alt + Shift",
        [Keys.Control | Keys.Alt | Keys.Shift] = "Ctrl + Alt + Shift",
        [Keys.Control] = "Ctrl",
        [Keys.Alt] = "Alt"
    };

    // F12 is reserved for the debugger, even when no debugger is attached.
    internal static readonly Dictionary<Keys, string> KeyNames = CreateKeyNames();

    private static Dictionary<Keys, string> CreateKeyNames()
    {
        Dictionary<Keys, string> names = new() { [Keys.None] = "禁用" };
        for (char c = 'A'; c <= 'Z'; c++) names.Add((Keys)c, c.ToString());
        for (char c = '0'; c <= '9'; c++) names.Add((Keys)c, c.ToString());
        for (int i = 1; i <= 24; i++)
            if (i != 12) names.Add((Keys)((int)Keys.F1 + i - 1), $"F{i}");
        return names;
    }

    internal bool IsValid => Error() == null;

    internal string? Error()
    {
        Dictionary<Keys, string> used = [];
        if (Palette != Keys.None)
        {
            if (!Modifiers.ContainsKey(Palette & Keys.Modifiers) || (Palette & Keys.KeyCode) == Keys.None || !KeyNames.ContainsKey(Palette & Keys.KeyCode))
                return "命令面板快捷键无效。";
            used.Add(Palette, "命令面板");
        }
        foreach (var (_, label, chord) in Bindings())
        {
            if (chord == Keys.None) continue;
            if (!Modifiers.ContainsKey(chord & Keys.Modifiers) || (chord & Keys.KeyCode) == Keys.None || !KeyNames.ContainsKey(chord & Keys.KeyCode))
                return $"“{label}”的快捷键无效，请重新选择。";
            if (Enabled && !used.TryAdd(chord, label))
                return $"“{used[chord]}”和“{label}”的快捷键重复，请更改或禁用其中一项。";
        }
        return null;
    }
}
