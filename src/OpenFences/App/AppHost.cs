using OpenFences.Core;
using OpenFences.Fences;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Shell;

namespace OpenFences.App;

/// <summary>
/// Hidden top-level window: message pump owner, tray icon, timers, and receiver of the system
/// broadcasts that matter (TaskbarCreated = Explorer restarted, wallpaper / theme / display changes).
/// A real (hidden) window rather than HWND_MESSAGE, because message-only windows don't get broadcasts.
/// </summary>
internal sealed unsafe class AppHost : Win32Window
{
    private const uint WM_TRAY = Native.WM_APP + 2, WM_SHELLCHANGE = Native.WM_APP + 3;
    /// <summary>桌面空白双击（由 DesktopDoubleClick 钩子投递）。</summary>
    internal const uint WM_DESKTOP_DBLCLICK = Native.WM_APP + 4;
    private const int HotkeyShowFences = 0x0F10; // RegisterHotKey id, echoed back in WM_HOTKEY's wParam
    /// <summary>分页切换热键的 RegisterHotKey id 起点（第 n 页 = HotkeyPageBase + n）。</summary>
    private const int HotkeyPageBase = 0x0F20;
    private const uint SPI_SETDESKWALLPAPER = 0x0014, WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
    private const long ENDSESSION_CLOSEAPP = 0x1;
    private readonly uint _taskbarCreated = Native.RegisterWindowMessageW("TaskbarCreated");
    private Win32SyncContext _sync = null!;
    private FenceManager _mgr = null!;
    private nint _trayIcon;

    public static int Run()
    {
        Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        Native.OleInitialize(0);
        var host = new AppHost();
        try
        {
            host.Create(Native.WS_EX_TOOLWINDOW, Native.WS_POPUP, 0, 0, 0, 0, 0, "OpenFences");
            host._sync = new Win32SyncContext(host.Hwnd);
            SynchronizationContext.SetSynchronizationContext(host._sync);
            try { host._mgr = new FenceManager(host.Hwnd, host._sync); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Starting without the layout would empty every fence, so nothing has been touched.
                Log.Error("The layout can't be read", ex);
                L.Init(null);
                host.Message(L.T("OpenFences can't start, because its settings file can't be read right now:\n\n{0}\n\nYour fences and files are unchanged. Please close programs that may be using the file, then start OpenFences again.",
                    LayoutStore.DefaultPath), Native.MB_ICONWARNING);
                return 1;
            }
            L.Init(host._mgr.Document.Language); // before any window, menu or message box
            host._mgr.Watcher = new ChangeWatcher(host.Hwnd, WM_SHELLCHANGE);
            host.AddTrayIcon();
            host.ApplyShowFencesHotkey();
            host.ApplyPageHotkeys();
            // 分页增减或快捷键变化后：重新注册全局热键并刷新设置窗口
            host._mgr.PagesChanged += () =>
            {
                host.ApplyPageHotkeys();
                host._settings?.Refresh();
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Log.Error("Unhandled exception", e.ExceptionObject as Exception);
                host._mgr?.EmergencyRestore();
            };
            _ = host.StartAsync();
            // Off the UI thread: runs schtasks. A sandbox must not touch the real task.
            if (!AppPaths.Sandbox) _ = Task.Run(AutoStart.MigrateAndCache);

            MSG msg;
            while (Native.GetMessageW(&msg, 0, 0, 0) > 0)
            {
                if (InlineEditor.PreTranslate(&msg)) continue;
                Native.TranslateMessage(&msg);
                Native.DispatchMessageW(&msg);
            }
            return 0;
        }
        finally
        {
            host.RemoveTrayIcon();
            host._mgr?.Dispose();
            host.Dispose();
            Native.OleUninitialize();
        }
    }

    private async Task StartAsync()
    {
        try
        {
            await _mgr.StartAsync();
            if (AppPaths.Sandbox) return; // no autostart state
            // Keep the cached Start-with-Windows state current (it decides what happens at sign-out).
            Native.SetTimer(Hwnd, TimerAutoStart, 5 * 60 * 1000, 0);
        }
        catch (Exception ex) { Log.Error("Startup failed", ex); }
    }

