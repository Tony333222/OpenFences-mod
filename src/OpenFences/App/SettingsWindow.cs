using System.Diagnostics;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Fences;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using Vortice.Mathematics;
using RectI = OpenFences.Core.RectI;

namespace OpenFences.App;

/// <summary>
/// 统一设置面板：左侧切页（常规 / 外观 / 自动收纳 / 布局方案 / 分页管理），右侧即时生效并随 layout 保存。
/// 自绘窗口（与热键对话框同风格），支持标题栏关闭按钮或 Esc 退出。
/// </summary>
internal sealed unsafe class SettingsWindow : Win32Window
{
    private const int OuterW = 780, OuterH = 640;
    private const int TabsX = 12, TabsW = 156, TabsTop = 22, TabH = 34, TabGap = 4;
    private const int SideW = 180, ContentPad = 22;
    private const uint WS_CAPTION = 0x00C00000, WS_SYSMENU = 0x00080000;
    private const uint DT_LEFT = 0, DT_CENTER = 1, DT_VCENTER = 4, DT_SINGLELINE = 0x20, DT_END_ELLIPSIS = 0x8000;
    private const uint DT_WORDBREAK = 0x10, DT_CALCRECT = 0x400, WM_ERASEBKGND = 0x0014;

    private static SettingsWindow? s_active;

    private readonly FenceManager _mgr;
    private readonly Action<string?> _setLanguage, _setTheme;
    private readonly Action _openHotkey;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly List<(RectI Rect, Action Run)> _hits = [];
    private Theme _theme = null!;
    private nint _background, _font, _boldFont, _titleFont;
    private bool? _autoStart;
    private int _page, _colX, _colW;

    private SettingsWindow(FenceManager mgr, Action<string?> setLanguage, Action<string?> setTheme, Action openHotkey)
        => (_mgr, _setLanguage, _setTheme, _openHotkey) = (mgr, setLanguage, setTheme, openHotkey);

