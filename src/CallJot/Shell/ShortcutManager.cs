using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using CallJot.Settings;

namespace CallJot.Shell;

internal enum ShortcutAction { Start, Pause, Stop, Bookmark, Panel, Search, Palette }

internal sealed class ShortcutManager : NativeWindow, IDisposable
{
    private const int WmHotKey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private readonly Action<ShortcutAction> handler;
    private readonly ShortcutRegistrations registrations;
    private bool disposed;

    internal ShortcutManager(Action<ShortcutAction> handler)
    {
        this.handler = handler;
        registrations = new(Register, id => UnregisterHotKey(Handle, id));
    }

    internal void Apply(ShortcutSettings settings)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        registrations.Apply(settings);
    }

    private int Register(int id, Keys chord)
    {
        if (Handle == 0) CreateHandle(new CreateParams { Parent = -3 }); // HWND_MESSAGE
        uint flags = ModNoRepeat;
        if ((chord & Keys.Alt) != 0) flags |= 1;
        if ((chord & Keys.Control) != 0) flags |= 2;
        if ((chord & Keys.Shift) != 0) flags |= 4;
        return RegisterHotKey(Handle, id, flags, (uint)(chord & Keys.KeyCode)) ? 0 : Marshal.GetLastWin32Error();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotKey)
        {
            if (!disposed && registrations.Resolve((int)m.WParam) is { } action) handler(action);
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        registrations.Clear();
        if (Handle != 0) DestroyHandle();
    }

    [DllImport("user32", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32")]
    private static extern bool UnregisterHotKey(nint window, int id);
}

internal sealed class ShortcutRegistrations(Func<int, Keys, int> register, Action<int> unregister)
{
    private Dictionary<Keys, (int Id, ShortcutAction Action)> active = [];
    private int nextId;

    internal ShortcutAction? Resolve(int id)
    {
        foreach (var entry in active.Values)
            if (entry.Id == id) return entry.Action;
        return null;
    }

    internal void Apply(ShortcutSettings settings)
    {
        if (!settings.Enabled)
        {
            Clear();
            return;
        }
        if (settings.Error() is { } error) throw new InvalidOperationException(error);

        // Keep existing chords registered even when two actions exchange their keys.
        Dictionary<Keys, (int Id, ShortcutAction Action)> pending = [];
        try
        {
            foreach (var (action, label, chord) in settings.Bindings())
            {
                if (chord == Keys.None) continue;
                if (active.TryGetValue(chord, out var current))
                {
                    pending.Add(chord, (current.Id, action));
                    continue;
                }
                // Rotate application IDs so queued messages for removed keys expire.
                do { nextId = nextId % 0xbfff + 1; } while (Resolve(nextId) != null);
                int result = register(nextId, chord);
                if (result != 0)
                {
                    string keys = ShortcutSettings.Modifiers[chord & Keys.Modifiers] + " + " + ShortcutSettings.KeyNames[chord & Keys.KeyCode];
                    string reason = result == 1409 ? "已被占用" : new Win32Exception(result).Message;
                    throw new InvalidOperationException($"“{label}”的快捷键 {keys} 无法使用（{reason}），请改键或禁用此项。");
                }
                pending.Add(chord, (nextId, action));
            }
        }
        catch
        {
            foreach (var (chord, entry) in pending)
                if (!active.ContainsKey(chord)) unregister(entry.Id);
            throw;
        }
        foreach (var (chord, entry) in active)
            if (!pending.ContainsKey(chord)) unregister(entry.Id);
        active = pending;
    }

    internal void Clear()
    {
        foreach (var entry in active.Values) unregister(entry.Id);
        active.Clear();
    }
}