    private const nuint TimerAutoStart = 51;
    private bool _trayMenuOpen;

    private int Message(string text, uint flags)
    {
        Native.SetForegroundWindow(Hwnd);
        return Native.MessageBoxW(Hwnd, text, "OpenFences", flags | Native.MB_SETFOREGROUND);
    }

    protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
    {
        handled = true;
        switch (msg)
        {
            case Win32SyncContext.WM_DISPATCH:
                _sync.Drain();
                return 0;
            case not (WM_QUERYENDSESSION or Native.WM_CLOSE) when _mgr is null:
                // While Run waits for the layout, Windows lets in messages that are sent rather than posted.
                handled = false;
                return 0;
            case Native.WM_TIMER when (nuint)w == TimerAutoStart:
                _ = Task.Run(AutoStart.RefreshState);
                return 0;
            case Native.WM_TIMER:
                _mgr.OnTimer((nuint)w);
                return 0;
            case WM_DESKTOP_DBLCLICK:
                _mgr?.OnDesktopDoubleClick(l);
                return 0;
            case WM_SHELLCHANGE:
                _mgr.OnShellChange(ChangeWatcher.Decode(w, l));
                return 0;
            case Native.WM_HOTKEY:
            {
                int id = (int)w;
                if (id == HotkeyShowFences) _mgr.SetFencesVisible(!_mgr.FencesVisible);
                else if (id >= HotkeyPageBase && id < HotkeyPageBase + LayoutDocument.MaxPages)
                {
                    _mgr.SwitchPage(id - HotkeyPageBase);
                    _settings?.Refresh(); // 设置窗口若开着，刷新当前页标记
                }
                return 0;
            }
            case WM_TRAY:
            {
                uint ev = (uint)Native.LoWord(l);
                // Under NOTIFYICON_VERSION_4, Windows sends WM_LBUTTONUP + NIN_SELECT and
                // WM_RBUTTONUP + WM_CONTEXTMENU for a single click: handle only the v4 events.
                if (ev is Native.WM_CONTEXTMENU or Native.NIN_SELECT or Native.NIN_KEYSELECT)
                    ShowTrayMenu();
                return 0;
            }
            case Native.WM_SETTINGCHANGE:
                if ((uint)w == SPI_SETDESKWALLPAPER) _ = _mgr.UpdateWallpaperAsync();
                else
                {
                    _mgr.OnThemeMayHaveChanged();
                    _mgr.OnMonitorsMayHaveChanged(); // the taskbar moved
                }
                return 0;
            case Native.WM_DWMCOLORIZATIONCOLORCHANGED or Native.WM_THEMECHANGED:
                _mgr.OnThemeMayHaveChanged();
                return 0;
            case Native.WM_DISPLAYCHANGE or Native.WM_DPICHANGED:
                _mgr.OnMonitorsMayHaveChanged();
                return 0;
            case Native.WM_CLOSE:
                Native.PostQuitMessage(0);
                return 0;
            case WM_QUERYENDSESSION:
                // Logoff / shutdown: the process is killed right after WM_ENDSESSION, so restore the
                // desktop *now*, while Explorer is still alive to save a clean icon layout. When we
                // start with Windows, fenced files stay in storage: no flash at the next sign-in.
                // Not when an installer/uninstaller closes us through Restart Manager (ENDSESSION_CLOSEAPP):
                // then we may never run again.
                if (_mgr is null)
                {
                    AutoStart.ScheduleStorageRestore("signed out while starting");
                    return 1;
                }
                _mgr.Shutdown(keepStored: ((long)l & ENDSESSION_CLOSEAPP) == 0 && AutoStart.WillRunAtSignIn, sessionEnding: true);
                return 1;
            case WM_ENDSESSION:
                // Session end cancelled after we already restored: put everything back and exit
                // cleanly; the user can restart us.
                if (w == 0) { _mgr.ReleaseStorage(); Native.PostQuitMessage(0); }
                else _mgr.FinishSessionEnd();
                return 0;
        }
        if (msg == _taskbarCreated)
        {
            AddTrayIcon();
            _mgr.Reattach();
            return 0;
        }
        handled = false;
        return 0;
    }