    public static SettingsWindow Show(FenceManager mgr, Action<string?> setLanguage, Action<string?> setTheme, Action openHotkey)
    {
        s_active?.Dispose(); // 再点一次设置：先关旧的
        var w = new SettingsWindow(mgr, setLanguage, setTheme, openHotkey);
        w._theme = mgr.Renderer.Theme;
        w._background = Native.CreateSolidBrush(w._theme.Surface.ColorRef());
        w._font = Native.CreateFontW(-15, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5 /*CLEARTYPE*/, 0, "Segoe UI");
        w._boldFont = Native.CreateFontW(-15, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        w._titleFont = Native.CreateFontW(-22, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        if (!AppPaths.Sandbox) w._autoStart = AutoStart.IsEnabled; // schtasks：只在打开时读一次
        var vs = Native.VirtualScreen();
        int x = vs.Left + Math.Max(0, (vs.Right - vs.Left - OuterW) / 2);
        int y = vs.Top + Math.Max(0, (vs.Bottom - vs.Top - OuterH) / 2);
        w.Create(Native.WS_EX_TOOLWINDOW, Native.WS_POPUP | WS_CAPTION | WS_SYSMENU | Native.WS_VISIBLE,
            x, y, OuterW, OuterH, 0, L.T("Settings"));
        Native.SetForegroundWindow(w.Hwnd);
        Native.SetFocus(w.Hwnd);
        s_active = w;
        w.Paint();
        return w;
    }

    /// <summary>外部的设置（如热键对话框、换语言/主题）改了之后重画一次。</summary>
    public void Refresh()
    {
        if (Hwnd == 0) return;
        var theme = _mgr.Renderer.Theme;
        if (theme != _theme)
        {
            _theme = theme;
            if (_background != 0) Native.DeleteObject(_background);
            _background = Native.CreateSolidBrush(_theme.Surface.ColorRef());
        }
        Paint();
    }

    // ---- drawing helpers --------------------------------------------------------------------

    private static Color4 Mix(Color4 a, Color4 b, float t) =>
        new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, 1f);

    private Color4 Muted => Mix(_theme.Surface, _theme.Text, 0.6f);
    private Color4 Faint => Mix(_theme.Surface, _theme.Text, 0.12f);

    private static void Fill(nint hdc, RectI r, Color4 c)
    {
        if (r.IsEmpty) return;
        var rc = new RECT(r.X, r.Y, r.Right, r.Bottom);
        nint brush = Native.CreateSolidBrush(c.ColorRef());
        Native.FillRect(hdc, &rc, brush);
        Native.DeleteObject(brush);
    }

    private void Text(nint hdc, string text, nint font, Color4 color, RectI r, uint flags)
    {
        Native.SelectObject(hdc, font);
        Native.SetTextColor(hdc, color.ColorRef());
        Native.SetBkColor(hdc, _theme.Surface.ColorRef());
        var rc = new RECT(r.X, r.Y, r.Right, r.Bottom);
        Native.DrawTextW(hdc, text, -1, &rc, flags | Native.DT_NOPREFIX);
    }

    private void AddHit(RectI r, Action run) => _hits.Add((r, run));

    private void Heading(nint hdc, ref int y, string text)
    {
        Text(hdc, text, _titleFont, _theme.Text, new RectI(_colX, y, _colW, 36), DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        y += 44;
    }

    /// <summary>说明文字，自动换行。</summary>
    private void Note(nint hdc, ref int y, string text)
    {
        Native.SelectObject(hdc, _font);
        Native.SetTextColor(hdc, Muted.ColorRef());
        Native.SetBkColor(hdc, _theme.Surface.ColorRef());
        var rc = new RECT(_colX, y, _colX + _colW, y);
        Native.DrawTextW(hdc, text, -1, &rc, Native.DT_NOPREFIX | DT_WORDBREAK | DT_CALCRECT);
        int h = Math.Max(24, rc.Bottom - rc.Top);
        rc = new RECT(_colX, y, _colX + _colW, y + h);
        Native.DrawTextW(hdc, text, -1, &rc, Native.DT_NOPREFIX | DT_WORDBREAK);
        y += h + 8;
    }

    private void Check(nint hdc, ref int y, string label, bool value, Action toggle)
    {
        var row = new RectI(_colX, y, _colW, 30);
        var box = new RectI(_colX, y + 6, 18, 18);
        // 复选框：只画方框轮廓，选中时在框里打勾
        Fill(hdc, box, Mix(_theme.Surface, _theme.Text, value ? 0.65f : 0.40f));
        var inner = new RectI(box.X + 1, box.Y + 1, box.W - 2, box.H - 2);
        Fill(hdc, inner, _theme.Surface);
        if (value) Text(hdc, "\u2713", _boldFont, _theme.Accent, inner, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        Text(hdc, label, _font, _theme.Text, new RectI(_colX + 28, y, _colW - 28, 30),
            DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
        AddHit(row, toggle);
        y += 38;
    }

    private void Choice(nint hdc, ref int y, string label, (string Text, string? Value)[] options, string? current, Action<string?> pick)
    {
        int labelW = 214;
        Text(hdc, label, _font, _theme.Text, new RectI(_colX, y, labelW, 30),
            DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
        int ox = _colX + labelW, avail = Math.Max(90, _colW - labelW), n = options.Length, gap = 8;
        int bw = Math.Max(52, (avail - gap * (n - 1)) / n);
        for (int i = 0; i < n; i++)
        {
            var r = new RectI(ox + i * (bw + gap), y + 1, bw, 28);
            bool sel = options[i].Value == current;
            Fill(hdc, r, sel ? Mix(_theme.Surface, _theme.Accent, 0.32f) : Mix(_theme.Surface, _theme.Text, 0.08f));
            Text(hdc, options[i].Text, sel ? _boldFont : _font, sel ? _theme.Text : Mix(_theme.Surface, _theme.Text, 0.72f),
                r, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            string? value = options[i].Value;
            AddHit(r, () => pick(value));
        }
        y += 38;
    }

    private void Button(nint hdc, int x, int y, int w, string label, Action run, bool enabled = true)
    {
        var r = new RectI(x, y, w, 30);
        Fill(hdc, r, Mix(_theme.Surface, _theme.Accent, enabled ? 0.34f : 0.10f));
        Text(hdc, label, _font, enabled ? _theme.Text : Mix(_theme.Surface, _theme.Text, 0.45f), r,
            DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
        if (enabled) AddHit(r, run);
    }

    // ---- pages -----------------------------------------------------------------------------

    private void Paint()
    {
        if (Hwnd == 0) return;
        nint hdc = Native.GetDC(Hwnd);
        Native.GetClientRect(Hwnd, out RECT rc);
        Native.FillRect(hdc, &rc, _background);
        _hits.Clear();
        int cw = rc.Right - rc.Left;
        _colX = SideW + ContentPad;
        _colW = Math.Max(220, cw - _colX - ContentPad);

        string[] tabs = [L.T("General"), L.T("Appearance"), L.T("Auto-collect"), L.T("Layout profiles"), L.T("Page management")];
        for (int i = 0; i < tabs.Length; i++)
        {
            var r = new RectI(TabsX, TabsTop + i * (TabH + TabGap), TabsW, TabH);
            bool sel = i == _page;
            if (sel) Fill(hdc, r, Mix(_theme.Surface, _theme.Accent, 0.25f));
            Text(hdc, tabs[i], sel ? _boldFont : _font, sel ? _theme.Text : Muted,
                new RectI(r.X + 12, r.Y, r.W - 16, r.H), DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            int page = i;
            AddHit(r, () => _page = page);
        }
        Fill(hdc, new RectI(SideW, 16, 1, Math.Max(1, rc.Bottom - 32)), Faint);

        int y = 22;
        switch (_page)
        {
            case 0: PaintGeneral(hdc, ref y); break;
            case 1: PaintAppearance(hdc, ref y); break;
            case 2: PaintAutoCollect(hdc, ref y); break;
            case 3: PaintProfiles(hdc, ref y); break;
            default: PaintPages(hdc, ref y); break;
        }
        Native.ReleaseDC(Hwnd, hdc);
    }

    private void PaintGeneral(nint hdc, ref int y)
    {
        var doc = _mgr.Document;
        Heading(hdc, ref y, L.T("General"));
        if (_autoStart is { } auto)
            Check(hdc, ref y, L.T("Start with Windows"), auto, () =>
            {
                bool want = !auto;
                _autoStart = want; // 先乐观更新，后台改完再确认一次
                var ui = _ui;
                Task.Run(() => { AutoStart.Set(want); ui?.Post(_ => { if (Hwnd != 0) Refresh(); }, null); });
            });
        Check(hdc, ref y, L.T("Peek rolled-up fences on hover"), doc.HoverPeek,
            () => { doc.HoverPeek = !doc.HoverPeek; _mgr.ScheduleSave(); });
        Check(hdc, ref y, L.T("Double-click desktop hides all icons"), doc.HideIconsOnDoubleClick,
            () => { doc.HideIconsOnDoubleClick = !doc.HideIconsOnDoubleClick; _mgr.ScheduleSave(); });
        Choice(hdc, ref y, L.T("Auto-roll idle fences"),
            [(L.T("Off"), "0"), (L.T("{0} minutes", 10), "10"), (L.T("{0} minutes", 30), "30"), (L.T("{0} minutes", 60), "60")],
            doc.AutoRollUpMinutes.ToString(),
            v => { doc.AutoRollUpMinutes = int.TryParse(v, out int n) ? n : 0; _mgr.ScheduleSave(); });
        {
            int labelW = 214;
            Text(hdc, L.T("Show fences shortcut"), _font, _theme.Text, new RectI(_colX, y, labelW, 30),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            bool has = doc.ShowFencesHotkey is not null;
            Text(hdc, doc.ShowFencesHotkey ?? L.T("None"), _font, has ? _theme.Text : Muted,
                new RectI(_colX + labelW, y, Math.Max(60, _colW - labelW - 96), 30),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            Button(hdc, _colX + _colW - 84, y, 84, L.T("Set…"), _openHotkey);
            y += 38;
        }
        Choice(hdc, ref y, L.T("Language"),
            [(L.T("Windows default"), null), ("English", "en"), ("简体中文", "zh-Hans")], doc.Language, _setLanguage);
        Choice(hdc, ref y, L.T("Theme"),
            [(L.T("Windows default"), null), (L.T("Light"), "light"), (L.T("Dark"), "dark")], doc.Theme, _setTheme);
        y += 6;
        Button(hdc, _colX, y, 190, L.T("Open settings folder"), () =>
        {
            try { Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(LayoutStore.DefaultPath)!, UseShellExecute = true }); }
            catch (Exception ex) { Log.Error("Opening the settings folder failed", ex); }
        });
        y += 40;
    }

    private void PaintAppearance(nint hdc, ref int y)
    {
        var doc = _mgr.Document;
        Heading(hdc, ref y, L.T("Appearance"));
        Check(hdc, ref y, L.T("New fences show shortcut arrows"), doc.ShortcutArrowsDefault,
            () => { doc.ShortcutArrowsDefault = !doc.ShortcutArrowsDefault; _mgr.ScheduleSave(); });
        y += 2;
        Button(hdc, _colX, y, 190, L.T("Apply to all fences"), () => _mgr.ApplyShortcutArrowsToAll(doc.ShortcutArrowsDefault));
        y += 42;
        Note(hdc, ref y, L.T("Shortcut arrows are set per fence in its Appearance menu; the default above is for new fences."));
    }

    private void PaintAutoCollect(nint hdc, ref int y)
    {
        var doc = _mgr.Document;
        Heading(hdc, ref y, L.T("Auto-collect"));
        Check(hdc, ref y, L.T("Pause automatic collecting"), doc.AutoCollectPaused,
            () => _mgr.SetAutoCollectPaused(!doc.AutoCollectPaused));
        y += 2;
        Button(hdc, _colX, y, 190, L.T("Collect desktop icons"), _mgr.CollectDesktopNow, _mgr.HasCollectRules);
        y += 42;
        Note(hdc, ref y, L.T("Edit each fence's types and name pattern in the fence menu: Collect new desktop items."));
        y += 4;
        var fences = doc.Fences.Where(m => !m.IsPortal).ToList();
        const int max = 8;
        for (int i = 0; i < fences.Count && i < max; i++)
        {
            var m = fences[i];
            Text(hdc, m.Title, _font, _theme.Text, new RectI(_colX, y, 220, 24),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            Text(hdc, RuleSummary(m.Rule), _font, Muted, new RectI(_colX + 222, y, Math.Max(60, _colW - 222), 24),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            y += 26;
        }
        if (fences.Count > max) Note(hdc, ref y, L.T("…and {0} more", fences.Count - max));
    }

    private string RuleSummary(CollectRule rule)
    {
        if (!rule.IsActive) return L.T("Not set");
        var parts = new List<string>();
        if ((rule.Kinds & ItemKinds.Apps) != 0) parts.Add(L.T("Apps and shortcuts"));
        if ((rule.Kinds & ItemKinds.Folders) != 0) parts.Add(L.T("Folders"));
        if ((rule.Kinds & ItemKinds.Documents) != 0) parts.Add(L.T("Documents"));
        if ((rule.Kinds & ItemKinds.Pictures) != 0) parts.Add(L.T("Pictures"));
        if ((rule.Kinds & ItemKinds.Videos) != 0) parts.Add(L.T("Videos"));
        if ((rule.Kinds & ItemKinds.Music) != 0) parts.Add(L.T("Music"));
        if ((rule.Kinds & ItemKinds.Archives) != 0) parts.Add(L.T("Archives"));
        if ((rule.Kinds & ItemKinds.Other) != 0) parts.Add(L.T("Other files"));
        if (!string.IsNullOrWhiteSpace(rule.Pattern)) parts.Add(L.T("Name pattern: {0}", rule.Pattern));
        return string.Join(" · ", parts);
    }

    private void PaintProfiles(nint hdc, ref int y)
    {
        Heading(hdc, ref y, L.T("Layout profiles"));
        Note(hdc, ref y, L.T("Displays: {0}", Monitors.Describe()));
        y += 2;
        var profiles = _mgr.Profiles.ToList();
        string? active = _mgr.CurrentProfileKey;
        const int max = 6;
        for (int i = 0; i < profiles.Count && i < max; i++)
        {
            var (key, profile) = profiles[i];
            var r = new RectI(_colX, y, _colW, 30);
            bool sel = key == active;
            Fill(hdc, r, sel ? Mix(_theme.Surface, _theme.Accent, 0.22f) : Mix(_theme.Surface, _theme.Text, 0.04f));
            Text(hdc, (sel ? "\u25CF  " : "\u25CB  ") + FenceManager.ProfileTitle(key, profile), _font,
                sel ? _theme.Text : Muted, new RectI(r.X + 10, r.Y, r.W - 14, r.H),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            string k = key;
            AddHit(r, () => _mgr.SwitchProfile(k));
            y += 34;
        }
        if (profiles.Count > max) Note(hdc, ref y, L.T("…and {0} more", profiles.Count - max));
        y += 6;
        Button(hdc, _colX, y, 280, L.T("Save current arrangement to this profile"), _mgr.SaveArrangementForThisSession, _mgr.WindowsBuilt);
        y += 38;
        Button(hdc, _colX, y, 160, L.T("Save as new profile"), _mgr.SaveAsNewProfile, _mgr.WindowsBuilt);
        Button(hdc, _colX + 172, y, 160, L.T("Delete current profile"), _mgr.DeleteCurrentProfile,
            _mgr.WindowsBuilt && _mgr.Document.Profiles.Count > 1);
        y += 42;
        Note(hdc, ref y, L.T("Profiles are snapshots you switch between by hand; save over the active one to update it."));
    }

    /// <summary>分页管理：添加/删除分页、为每页设置切换快捷键。</summary>
    private void PaintPages(nint hdc, ref int y)
    {
        Heading(hdc, ref y, L.T("Page management"));
        Note(hdc, ref y, L.T("Page 1 can't be deleted; deleting another page moves its fences to page 1. Up to {0} pages.", LayoutDocument.MaxPages));
        y += 2;
        foreach (int page in _mgr.Pages)
        {
            bool current = page == _mgr.CurrentPage;
            var row = new RectI(_colX, y, _colW, 34);
            Fill(hdc, row, current ? Mix(_theme.Surface, _theme.Accent, 0.22f) : Mix(_theme.Surface, _theme.Text, 0.04f));
            Text(hdc, (current ? "\u25CF  " : "") + L.T("Page {0}", page + 1), _font, current ? _theme.Text : Muted,
                new RectI(row.X + 10, y, 120, 34), DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            Text(hdc, _mgr.PageHotkey(page), _font, _theme.Text,
                new RectI(row.X + 132, y, Math.Max(60, row.W - 132 - 184), 34),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
            Button(hdc, row.Right - 174, y + 2, 80, L.T("Set…"), () =>
                HotkeyDialog.Show(result => _mgr.SetPageHotkey(page, result),
                    L.T("Set a shortcut to switch to page {0}", page + 1),
                    L.T("Esc cancels, Delete restores the default")));
            Button(hdc, row.Right - 86, y + 2, 80, L.T("Delete"), () => _mgr.DeletePage(page), enabled: page > 0);
            y += 38;
        }
        y += 4;
        Button(hdc, _colX, y, 160, L.T("Add page"), () => _mgr.AddPage(), _mgr.CanAddPage);
        y += 40;
        Note(hdc, ref y, _mgr.CanAddPage
            ? L.T("Each page can have its own shortcut; the default is Ctrl+Shift+1 … Ctrl+Shift+9.")
            : L.T("The maximum of {0} pages has been reached.", LayoutDocument.MaxPages));
    }

    // ---- input -----------------------------------------------------------------------------

    private void OnClick(int x, int y)
    {
        Native.SetFocus(Hwnd);
        foreach (var (rect, run) in _hits.ToArray())
        {
            if (!rect.Contains(x, y)) continue;
            run();
            if (Hwnd != 0) Refresh();
            return;
        }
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
        if (msg == WM_ERASEBKGND) { handled = true; return 1; }
        if (msg == Native.WM_LBUTTONDOWN)
        {
            int x = (short)((long)l & 0xFFFF), y = (short)(((long)l >> 16) & 0xFFFF);
            OnClick(x, y);
            handled = true;
            return 0;
        }
        if (msg == Native.WM_KEYDOWN && (int)(w & 0xFF) == Native.VK_ESCAPE)
        {
            Dispose();
            handled = true;
            return 0;
        }
        return 0;
    }

    protected override void OnWindowDestroyed()
    {
        if (_background != 0) { Native.DeleteObject(_background); _background = 0; }
        if (_font != 0) { Native.DeleteObject(_font); _font = 0; }
        if (_boldFont != 0) { Native.DeleteObject(_boldFont); _boldFont = 0; }
        if (_titleFont != 0) { Native.DeleteObject(_titleFont); _titleFont = 0; }
        if (s_active == this) s_active = null;
    }
}
