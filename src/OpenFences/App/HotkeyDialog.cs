using OpenFences.Interop;
using OpenFences.Rendering;

namespace OpenFences.App;

/// <summary>
/// A small top-level window that records the next key combination as the global hotkey for showing
/// or hiding the fences. It shows what is being pressed live; a valid combination (a modifier plus a
/// key) is adopted at once. Esc cancels without changing anything, Delete clears a stored hotkey.
/// Themed like the rest of the app.
/// </summary>
internal sealed unsafe class HotkeyDialog : Win32Window
{
    private const int W = 420, H = 150;
    private Theme _theme = null!;
    private nint _background, _font, _bigFont;
    private Action<string?>? _done;
    private string _center = "";
    private string? _prompt, _footer;
    private static HotkeyDialog? s_active;

    /// <summary>Opens the dialog. <paramref name="done"/> receives the new hotkey, or null to clear it;
    /// it is not called when the user cancels with Esc. <paramref name="prompt"/> / <paramref name="footer"/>
    /// 可选地覆盖顶部说明与底部提示（分页快捷键对话框用）。</summary>
    public static void Show(Action<string?> done, string? prompt = null, string? footer = null)
    {
        s_active?.Dispose(); // a second request replaces the first dialog
        var d = new HotkeyDialog
        {
            _done = done,
            _theme = Theme.Current(),
            _center = L.T("Press a key combination…"),
            _prompt = prompt,
            _footer = footer,
        };
        d._background = Native.CreateSolidBrush(d._theme.Surface.ColorRef());
        d._font = Native.CreateFontW(-15, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5 /*CLEARTYPE*/, 0, "Segoe UI");
        d._bigFont = Native.CreateFontW(-26, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        var vs = Native.VirtualScreen();
        int x = vs.Left + ((vs.Right - vs.Left) - W) / 2;
        int y = vs.Top + ((vs.Bottom - vs.Top) - H) / 2;
        d.Create(Native.WS_EX_TOPMOST, Native.WS_POPUP | Native.WS_VISIBLE, x, y, W, H, 0, "OpenFences");
        Native.SetForegroundWindow(d.Hwnd);
        Native.SetFocus(d.Hwnd);
        s_active = d;
    }

    private void OnKeyDown(int vk)
    {
        if (vk == Native.VK_ESCAPE) { Cancel(); return; }
        if (vk == Native.VK_DELETE) { Finish(null); return; } // clear the stored hotkey
        if (Hotkey.IsModifier(vk))
        {
            _center = Hotkey.FormatModifiers(Hotkey.HeldModifiers());
            Paint();
            return;
        }
        uint held = Hotkey.HeldModifiers();
        if (held == 0) { _center = L.T("Hold Ctrl, Alt, Shift or Win"); Paint(); return; }
        if (Hotkey.MainKeyName((uint)vk) is null) { _center = L.T("That key can't be used"); Paint(); return; }
        Finish(Hotkey.Format(held, (uint)vk));
    }

    private void Cancel()
    {
        if (s_active != this) return;
        s_active = null;
        _done = null;
        Dispose();
    }

    private void Finish(string? result)
    {
        if (s_active != this) return;
        s_active = null;
        var done = _done;
        _done = null;
        Dispose();
        done?.Invoke(result);
    }

    private void Paint()
    {
        if (Hwnd == 0) return;
        nint hdc = Native.GetDC(Hwnd);
        Native.GetClientRect(Hwnd, out RECT rc);
        Native.FillRect(hdc, &rc, _background);
        int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
        Native.SetBkColor(hdc, _theme.Surface.ColorRef());
        Native.SetTextColor(hdc, _theme.Text.ColorRef());
        Native.SelectObject(hdc, _font);
        var top = new RECT(0, 14, w, 42);
        Native.DrawTextW(hdc, _prompt ?? L.T("Set a shortcut to show or hide the fences"), -1, &top,
            Native.DT_CENTER | Native.DT_SINGLELINE | Native.DT_NOPREFIX);
        Native.SetTextColor(hdc, _theme.Accent.ColorRef());
        Native.SelectObject(hdc, _bigFont);
        var mid = new RECT(0, 46, w, h - 34);
        Native.DrawTextW(hdc, _center, -1, &mid,
            Native.DT_CENTER | Native.DT_VCENTER | Native.DT_SINGLELINE | Native.DT_NOPREFIX);
        Native.SetTextColor(hdc, _theme.Text.ColorRef());
        Native.SelectObject(hdc, _font);
        var bot = new RECT(0, h - 30, w, h - 8);
        Native.DrawTextW(hdc, _footer ?? L.T("Esc cancels, Delete clears"), -1, &bot,
            Native.DT_CENTER | Native.DT_SINGLELINE | Native.DT_NOPREFIX);
        Native.ReleaseDC(Hwnd, hdc);
    }

    protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
    {
        handled = false;
        if (msg == Native.WM_PAINT)
        {
            Paint();
            Native.ValidateRect(Hwnd, null);
            handled = true;
            return 0;
        }
        if (msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN)
        {
            OnKeyDown((int)(w & 0xFF));
            handled = true;
            return 0;
        }
        return 0;
    }

    protected override void OnWindowDestroyed()
    {
        if (_background != 0) { Native.DeleteObject(_background); _background = 0; }
        if (_font != 0) { Native.DeleteObject(_font); _font = 0; }
        if (_bigFont != 0) { Native.DeleteObject(_bigFont); _bigFont = 0; }
        // Destroyed without Finish/Cancel (e.g. replaced by a second request): abandon, change nothing.
        if (s_active == this) s_active = null;
    }
}