    // ---- tray ---------------------------------------------------------------------------

    private void AddTrayIcon()
    {
        if (_trayIcon == 0) _trayIcon = TrayIconArt.Create();
        var nid = Nid();
        nid.uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP;
        nid.uCallbackMessage = WM_TRAY;
        nid.hIcon = _trayIcon;
        "OpenFences".AsSpan().CopyTo(new Span<char>(nid.szTip, 128));
        Native.Shell_NotifyIconW(Native.NIM_ADD, &nid);
        nid.uVersion = Native.NOTIFYICON_VERSION_4;
        Native.Shell_NotifyIconW(Native.NIM_SETVERSION, &nid);
    }

    private void RemoveTrayIcon()
    {
        var nid = Nid();
        Native.Shell_NotifyIconW(Native.NIM_DELETE, &nid);
        if (_trayIcon != 0) { Native.DestroyIcon(_trayIcon); _trayIcon = 0; }
    }

    private NOTIFYICONDATAW Nid() => new() { cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = Hwnd, uID = 1 };

    private void ShowTrayMenu()
    {
        if (_trayMenuOpen) return;
        _trayMenuOpen = true;
        Action? run;
        try
        {
            Native.GetCursorPos(out var at);
            Native.SetForegroundWindow(Hwnd); // required so the menu closes when clicking elsewhere
            run = TrayMenu().Choose(Hwnd, at);
        }
        finally { _trayMenuOpen = false; }
        run?.Invoke();
    }

    private PopupMenu TrayMenu()
    {
        var doc = _mgr.Document;
        bool ready = _mgr.WindowsBuilt; // or start-up is about to create a window for every fence
        var menu = new PopupMenu();
        menu.Add(L.T("New fence"), () => _mgr.CreateFence(), ready)
            .Add(L.T("New folder portal…"), () => _mgr.CreatePortal(), ready);
        if (_mgr.UndoLabel is { } undo) menu.Add(L.T("Undo: {0}", undo), _mgr.Undo, ready);
        return menu.Line()
            .Add(L.T("Show fences"), () => _mgr.SetFencesVisible(!_mgr.FencesVisible), ready, _mgr.FencesVisible, doc.ShowFencesHotkey)
            .Add(L.T("Layout profiles"), ProfilesMenu(), enabled: ready)
            .Add(L.T("Reset fence positions"), _mgr.ResetFencePositions, ready)
            .Add(L.T("Quick tidy"), TidyMenu(), enabled: ready)
            .Add(L.T("Desktop pages"), PagesMenu(), enabled: ready)
            .Add(L.T("Refresh desktop icons"), _mgr.RefreshAllIcons, ready)
            .Line()
            .Add(L.T("Settings"), ShowSettings, ready)
            .Note(L.T("OpenFences (tony333222修改版)"))
            .Line()
            .Add(L.T("Exit (icons stay where the fences were)"), () => Native.PostQuitMessage(0));
    }

    /// <summary>桌面分页：切到某一页或下一页。</summary>
    private PopupMenu PagesMenu()
    {
        var menu = new PopupMenu();
        foreach (int page in _mgr.Pages)
        {
            int p = page;
            menu.Add(L.T("Page {0}", page + 1), () => _mgr.SwitchPage(p), check: page == _mgr.CurrentPage, keys: _mgr.PageHotkey(page));
        }
        return menu.Line().Add(L.T("Next page"), _mgr.NextPage, _mgr.Pages.Count > 1);
    }

    /// <summary>一键整理：收纳桌面散落图标、全部卷起/展开、全部按方式排齐。</summary>
    private PopupMenu TidyMenu()
    {
        bool ready = _mgr.WindowsBuilt;
        bool allRolled = _mgr.AllFencesRolled;
        return new PopupMenu()
            .Add(L.T("Collect desktop icons"), _mgr.CollectDesktopNow, ready && _mgr.HasCollectRules)
            .Add(allRolled ? L.T("Expand all fences") : L.T("Roll up all fences"), () => _mgr.SetAllRolled(!allRolled), ready)
            .Line()
            .Add(L.T("Sort all fences by name"), () => _mgr.SortAll(SortMode.Name), ready)
            .Add(L.T("Sort all fences by type"), () => _mgr.SortAll(SortMode.Type), ready)
            .Add(L.T("Sort all fences by date"), () => _mgr.SortAll(SortMode.Modified), ready);
    }

    /// <summary>布局方案：手动切换的快照（打勾的是当前方案）；可保存当前排布到当前方案、另存、删除。</summary>
    private PopupMenu ProfilesMenu()
    {
        var menu = new PopupMenu();
        foreach (var (key, profile) in _mgr.Profiles)
            menu.Add(FenceManager.ProfileTitle(key, profile), () => _mgr.SwitchProfile(key), check: key == _mgr.CurrentProfileKey);
        return menu.Line()
            .Add(L.T("Save current arrangement to this profile"), _mgr.SaveArrangementForThisSession, _mgr.WindowsBuilt)
            .Add(L.T("Save as new profile"), _mgr.SaveAsNewProfile)
            .Add(L.T("Delete current profile"), _mgr.DeleteCurrentProfile, enabled: _mgr.Document.Profiles.Count > 1);
    }

    /// <summary>(Re)registers the global show/hide-fences hotkey from the current setting.</summary>
    private void ApplyShowFencesHotkey()
    {
        Native.UnregisterHotKey(Hwnd, HotkeyShowFences);
        if (Hotkey.TryParse(_mgr.Document.ShowFencesHotkey, out uint mods, out uint vk)
            && !Native.RegisterHotKey(Hwnd, HotkeyShowFences, mods | Native.MOD_NOREPEAT, vk))
            Log.Error($"Could not register the hotkey '{_mgr.Document.ShowFencesHotkey}' (maybe already in use).");
    }

    /// <summary>按当前分页配置（重新）注册每个分页的全局切换热键。</summary>
    private void ApplyPageHotkeys()
    {
        for (int i = 0; i < LayoutDocument.MaxPages; i++)
        {
            int id = HotkeyPageBase + i;
            Native.UnregisterHotKey(Hwnd, id);
            if (i >= _mgr.Document.Pages.Count) continue;
            string? text = _mgr.PageHotkey(i);
            if (Hotkey.TryParse(text, out uint mods, out uint vk)
                && !Native.RegisterHotKey(Hwnd, id, mods | Native.MOD_NOREPEAT, vk))
                Log.Error($"Could not register the hotkey for page {i + 1} '{text}' (maybe already in use).");
        }
    }

    private SettingsWindow? _settings;

    private void ShowSettings() => _settings = SettingsWindow.Show(_mgr, SetLanguage, _mgr.SetTheme, ShowHotkeyDialog);

    private void ShowHotkeyDialog() => HotkeyDialog.Show(result =>
    {
        _mgr.Document.ShowFencesHotkey = result;
        _mgr.ScheduleSave();
        ApplyShowFencesHotkey();
        _settings?.Refresh();
    });

    public override void Dispose()
    {
        _settings?.Dispose();
        base.Dispose();
    }

    private void SetLanguage(string? language)
    {
        _mgr.Document.Language = language;
        L.Init(language);
        _mgr.InvalidateAll();
        _mgr.ScheduleSave();
    }
}

internal static class TrayIconArt
{
    /// <summary>The compiler embeds &lt;ApplicationIcon&gt; as icon group 32512; load it at the tray's DPI-correct size.</summary>
    public static nint Create()
    {
        int size = Native.GetSystemMetrics(49 /*SM_CXSMICON*/);
        // LoadImage picks the best-matching frame of the multi-size .ico for the tray's DPI.
        return Native.LoadImageW(Native.GetModuleHandleW(null), 32512, 1 /*IMAGE_ICON*/, size, size, 0);
    }
}

