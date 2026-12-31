using System.Runtime.InteropServices;
using System.Diagnostics;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;

namespace OpenFences.Fences;

/// <summary>
/// Owns the fence windows and brings the parts together: <see cref="Workspace"/> knows where every item is,
/// the classes in Desktop keep it in line with Explorer, and this one decides when each has its turn.
///
/// A fenced file is moved into the storage folder (<see cref="DesktopStorage"/>), so Explorer's desktop simply
/// doesn't have it. Items that can't be moved (Public Desktop, This PC, files in use) are parked off-screen
/// instead (<see cref="IconParking"/>).
///
/// Core invariant: when OpenFences is not running the desktop is a normal desktop. On exit every stored item
/// is moved back, every fenced icon is laid out where its fence was and Explorer's folder flags are restored.
/// </summary>
internal sealed class FenceManager : IDisposable
{
    private const nuint TimerAnimate = 1, TimerSave = 2, TimerRefresh = 3, TimerRender = 4, TimerReattach = 5, TimerAudit = 6,
        TimerDesktopChanged = 7, TimerCollect = 8, TimerSlowDrop = 9;
    private const int AuditMs = 3000;
    /// <summary>自动排布时两块栅栏之间至少留出的间隔（物理像素）。</summary>
    private const int LayoutGap = 12;

    private readonly nint _host;
    private readonly SynchronizationContext _ui;
    private readonly StartupPrefetch _prefetch = StartupPrefetch.Take();
    private readonly DesktopBridge _bridge = new();
    private readonly IconLoader _loader;
    private readonly Workspace _space;
    private readonly IconParking _parking;
    private readonly DesktopRefreshHook _hook;
    private readonly ShortcutUpdates _shortcuts;
    private readonly DropArrivals _arrivals;
    private readonly LostFiles _lost;
    private readonly Adoption _adoption;
    private readonly Collecting _collecting;
    private readonly LayoutHistory _history;
    private readonly ShellRenameGuard _renames = new();
    private readonly Canvas _canvas = new();
    private readonly AlignmentGuides _guides = new();
    private readonly DesktopDoubleClick _desktopClick;
    private bool _allIconsHidden;
    private Renderer? _renderer;
    private FencePainter? _painter;

    private readonly List<FenceWindow> _fences = [];
    private readonly HashSet<FenceWindow> _animating = [], _outdated = [];
    private long _lastTick;
    private string _sessionKind = ""; // console or rdp as last seen; used to notice a change of session

    public LayoutDocument Document => _space.Document;
    public DesktopHandles Explorer => _space.Explorer;
    public ItemIcons Icons { get; }
    public Portals Portals { get; }
    public DesktopDropForwarder Outside { get; } = new();
    public IDropTargetHelper? DropHelper { get; }
    public int DesktopIconSize => _space.IconSize;
    /// <summary>拖动栅栏时的对齐参考线（全管理器共享一对细线窗口）。</summary>
    public AlignmentGuides Guides => _guides;
    /// <summary>Items that are being dragged out of a fence right now.</summary>
    public OwnDrag? Drag { get; set; }
    public bool FencesVisible { get; private set; } = true;
    /// <summary>False until start-up has created the windows of the saved fences: no fence can be added before that.</summary>
    public bool WindowsBuilt { get; private set; }
    /// <summary>False during start-up, while a fence without visible items may simply not have them yet.</summary>
    public bool ItemsKnown { get; private set; }
    public ChangeWatcher? Watcher { get; set; }
    private ChangeWatcher? _storageWatcher;

    public Renderer Renderer => _renderer ??= _prefetch.Renderer.GetAwaiter().GetResult();
    public FencePainter Painter => _painter ??= new FencePainter(Renderer);

    public sealed class OwnDrag
    {
        /// <summary>A fence has taken the items, so they didn't leave.</summary>
        public bool Taken { get; set; }
    }

    public FenceManager(nint host, SynchronizationContext ui)
    {
        _times = $"message loop window +{StartupPrefetch.SinceProcessStart()} ms, ";
        _host = host;
        _ui = ui;
        _sessionKind = Monitors.SessionKind;
        var (store, document, _) = _prefetch.Layout.GetAwaiter().GetResult();
        if (store.RecoveredFromBackup)
        {
            Log.Info("The layout file was damaged: using the last good copy (layout.json.bak).");
            document.ReturningFiles = true; // may be from before the last exit; stays noted until the storage folder can be checked
        }
        StorageRecovery.ClearPortalItems(document);

        _loader = new IconLoader(ui);
        Icons = new ItemIcons(_loader.Request, OnIconChanged);
        _space = new Workspace(store, document);
        _history = new LayoutHistory(document);
        _parking = new IconParking(_space, _bridge, RefreshIn);
        _hook = new DesktopRefreshHook(host, TimerDesktopChanged);
        _shortcuts = new ShortcutUpdates(_space, Icons.ReadTarget);
        _adoption = new Adoption(_space, ui, ConflictDialog.Show, OnItemsAdopted, ReportNotReplaced);
        _arrivals = new DropArrivals(_space, () => Outside.TargetDir ?? ShellOps.DesktopDirectory(), _adoption.Adopt);
        _lost = new LostFiles(_space, _arrivals, _adoption.Adopt);
        _collecting = new Collecting(_space, _shortcuts, _adoption.IsShownByPortal, (names, fence) => _adoption.Adopt(names, fence, int.MaxValue),
            ms => Arm(TimerCollect, Math.Clamp(ms, 10, int.MaxValue)));
        if (Document.AutoCollectPaused) _collecting.Paused = true;
        Portals = new Portals(ui, _space, OnPortalChanged);

        _space.PutOnDesktop += _collecting.MarkKnown;
        _space.Outdated += path => { Icons.Forget(path); _parking.Forget(path); };
        _space.Renamed += (from, to, keepIcon) =>
        {
            _parking.Renamed(from, to);
            Icons.Renamed(from, to, keepIcon);
            _history.Renamed(from, to);
        };
        _space.Changed += () =>
        {
            foreach (var f in _fences) f.OnItemsChanged();
            ScheduleSave();
        };
        try { DropHelper = ComHelper.Create<IDropTargetHelper>(ShellGuids.CLSID_DragDropHelper, Native.CLSCTX_INPROC_SERVER); }
        catch (COMException ex) { Log.Error("Drag image helper unavailable", ex); }
        _desktopClick = new DesktopDoubleClick(host, AppHost.WM_DESKTOP_DBLCLICK);
        if (!AppPaths.Sandbox) _desktopClick.Start(); // 沙盒不能动真实桌面图标
        _times += $"fence manager +{StartupPrefetch.SinceProcessStart()} ms, ";
    }

    // ---- start ------------------------------------------------------------------------------

    private string _times; // for the log
    private long _cachedIconsAt;
    private bool _startLogged, _started, _missedRefresh, _snapshotOk, _snapshotFailing;
    private Task<DesktopSnapshot>? _firstSnapshot;
    private Task<WallpaperImage>? _composing;
    private FileSystemWatcher? _sandboxWatcher;

    private void Passed(string step) => _times += $"{step} +{StartupPrefetch.SinceProcessStart()} ms, ";

    public async Task StartAsync()
    {
        Passed("main"); // the tray icon comes before this
        // Storage first: it needs no desktop, and a sign-out during the waits below must find it.
        OpenStorage(_prefetch.Storage.GetAwaiter().GetResult());
        if (_space.Ended) return; // the wait lets a sign-out in, see Shutdown
        Passed("storage checked");

        // Started by the sign-in task, OpenFences can be up before Explorer has created the desktop.
        _space.Explorer = DesktopWindows.Find();
        var waited = Stopwatch.StartNew();
        while (!Explorer.IsValid && waited.ElapsedMilliseconds < 90_000 && !_space.Ended)
        {
            await Task.Delay(100);
            _space.Explorer = DesktopWindows.Find();
        }
        if (_space.Ended) return; // signed out (or exited) while waiting
        if (waited.ElapsedMilliseconds > 300) Passed($"waited {waited.ElapsedMilliseconds} ms for the desktop");
        if (!Explorer.IsValid) Log.Error("Desktop view not found; fences will run as standalone windows.");
        else _firstSnapshot = _bridge.SnapshotAsync(); // Explorer can answer while the windows are created

        await _prefetch.Renderer;
        Renderer.Theme = Theme.Resolve(Document.Theme); // 用户选的主题（跟随 Windows/浅色/深色）
        PopupMenu.FollowTheme();
        bool itemsReady = _prefetch.Items.IsCompleted;
        if (itemsReady) await TakeStoredItemsAsync();
        if (_space.Ended) return;
        if (_composing is null && _prefetch.Wallpaper.IsCompletedSuccessfully) Renderer.Wallpaper = _prefetch.Wallpaper.Result;
        if (Document.Fences.Count == 0) Document.Fences.Add(NewModel(L.T("Fence"), null, null));
        ApplyProfile(); // 选/建当前显示器组合的布局方案
        foreach (var m in Document.Fences.ToList()) AddWindow(m);
        SettleOverlaps(); // 自动排布后可能叠在一起的栅栏在这里推开
        WindowsBuilt = true;
        Passed("fence windows");

        // Stored items need no answer from Explorer: show them (with cached icons) right away.
        if (!itemsReady)
        {
            await TakeStoredItemsAsync();
            if (_space.Ended) return;
            foreach (var f in _fences) f.OnItemsChanged();
        }
        if (_space.InStorage.Count > 0) Passed($"{_space.InStorage.Count} stored items shown");
        StartupPrefetch.SignalShown();

        if (_composing is null && Renderer.Wallpaper is null) _ = UpdateWallpaperAsync(_prefetch.Wallpaper);
        if (_space.Storage is { } storage && Watcher is not null) _storageWatcher = new ChangeWatcher(_host, Watcher.Message, storage.Dir);
        // The first refresh compares shortcuts and stores items; give the background check of their files
        // the time it needs, but don't wait for a shortcut into a dead network share.
        await Task.WhenAny(_prefetch.Checked, Task.Delay(2000));
        TakePrefetched();
        _started = true;
        var sw = Stopwatch.StartNew();
        // Right after sign-in Explorer may not answer yet (its shell windows register late): retry.
        await RefreshAsync();
        while (!_snapshotOk && sw.ElapsedMilliseconds < 60_000 && !_space.Ended)
        {
            await Task.Delay(500);
            await RefreshAsync();
        }
        if (_space.Ended) return;
        if (_missedRefresh) RequestRefresh();
        if (!_snapshotOk) Log.Error("Explorer's desktop did not answer within 60 s; retrying on the next change.");
        Passed($"desktop read (Explorer answered in {sw.ElapsedMilliseconds} ms, {_space.OnDesktop.Count} desktop + {_space.InStorage.Count} stored items)");
        ItemsKnown = true;
        InvalidateAll(); // an empty fence may say so now
        Arm(TimerAudit, AuditMs);
        _hook.Watch(Explorer);
        if (AppPaths.SandboxDesktop is { } dir) WatchSandboxDesktop(dir);
        _collecting.StartArming();
        // 开机自启时显示器可能还没全部就绪（只枚举到一块屏），稍后再核对一次拓扑，
        // 让栅栏回到真正属于它们的显示器；平时这一步由 WM_DISPLAYCHANGE 触发。
        _ = Task.Delay(2000).ContinueWith(_ => _ui.Post(_ => { if (!_space.Ended) OnMonitorsMayHaveChanged(); }, null), TaskScheduler.Default);
        LogStartIfComplete();
    }

    private void OpenStorage(DesktopStorage? storage)
    {
        if (_space.Ended && _space.Storage is not null) return;
        if (storage is not null)
        {
            storage.OnInternalRename = (from, to) => _renames.Suppress(from, to, Environment.TickCount64);
            Outside.TargetDir = storage.Dir;
        }
        _space.Open(storage);
    }

    private async Task TakeStoredItemsAsync()
    {
        try { _space.Take(await _prefetch.Items); }
        catch (Exception ex) { Log.Error("Reading the stored items ahead failed", ex); _space.Rescan(); }
        Action take = () => _ui.Post(_ => TakePrefetched(), null);
        _prefetch.OnChecked = take;
        _ = _prefetch.Checked.ContinueWith(_ => take(), TaskScheduler.Default); // the last look ends it
        TakePrefetched();
    }

    private void TakePrefetched()
    {
        if (_space.Ended) return;
        bool over = _prefetch.Checked.IsCompleted;
        int before = Icons.FromLastSession;
        foreach (var (facts, icons) in _prefetch.TakeChecked()) Icons.TakePrefetched(facts, icons);
        if (over) Icons.PrefetchIsOver();
        if (Icons.FromLastSession > before) _cachedIconsAt = StartupPrefetch.SinceProcessStart();
    }

    /// <summary>One log line per start: when the fences were complete (desktop read, every icon loaded).</summary>
    private void LogStartIfComplete()
    {
        if (_startLogged || !ItemsKnown || Icons.Outstanding > 0) return;
        bool anyItems = _fences.Exists(f => !f.Model.IsPortal && ItemsOf(f.Model).Count > 0);
        if (anyItems && Icons.Requested == 0) return; // the first picture hasn't asked for icons yet
        _startLogged = true;
        string cached = Icons.FromLastSession > 0 ? $"{Icons.FromLastSession} icons from cache +{_cachedIconsAt} ms, " : "";
        Log.Info($"Startup: {_times}{cached}all {Icons.Requested} icons fresh +{StartupPrefetch.SinceProcessStart()} ms. In the background: {_prefetch.Times}.");
        var icons = Icons.ForCache(Document.IsFenced);
        if (icons.Count > 0) _ = Task.Run(() => IconCache.Save(StartupPrefetch.IconCachePath, icons)); // never replace a good cache with an empty one
    }

    /// <summary>Stand-in for <see cref="DesktopRefreshHook"/>: a sandbox's desktop is a plain folder.</summary>
    private void WatchSandboxDesktop(string dir)
    {
        _sandboxWatcher = new FileSystemWatcher(dir);
        void Changed(object _, FileSystemEventArgs e) => _ui.Post(_ => RequestRefresh(), null);
        _sandboxWatcher.Created += Changed;
        _sandboxWatcher.Deleted += Changed;
        _sandboxWatcher.Changed += Changed;
        _sandboxWatcher.Renamed += Changed;
        _sandboxWatcher.EnableRaisingEvents = true;
    }

    // ---- keeping up with the desktop --------------------------------------------------------------

    private bool _refreshing, _refreshAgain;
    private RefreshClock _refreshClock = new();
    private List<string>? _leaving;
    private long _leavingUntil;

    private void Arm(nuint timer, long ms) => Native.SetTimer(_host, timer, (uint)ms, 0);

    /// <summary>Something changed.</summary>
    public void RequestRefresh() => Arm(TimerRefresh, _refreshClock.Changed(Environment.TickCount64));
    private void RefreshIn(int ms) => Arm(TimerRefresh, _refreshClock.Within(Environment.TickCount64, ms));

    /// <summary>
    /// The user lets the shell delete, move or copy files. News of that can be late or missing, and to take
    /// it back is not for <see cref="UndoByKey"/>.
    /// </summary>
    /// <param name="leaving">Items that may be about to leave their fence.</param>
    public void OnShellWork(FenceModel fence, IReadOnlyList<string> leaving)
    {
        _history.MarkStale();
        if (fence.IsPortal) { Portals.Of(fence)?.Poke(); return; }
        if (leaving.Count == 0) return;
        _leaving = [.. leaving];
        _leavingUntil = Environment.TickCount64 + 3000;
        RequestRefresh();
    }
    /// <summary>Never throws: nobody waits for the refreshes that timers start, and start-up must go on after a failed one.</summary>
    private async Task RefreshAsync()
    {
        if (!_started) { _missedRefresh = true; return; } // StartAsync does the first one, when everything is there
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                if (await ReadDesktopAsync() is not { } snap) return;
                _space.Take(snap);

                _arrivals.Take();
                var (full, slow) = _arrivals.LookAgain;
                if (full > 0) RefreshIn(full);
                else if (slow > 0) Arm(TimerSlowDrop, slow);
                if (_leaving is not null && Environment.TickCount64 < _leavingUntil && _leaving.Exists(p => _space.Find(p) is not null)) RefreshIn(500);
                else _leaving = null;

                bool armed = _collecting.Armed;
                _shortcuts.MarkSeen(_collecting.TakeUnlisted());
                if (_shortcuts.Absorb(armed)) RefreshIn(1000);
                _space.StoreFenced(); // newly fenced files, a layout from an older version, retries
                _ = Icons.CheckFilesAsync(() => Document.AllItems.Where(Workspace.IsFile).ToList());
                foreach (var f in _fences) f.OnItemsChanged();
                _parking.RecoverOrphans();
                _parking.PlaceListed();
                _ = _collecting.RunAsync();
                _shortcuts.MarkAllSeen(armed);
                _ = _shortcuts.ForgetGoneAsync(_collecting.Folders().FirstOrDefault());
                await _parking.ParkUnstoredAsync();
            } while (_refreshAgain);
        }
        catch (Exception ex) { Log.Error("Refreshing the desktop items failed", ex); }
        finally { _refreshing = false; }
    }

    private async Task<DesktopSnapshot?> ReadDesktopAsync()
    {
        var reading = _firstSnapshot ?? _bridge.SnapshotAsync();
        _firstSnapshot = null;
        try
        {
            var snap = await reading;
            (_snapshotOk, _snapshotFailing) = (true, false);
            return snap;
        }
        catch (Exception ex)
        {
            if (!ItemsKnown) return null; // start-up tries again by itself
            if (!_snapshotFailing) Log.Error("Desktop snapshot failed; trying again every few seconds", ex);
            _snapshotFailing = true;
            RefreshIn(5_000); // whatever this refresh was for is still due
            return null;
        }
    }

    public void OnShellChange(ShellChange c)
    {
        long now = Environment.TickCount64;
        foreach (var (name, backup) in _renames.TakeReappeared(DesktopStorage.Exists, now)) Follow(backup, name);
        switch (c.Event)
        {
            case ChangeWatcher.SHCNE_RENAMEITEM or ChangeWatcher.SHCNE_RENAMEFOLDER when c is { Name1: { } from, Name2: { } to }:
                _collecting.Renamed(from, to);
                if (_renames.ShouldFollow(from, to, DesktopStorage.Exists, now) && Follow(from, to)) _renames.Followed(from, to, now);
                _arrivals.Announced(to);
                break;
            case ChangeWatcher.SHCNE_CREATE or ChangeWatcher.SHCNE_MKDIR when c.Name1 is { } path:
                _arrivals.Announced(path);
                break;
            case ChangeWatcher.SHCNE_UPDATEITEM or ChangeWatcher.SHCNE_UPDATEIMAGE when c.Name1 is { } path:
                Icons.Renew(path);
                _arrivals.Announced(path);
                break;
            case ChangeWatcher.SHCNE_UPDATEIMAGE or ChangeWatcher.SHCNE_ASSOCCHANGED: // without a name: any icon
                Icons.RenewAll();
                break;
        }
        // Deleted items are intentionally *not* dropped from their fence: many apps save via
        // delete + rename, and the item should come back into the same fence. Missing items
        // simply aren't shown.
        RequestRefresh();
    }

    private bool Follow(string from, string to)
    {
        if (!_space.Rename(from, to, keepIcon: true)) return false;
        ScheduleSave();
        return true;
    }

    private async Task AuditAsync()
    {
        try
        {
            _ = _parking.AuditAsync();
            if (Environment.TickCount64 >= _watchRetryAt) RenewWatchers(onlyFailed: true);
            if (await _lost.LookAsync()) RefreshIn(10);
        }
        catch (Exception ex) { Log.Error("The regular check failed", ex); }
    }

    /// <summary>按时间自动卷起久未使用的栅栏（只处理当前页且正在显示的）。</summary>
    private void RollUpIdleFences()
    {
        int minutes = Document.AutoRollUpMinutes;
        if (minutes <= 0 || !FencesVisible || _fences.Count == 0) return;
        // 正按着鼠标（拖动/选择）时不卷
        if ((Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0 || (Native.GetAsyncKeyState(Native.VK_RBUTTON) & 0x8000) != 0) return;
        long idle = minutes * 60_000L, now = Environment.TickCount64;
        foreach (var f in _fences)
        {
            if (f.Model.RolledUp || f.Model.Page != Document.CurrentPage || f.InUse) continue;
            if (now - f.LastUsed >= idle) f.SetRolled(true);
        }
    }

    /// <summary>Explicit user refresh: reads the desktop again and extracts every icon afresh.</summary>
    public void RefreshAllIcons()
    {
        Icons.RenewAll();
        foreach (var p in Portals.All) p.Poke();
        RequestRefresh();
    }

    // ---- items ------------------------------------------------------------------------------

    public IReadOnlyList<DesktopItem> ItemsOf(FenceModel m) => m.IsPortal ? Portals.Of(m)?.Items ?? [] : _space.ItemsOf(m);

    /// <summary>A desktop icon or a stored fence item.</summary>
    public bool IsDesktopItem(string path) => _space.Find(path) is not null;

    private void OnItemsAdopted()
    {
        _space.StoreFenced(); // desktop files leave the desktop right away
        _ = _parking.ParkUnstoredAsync();
    }

    private void OnPortalChanged(FenceModel m, IReadOnlyList<string> gone, IReadOnlyList<string> files)
    {
        foreach (var p in gone) Icons.Forget(p);
        foreach (var p in files) Icons.Renew(p);
        _fences.Find(f => f.Model == m)?.OnItemsChanged();
    }

    /// <summary>Moves items from fence to fence, or within one.</summary>
    public void Move(IReadOnlyList<string> names, FenceWindow to, int index) =>
        _history.Record(L.T("Move to fence"), () => _adoption.Adopt(names, to.Model, index));

    public void AdoptFromDesktop(IReadOnlyList<string> names, FenceWindow to, int index) =>
        _adoption.AdoptFromDesktop(names, to.Model, index, change =>
        {
            _history.MarkStale(); // a file that is only replaced changes no fence, and doesn't come back either
            _history.Record(L.T("Move to fence"), change);
        });

    /// <summary>The shell copies, moves or links files into a fence.</summary>
    /// <param name="letShellDoIt">Uses <see cref="Outside"/>.</param>
    public uint TakeFromOutside(nint data, FenceWindow to, int index, Func<uint> letShellDoIt)
    {
        _history.MarkStale();
        uint effect = _arrivals.Start(data, to.Model, index, letShellDoIt);
        RequestRefresh();
        return effect;
    }

    public void CollectNow(FenceWindow f)
    {
        var names = _collecting.Matching(f.Model.Rule);
        if (names.Count > 0) AdoptFromDesktop(names, f, int.MaxValue); // asks when a fence has a file of that name
    }

    /// <summary>至少有一个栅栏启用了自动收纳规则。</summary>
    public bool HasCollectRules => Document.Fences.Any(m => m.Rule.IsActive);

    /// <summary>暂停/恢复自动收纳新桌面项目（手动“收纳桌面图标”仍可用）。</summary>
    public void SetAutoCollectPaused(bool paused)
    {
        Document.AutoCollectPaused = paused;
        _collecting.Paused = !FencesVisible || paused;
        ScheduleSave();
    }

    /// <summary>把快捷方式箭头开关应用到全部栅栏。</summary>
    public void ApplyShortcutArrowsToAll(bool arrows)
    {
        if (!WindowsBuilt) return;
        foreach (var f in _fences)
        {
            if (f.Model.ShortcutArrows == arrows) continue;
            f.Model.ShortcutArrows = arrows;
            f.OnLookChanged();
        }
        ScheduleSave();
    }

    /// <summary>一键收纳：把桌面上散落、且被某个栅栏规则命中的图标收进对应栅栏（一次撤销可全部收回）。</summary>
    public void CollectDesktopNow()
    {
        if (!WindowsBuilt) return;
        var groups = _collecting.MatchingAll(Document.Fences);
        if (groups.Count == 0) return;
        _history.Record(L.T("Collect desktop icons"), () =>
        {
            foreach (var (fence, names) in groups)
                if (_fences.Find(f => f.Model == fence) is { } f && names.Count > 0)
                    AdoptFromDesktop(names, f, int.MaxValue); // 有同名冲突时逐个询问
        });
    }

    /// <summary>所有栅栏都卷起了？菜单用它决定显示“全部卷起”还是“全部展开”。</summary>
    public bool AllFencesRolled => _fences.Count > 0 && _fences.TrueForAll(f => f.Model.RolledUp);

    /// <summary>把所有栅栏卷起或展开。</summary>
    public void SetAllRolled(bool rolled)
    {
        if (!WindowsBuilt) return;
        foreach (var f in _fences) f.SetRolled(rolled);
        ScheduleSave();
    }

    /// <param name="at">Where they were dropped; null = beside the fence.</param>
    public void ReleaseToDesktop(IReadOnlyList<string> names, POINT? at, FenceWindow from)
    {
        List<string> stuck = [];
        _history.Record(L.T("Remove from fence"), () => stuck = Release(names, at is { } p
            ? new FenceSlots(p.X - _space.Spacing.X / 2, p.Y - _space.Spacing.Y / 3, 1, Monitors.Of(from.Body).WorkArea)
            : SlotsBeside(from)));
        ReportInUse(stuck, from.Hwnd);
    }

    /// <summary>
    /// Takes items out of their fences. A file that is open in another program stays in its fence, rather than
    /// becoming an invisible, unclaimed stored file; returns those.
    /// </summary>
    private List<string> Release(IReadOnlyList<string> names, FenceSlots slots)
    {
        var (back, stuck) = _space.ReturnToDesktop(names);
        foreach (var n in names.Concat(back).Except(stuck, StringComparer.OrdinalIgnoreCase)) Document.Release(n);
        _parking.PlaceWhenListed(back, slots);
        _space.NotifyChanged();
        return stuck;
    }

    /// <summary>Never underneath the fence, where the icons would be hidden.</summary>
    private FenceSlots SlotsBeside(FenceWindow f)
    {
        var work = Monitors.Of(f.Body).WorkArea;
        int x = f.Body.Right + _space.Spacing.X < work.Right ? f.Body.Right + 12 : f.Body.X - _space.Spacing.X - 12;
        return new FenceSlots(x, f.Body.Y, 1, work);
    }

    /// <summary>Desktop slots that reproduce the fence's layout.</summary>
    private FenceSlots SlotsOf(FenceWindow f)
    {
        var first = f.Metrics.Cell(0, 0);
        return new FenceSlots(f.Body.X + first.X, f.Body.Y + first.Y, Math.Max(1, (f.Body.W - 2 * first.X) / Math.Max(1, _space.Spacing.X)), Monitors.Of(f.Body).WorkArea);
    }

    private static void ReportInUse(IReadOnlyList<string> stuck, nint owner)
    {
        if (stuck.Count == 0) return;
        Native.MessageBoxW(owner,
            L.T("{0} item(s) are open in another program and stay in the fence for now:\n\n{1}\n\nClose them, then try again.",
                stuck.Count, string.Join("\n", stuck.Select(Path.GetFileName))),
            "OpenFences", Native.MB_ICONINFORMATION);
    }

    private static void ReportNotReplaced(IReadOnlyList<string> files) => Native.MessageBoxW(0,
        L.T("{0} file(s) stay on the desktop, because the old or the new one is open in another program:\n\n{1}\n\nClose it, then try again.",
            files.Count, string.Join("\n", files.Select(Path.GetFileName))),
        "OpenFences", Native.MB_ICONINFORMATION | Native.MB_SETFOREGROUND);

    private ItemSortKey SortKey(string n)
    {
        bool dir = Directory.Exists(n);
        return new ItemSortKey(_space.Find(n)?.DisplayName ?? Path.GetFileName(n), dir, dir ? "" : Path.GetExtension(n), File.GetLastWriteTimeUtc(n));
    }

    /// <summary>Sorts a fence once, or sets a portal's lasting order. Free: no sorting — the user drags the order.</summary>
    public void SortBy(FenceWindow f, SortMode mode)
    {
        if (f.Model.IsPortal)
        {
            f.Model.Sort = mode;
            var portal = Portals.Of(f.Model);
            if (mode == SortMode.Free)
            {
                // 首次进入自由排列：把当前屏幕上的顺序作为起点，用户拖过之后才偏离它。
                if (f.Model.FreeOrder.Count == 0)
                    f.Model.FreeOrder = [.. (portal?.Items ?? []).Select(i => i.ParsingName)];
                portal?.SetFreeOrder(f.Model.FreeOrder);
            }
            portal?.SetSort(mode);
            ScheduleSave();
            return;
        }
        if (mode == SortMode.Free)
        {
            f.Model.Sort = mode; // 普通栅栏本就不自动排序：只记下模式，让菜单能勾选当前状态
            ScheduleSave();
            return;
        }
        f.Model.Sort = mode;
        _history.Record(L.T("Sort"), () => f.Model.Items.Reorder(ItemSorter.Sort(f.Model.Items, SortKey, mode, foldersFirst: false)));
        _space.NotifyChanged();
    }

    /// <summary>一键整理：按指定方式把所有栅栏排齐一次（文件夹栅栏改为该排序方式）。</summary>
    public void SortAll(SortMode mode)
    {
        if (!WindowsBuilt || mode == SortMode.Free) return;
        _history.Record(L.T("Sort"), () =>
        {
            foreach (var f in _fences)
            {
                f.Model.Sort = mode;
                if (f.Model.IsPortal) Portals.Of(f.Model)?.SetSort(mode);
                else f.Model.Items.Reorder(ItemSorter.Sort(f.Model.Items, SortKey, mode, foldersFirst: false));
            }
        });
        _space.NotifyChanged();
        ScheduleSave();
    }

    /// <summary>
    /// 自由排列的门户：项目被拖到栅栏内的新位置后，更新并保存用户的顺序。
    /// </summary>
    /// <param name="index">插入位置，按当前显示顺序计算。</param>
    public void ReorderPortal(FenceWindow f, IReadOnlyList<string> names, int index)
    {
        if (f.Model.Sort != SortMode.Free || names.Count == 0) return;
        var portal = Portals.Of(f.Model);
        if (portal is null) return;
        var current = portal.Items.Select(i => i.ParsingName).ToList();
        var moving = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var dragged = current.Where(moving.Contains).ToList();
        if (dragged.Count == 0) return;
        var rest = current.Where(n => !moving.Contains(n)).ToList();
        // 插入位置是按显示项目算的；被拖的项目移走后，空位要减去它们中排在插入点前面的个数。
        int before = current.Take(Math.Clamp(index, 0, current.Count)).Count(moving.Contains);
        rest.InsertRange(Math.Clamp(index - before, 0, rest.Count), dragged);
        if (rest.SequenceEqual(current, StringComparer.OrdinalIgnoreCase)) return; // 拖回了原处，什么都没变
        f.Model.FreeOrder = [.. rest];
        portal.SetFreeOrder(rest);
        ScheduleSave();
    }

    /// <summary>Returns the item's new path when it is known already.</summary>
    public string? RenameItem(DesktopItem item, string newName, nint hwnd)
    {
        var renamed = ShellOps.Rename(item.Pidl, newName, hwnd);
        if (renamed is null) { Log.Info($"Rename of '{item.DisplayName}' was rejected by the shell."); return null; }
        _history.MarkStale();
        // Desktop items: the resulting SHCNE_RENAMEITEM keeps fence membership in sync. Stored items are
        // updated right away (file-system notifications are not reliable on every machine).
        string? now = ShellOps.ParsingName(renamed);
        if (item.Stored && now is not null && !now.Equals(item.ParsingName, StringComparison.OrdinalIgnoreCase))
        {
            // The shell sometimes delivers the notification before Rename returns: then the entry has its new
            // name already, and must stay as it is.
            _space.Rename(item.ParsingName, now, keepIcon: true);
            _space.Save();
            _space.Rescan();
            _space.NotifyChanged();
        }
        return now;
    }

    /// <summary>What <see cref="Undo"/> would take back; null = nothing.</summary>
    public string? UndoLabel => _history.Next;

    /// <summary>Ctrl+Z: only if it is clear what that means. The menus say what they undo.</summary>
    public void UndoByKey()
    {
        if (!_history.IsStale) Undo();
    }

    public void Undo()
    {
        if (!WindowsBuilt || _history.Next is null) return;
        List<string> stuck = [], shown = [];
        bool CanReturn(string p)
        {
            if (!DesktopStorage.Exists(p) && _space.Find(p) is null) return false;
            if (!_adoption.IsShownByPortal(p)) return true;
            shown.Add(p);
            return false;
        }
        _history.Undo(CanReturn, names =>
            stuck = Release(names, _fences.Find(f => f.Model == Document.OwnerOf(names[0])) is { } from ? SlotsBeside(from) : new FenceSlots(0, 0, 1, Monitors.Primary.WorkArea)));
        foreach (var m in Document.Fences.Where(m => !_fences.Exists(f => f.Model == m)).ToList()) AddWindow(m);
        _space.NotifyChanged();
        OnItemsAdopted();
        if (shown.Count > 0) _adoption.ExplainPortalFolders(shown);
        ReportInUse(stuck, 0);
    }

    // ---- fences -----------------------------------------------------------------------------

    /// <param name="at">Null: near the top right corner of the primary monitor. Explorer fills icons from the top left.</param>
    private FenceModel NewModel(string title, string? folder, RectI? at)
    {
        var mon = Monitors.Primary;
        var body = at ?? DefaultBody(mon, _fences.Count);
        if (at is not null) mon = Monitors.Of(body);
        var clamped = Placement.Clamp(body, mon.WorkArea);
        // Stored relative to the primary monitor's work area, and the origin it was measured against is
        // recorded with it: see Placement.
        var primaryWa = Monitors.Primary.WorkArea;
        Document.PrimaryWorkArea = primaryWa;
        return new FenceModel
        {
            Title = title, FolderPath = folder, Bounds = Placement.ToRelative(clamped, primaryWa),
            Monitor = mon.Device, MonitorWorkArea = mon.WorkArea, Dpi = mon.Dpi,
            ShortcutArrows = Document.ShortcutArrowsDefault, Page = Document.CurrentPage
        };
    }

    /// <summary>
    /// Where a fence with no place of its own goes: near the top right of the primary monitor, stepped so
    /// that several of them do not lie on top of each other. The place a newly made fence gets, and the
    /// place a fence lands in when the arrangement in force has no entry for it.
    /// </summary>
    private static RectI DefaultBody(MonitorDesc mon, int index)
    {
        int Px(int v) => (int)(v * mon.Dpi / 96);
        int step = Px(28) * (index % 8);
        return new RectI(mon.WorkArea.Right - Px(380 + 24) + step, mon.WorkArea.Y + Px(24) + step, Px(380), Px(280));
    }

    /// <summary>Where a fence goes on the monitors there are now. Its saved place stays as it is, for when its monitor comes back.</summary>
    internal (RectI Body, uint Dpi) Locate(FenceModel m)
    {
        var monitors = Monitors.All;
        // The stored bounds are relative to the primary monitor's work area, so they mean the same thing
        // whatever the topology: measure them against the primary work area of this session, then pick the
        // monitor by name, then by where that lands, then fall back to the primary one.
        var primaryWa = monitors.FirstOrDefault(x => x.Primary)?.WorkArea ?? monitors[0].WorkArea;
        var mon = Placement.PickMonitor(m.Monitor, m.Bounds, Document.PrimaryWorkArea, m.MonitorWorkArea, monitors);
        return (Placement.Restore(m.Bounds, Document.PrimaryWorkArea, m.MonitorWorkArea, m.Dpi, mon, primaryWa), mon.Dpi);
    }

    private FenceWindow AddWindow(FenceModel m)
    {
        var (body, dpi) = Locate(m);
        var f = new FenceWindow(this, m, body, dpi);
        _fences.Add(f);
        Portals.Open(m);
        if (!FencesVisible || m.Page != Document.CurrentPage) Native.ShowWindow(f.Hwnd, Native.SW_HIDE);
        return f;
    }

    /// <param name="near">Put it beside this fence.</param>
    private FenceWindow AddFence(string title, string? folder, FenceWindow? near)
    {
        var m = NewModel(title, folder, near is not null && _fences.Contains(near) ? Beside(near) : null);
        Document.Fences.Add(m);
        ScheduleSave();
        if (!FencesVisible) SetFencesVisible(true);
        var f = AddWindow(m);
        SettleOverlaps(); // 新建的栅栏不能压在别的栅栏上
        return f;
    }

    private static RectI Beside(FenceWindow f)
    {
        var (b, work, gap) = (f.Body, Monitors.Of(f.Body).WorkArea, f.Metrics.Px(8));
        return b.Right + gap + b.W <= work.Right ? b with { X = b.Right + gap }
            : b.X - gap - b.W >= work.X ? b with { X = b.X - gap - b.W }
            : b with { Y = Math.Min(b.Bottom + gap, work.Bottom - b.H) };
    }

    public void CreateFence(FenceWindow? near = null) => AddFence(L.T("Fence {0}", Document.Fences.Count + 1), null, near).BeginRenameFence();

    /// <summary>Asks for a folder and adds a portal fence that shows it.</summary>
    public void CreatePortal(FenceWindow? near = null) => _ = Portals.ChooseAsync((folder, name) => AddFence(name, folder, near));

    public void ChangePortalFolder(FenceWindow f) => _ = Portals.ChooseAsync((folder, name) =>
    {
        if (!_fences.Contains(f) || f.Model.FolderPath is not { } old || folder.Equals(old, StringComparison.OrdinalIgnoreCase)) return;
        bool ownTitle = f.Model.Title != Path.GetFileName(old) && (Portals.Of(f.Model)?.FolderPidl is not { } p || f.Model.Title != ShellOps.DisplayName(p));
        Portals.Close(f.Model);
        f.Model.FolderPath = folder;
        if (!ownTitle) f.Model.Title = name;
        Portals.Open(f.Model);
        ScheduleSave();
        f.OnItemsChanged();
    });

    /// <summary>Items return to the desktop first. A portal has none: its folder and files stay as they are.</summary>
    public void RemoveFence(FenceWindow f)
    {
        List<string> stuck = [];
        _history.Record(L.T("Remove fence"), () =>
        {
            if (!f.Model.IsPortal) stuck = Release(f.Model.Items.ToArray(), SlotsOf(f));
            if (stuck.Count > 0) return; // it keeps them, so nothing is left stored without an owner
            Portals.Close(f.Model);
            Document.Fences.Remove(f.Model);
            _fences.Remove(f);
            _animating.Remove(f);
            _outdated.Remove(f);
            f.Dispose();
            NormalizeCurrentPage();
            ApplyPageVisibility();
            _space.NotifyChanged();
        });
        ReportInUse(stuck, f.Hwnd);
    }

    public void ApplyLookToAll(FenceModel like)
    {
        foreach (var f in _fences)
        {
            (f.Model.Transparency, f.Model.Tint, f.Model.IconSize, f.Model.ShortcutArrows) = (like.Transparency, like.Tint, like.IconSize, like.ShortcutArrows);
            f.OnLookChanged();
        }
        ScheduleSave();
    }

    public void SetFencesVisible(bool visible)
    {
        FencesVisible = visible;
        if (visible)
        {
            _allIconsHidden = false;
            ShowDesktopIcons(true);
            foreach (var f in _fences) f.Touch(); // 重新显示后重新计闲置时间
        }
        _collecting.Paused = !visible || Document.AutoCollectPaused;
        ApplyPageVisibility();
    }

    /// <summary>按总开关与当前桌面分页显示/隐藏每块栅栏的窗口。</summary>
    private void ApplyPageVisibility()
    {
        foreach (var f in _fences)
            Native.ShowWindow(f.Hwnd, FencesVisible && f.Model.Page == Document.CurrentPage ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE);
    }

    /// <summary>显示或隐藏 Explorer 的桌面图标列表。</summary>
    private void ShowDesktopIcons(bool visible)
    {
        nint list = _space.Explorer.ListView;
        if (list != 0) Native.ShowWindow(list, visible ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE);
    }

    /// <summary>双击桌面空白：隐藏/恢复所有图标（隐藏全部栅栏 + Explorer 桌面图标）。</summary>
    public void ToggleDesktopIcons()
    {
        if (!WindowsBuilt) return;
        _allIconsHidden = !_allIconsHidden;
        if (_allIconsHidden)
        {
            SetFencesVisible(false);
            ShowDesktopIcons(false);
        }
        else SetFencesVisible(true);
    }

    /// <summary>桌面空白处的双击（来自低级鼠标钩子的消息）：按设置隐藏或恢复全部图标。</summary>
    public void OnDesktopDoubleClick(nint l)
    {
        if (_space.Ended || !Document.HideIconsOnDoubleClick) return;
        int x = (short)((long)l & 0xFFFF), y = (short)(((long)l >> 16) & 0xFFFF);
        var pt = new POINT(x, y);
        if (!IsDesktopBlankWindow(Native.WindowFromPoint(pt))) return; // 点在栅栏/窗口/图标上
        if (IsDesktopIconAt(pt)) return; // 双击图标是打开它，不是隐藏
        ToggleDesktopIcons();
    }

    /// <summary>该窗口是否就是桌面空白表面（ListView 隐藏时可能是 DefView/Progman/WorkerW）。</summary>
    private bool IsDesktopBlankWindow(nint at)
    {
        if (at == 0) return false;
        var h = _space.Explorer;
        if (DesktopWindows.IsDesktopSurface(at, h)) return true;
        return at == Native.GetParent(h.DefView); // DefView 的宿主（Progman 或 WorkerW）
    }

    private bool IsDesktopIconAt(POINT screen)
    {
        nint list = _space.Explorer.ListView;
        if (list == 0) return false;
        POINT origin = default;
        Native.ClientToScreen(list, ref origin);
        var (spX, spY) = (_space.Spacing.X, _space.Spacing.Y);
        int x = screen.X - origin.X, y = screen.Y - origin.Y;
        foreach (var it in _space.OnDesktop.Values)
        {
            if (Document.IsFenced(it.ParsingName)) continue; // 已收进栅栏的不是桌面图标
            if (x >= it.Position.X && x < it.Position.X + spX && y >= it.Position.Y && y < it.Position.Y + spY) return true;
        }
        return false;
    }

    /// <summary>
    /// Moves the fences to where the arrangement in force puts them, then keeps them from overlapping.
    /// Pinned fences move to their saved place too: a pin means "I am not going to drag this", not
    /// "this must never move". Skipping them would leave the window where the last topology put it while
    /// its saved place says otherwise.
    /// </summary>
    private void Relayout()
    {
        foreach (var f in _fences)
        {
            var (body, dpi) = Locate(f.Model);
            f.SetPlace(body, dpi);
        }
        SettleOverlaps(); // 重锚定可能把几块栅栏算到同一片上，这里排开它们
    }

    /// <summary>
    /// 确保自动排布出来的栅栏互不重叠：启动、远程会话、显示器拓扑变化或新建栅栏时，
    /// 重锚定可能把几块栅栏算到同一片区域。按它们现在所在的显示器分组，在各自的工作区内
    /// 就近挪开；空位不够就网格重排。锁定的栅栏优先留在原位，其他栅栏让开。
    /// 只改窗口位置，不改保存的布局：拓扑恢复后仍能按保存的位置回去。
    /// </summary>
    private void SettleOverlaps()
    {
        if (_fences.Count < 2) return;
        foreach (var group in _fences.Where(f => f.Model.Page == Document.CurrentPage).GroupBy(f => Monitors.Of(f.Body).WorkArea))
        {
            var list = group.ToList();
            if (list.Count < 2) continue;
            // 锁定的栅栏先占位（保留原位），未锁定的再挪开。
            var order = Enumerable.Range(0, list.Count)
                .OrderBy(i => list[i].Model.Locked ? 0 : 1).ThenBy(i => i).ToList();
            var rects = order.ConvertAll(i => list[i].Body);
            var placed = Placement.Separate(rects, group.Key, LayoutGap);
            for (int k = 0; k < order.Count; k++)
            {
                var f = list[order[k]];
                if (placed[k] != f.Body) f.SetPlace(placed[k], f.Dpi);
            }
        }
    }

    /// <summary>Tab: the next fence in reading order gets the keyboard.</summary>
    public void FocusNext(FenceWindow from, bool back)
    {
        var order = _fences.OrderBy(f => f.Body.Y / 100).ThenBy(f => f.Body.X).ToList();
        int i = order.IndexOf(from) + (back ? -1 : 1);
        order[(i + order.Count) % order.Count].FocusByKey();
    }

    // ---- Explorer, monitors, theme ----------------------------------------------------------------

    private bool _reattaching;
    private int _reattachTries, _watchRetryMs = AuditMs;
    private long _watchRetryAt;

    /// <summary>Its parent, Explorer's desktop, is gone. Waits for that to come back.</summary>
    public void OnFenceWindowLost(FenceWindow f)
    {
        if (_space.Ended || _reattaching || !_fences.Contains(f)) return;
        _collecting.Disarm(); // until the new Explorer has a complete desktop again
        Arm(TimerReattach, 1000);
    }

    public void Reattach()
    {
        _space.Explorer = DesktopWindows.Find();
        if (!Explorer.IsValid)
        {
            if (++_reattachTries < 30) Arm(TimerReattach, 1000);
            return;
        }
        _reattachTries = 0;
        bool any = false;
        _reattaching = true; // our own DestroyWindow must not be mistaken for losing the desktop
        try
        {
            foreach (var f in _fences)
            {
                if (f.Hwnd != 0 && Native.GetParent(f.Hwnd) == Explorer.DefView) continue; // already home
                f.Reattach();
                if (!FencesVisible || f.Model.Page != Document.CurrentPage) Native.ShowWindow(f.Hwnd, Native.SW_HIDE);
                any = true;
            }
        }
        finally { _reattaching = false; }
        if (_allIconsHidden) ShowDesktopIcons(false); // Explorer 重新启动后把隐藏的桌面图标再藏起来
        Native.KillTimer(_host, TimerReattach);
        _hook.Watch(Explorer);
        RenewWatchers(onlyFailed: false);
        foreach (var p in Portals.All) p.Reconnect();
        if (!any) return;
        _collecting.StartArming();
        _parking.ForgetAll(); // a fresh Explorer re-lays out icons
        RequestRefresh();
    }

    /// <summary>Explorer may not take registrations yet right after it started: the audit tries again, less and less often.</summary>
    private void RenewWatchers(bool onlyFailed)
    {
        bool failed = false, renewed = false;
        foreach (var w in new[] { Watcher, _storageWatcher })
        {
            if (w is null || (onlyFailed && w.IsRegistered)) continue;
            w.Renew();
            if (w.IsRegistered) renewed = true; else failed = true;
        }
        _watchRetryMs = failed ? Math.Min(_watchRetryMs * 2, 300_000) : AuditMs;
        _watchRetryAt = Environment.TickCount64 + (failed ? _watchRetryMs : 0);
        if (renewed) RequestRefresh(); // for what happened in between
    }

    /// <summary>Call for every message that can mean a change of monitors, scaling or the taskbar; most don't.</summary>
    public void OnMonitorsMayHaveChanged()
    {
        var before = Monitors.All;
        var kindBefore = _sessionKind;
        Monitors.Changed();
        _sessionKind = Monitors.SessionKind;
        bool topologyChanged = !before.SequenceEqual(Monitors.All);
        if (!topologyChanged && _sessionKind == kindBefore) return;
        // 显示器组合变了：布局方案是手动切换的快照，这里不自动换方案，只按新拓扑重排。
        Relayout(); // 换方案/会话切换时固定的栅栏也要移动
        _ = UpdateWallpaperAsync();
        _parking.ForgetAll();
        RequestRefresh();
    }

    /// <summary>The user has put a fence somewhere: that is its place from now on. A pinned fence keeps its saved place.</summary>
    public void CapturePlacement(FenceWindow f)
    {
        if (f.Model.Locked) return;
        var mon = Monitors.Of(f.Body);
        if (mon.Dpi != f.Dpi) // on another monitor it stays as large as it looks
        {
            float scale = mon.Dpi / (float)f.Dpi;
            f.SetPlace(f.Body with { W = (int)MathF.Round(f.Body.W * scale), H = (int)MathF.Round(f.Body.H * scale) }, mon.Dpi);
        }
        // Stored relative to the primary monitor's work area, and the origin it was measured against is
        // recorded with it: see Placement.
        var primaryWa = Monitors.Primary.WorkArea;
        Document.PrimaryWorkArea = primaryWa;
        (f.Model.Bounds, f.Model.Monitor, f.Model.MonitorWorkArea, f.Model.Dpi) =
            (Placement.ToRelative(f.Body, primaryWa), mon.Device, mon.WorkArea, mon.Dpi);
        ScheduleSave();
    }

    // ---- 布局方案：手动切换的快照 --------------------------------------------------------

    /// <summary>当前生效方案的 key（Profiles 的键）；旧数据或首次运行时为空。</summary>
    private string? ActiveProfileKey()
    {
        if (Document.ActiveProfile is { } key && Document.Profiles.ContainsKey(key)) return key;
        string kind = Monitors.SessionKind;
        return Document.Profiles.ContainsKey(kind) ? kind : null;
    }

    /// <summary>当前生效方案的 key，供托盘的方案菜单用。</summary>
    public string? CurrentProfileKey => ActiveProfileKey();

    /// <summary>所有布局方案（按保存顺序），供托盘的方案菜单列出。</summary>
    public IEnumerable<(string Key, LayoutProfile Profile)> Profiles => Document.Profiles.Select(p => (p.Key, p.Value));

    /// <summary>方案在菜单里显示的名字；旧数据里按会话类型分的方案没有名字，用默认称呼。</summary>
    public static string ProfileTitle(string key, LayoutProfile profile) =>
        !string.IsNullOrWhiteSpace(profile.Name) ? profile.Name
        : key == "rdp" ? L.T("Remote desktop") : L.T("Local desktop");

    /// <summary>把一块栅栏现在的状态做成快照。</summary>
    private static FenceGeometry Snapshot(FenceModel m) => new()
    {
        Bounds = m.Bounds, Monitor = m.Monitor, MonitorWorkArea = m.MonitorWorkArea, Dpi = m.Dpi,
        Page = m.Page, RolledUp = m.RolledUp,
    };

    /// <summary>当前生效的方案；没有就建一套（把现在的排布作为第一套快照）。</summary>
    private LayoutProfile CurrentProfile()
    {
        var key = ActiveProfileKey();
        if (key is not null && Document.Profiles.TryGetValue(key, out var known)) return known;
        key = SelectProfile();
        Document.ActiveProfile = key;
        return Document.Profiles[key];
    }

    /// <summary>
    /// 布局方案是手动切换的快照：不再按显示器组合自动匹配或自动新建。
    /// 有生效方案就用它；旧数据里按会话类型分的方案（键 "console"/"rdp"）直接沿用；
    /// 一套都没有时，把当前排布保存成第一套方案。
    /// </summary>
    private string SelectProfile()
    {
        if (ActiveProfileKey() is { } activeKey) return activeKey;
        string kind = Monitors.SessionKind;
        if (Document.Profiles.ContainsKey(kind)) return kind;

        string newKey = "m-" + Guid.NewGuid().ToString("N")[..10];
        var profile = new LayoutProfile
        {
            Name = NextProfileName(),
            Description = Monitors.Describe(),
            PrimaryWorkArea = Document.PrimaryWorkArea.IsEmpty ? Monitors.Primary.WorkArea : Document.PrimaryWorkArea,
            Updated = DateTime.Now,
        };
        foreach (var m in Document.Fences) profile.Fences[m.Id] = Snapshot(m);
        Document.Profiles[newKey] = profile;
        Document.ActiveProfile = newKey;
        ScheduleSave();
        return newKey;
    }

    private string NextProfileName()
    {
        for (int i = 1; ; i++)
        {
            string name = L.T("Profile {0}", i);
            if (!Document.Profiles.Values.Any(p => p.Name == name)) return name;
        }
    }

    /// <summary>
    /// 把当前方案快照应用到每块栅栏。方案里没有的栅栏按网格摆到主屏，但不写进方案——
    /// 快照只在用户显式保存时更新。
    /// </summary>
    private void ApplyProfile()
    {
        string key = SelectProfile();
        Document.ActiveProfile = key;
        var profile = Document.Profiles[key];

        if (!profile.PrimaryWorkArea.IsEmpty) Document.PrimaryWorkArea = profile.PrimaryWorkArea;
        foreach (var m in Document.Fences)
            if (profile.Fences.TryGetValue(m.Id, out var g))
            {
                (m.Bounds, m.Monitor, m.MonitorWorkArea, m.Dpi) = (g.Bounds, g.Monitor, g.MonitorWorkArea, g.Dpi);
                if (g.Page is { } page) m.Page = Math.Clamp(page, 0, Math.Max(0, Document.Pages.Count - 1));
                if (g.RolledUp is { } rolled) m.RolledUp = rolled;
            }

        var mon = Monitors.Primary;
        var unplaced = Document.Fences.Where(m => !profile.Fences.ContainsKey(m.Id)).ToList();
        if (unplaced.Count == 0) return;
        int Px(int v) => (int)(v * mon.Dpi / 96);
        var sizes = unplaced.ConvertAll(m => new RectI(0, 0,
            m.Bounds.W > 0 ? m.Bounds.W : Px(380), m.Bounds.H > 0 ? m.Bounds.H : Px(280)));
        var placed = Placement.Grid(sizes, mon.WorkArea, LayoutGap);
        for (int i = 0; i < unplaced.Count; i++)
        {
            var m = unplaced[i];
            (m.Bounds, m.Monitor, m.MonitorWorkArea, m.Dpi) =
                (Placement.ToRelative(placed[i], Document.PrimaryWorkArea), mon.Device, mon.WorkArea, mon.Dpi);
        }
        ScheduleSave();
    }

    /// <summary>
    /// 只把窗口挪到 Model 记录的位置，不自动推开重叠的栅栏：
    /// 快照里本来就可能是重叠排布，切回去要一模一样。
    /// </summary>
    private void RelayoutExact()
    {
        foreach (var f in _fences)
        {
            var (body, dpi) = Locate(f.Model);
            f.SetPlace(body, dpi);
            f.SyncRolled();
        }
    }

    /// <summary>手动切换到另一套方案快照。</summary>
    public void SwitchProfile(string key)
    {
        if (!WindowsBuilt || !Document.Profiles.ContainsKey(key)) return;
        Document.ActiveProfile = key;
        ApplyProfile();
        RelayoutExact();
        NormalizeCurrentPage();
        ApplyPageVisibility();
        ScheduleSave();
    }

    /// <summary>把当前排布另存为一套新方案并切换过去。</summary>
    public void SaveAsNewProfile()
    {
        if (!WindowsBuilt) return;
        var source = CurrentProfile();
        string key = "m-" + Guid.NewGuid().ToString("N")[..10];
        var profile = new LayoutProfile
        {
            Name = NextProfileName(),
            Description = Monitors.Describe(),
            PrimaryWorkArea = source.PrimaryWorkArea.IsEmpty ? Document.PrimaryWorkArea : source.PrimaryWorkArea,
            Updated = DateTime.Now,
        };
        foreach (var m in Document.Fences) profile.Fences[m.Id] = Snapshot(m);
        Document.Profiles[key] = profile;
        Document.ActiveProfile = key;
        ScheduleSave();
    }

    /// <summary>删除当前方案（只剩一套时不允许），并切到剩下的第一套。</summary>
    public void DeleteCurrentProfile()
    {
        if (!WindowsBuilt || Document.Profiles.Count <= 1 || ActiveProfileKey() is not { } key) return;
        Document.Profiles.Remove(key);
        Document.ActiveProfile = Document.Profiles.Keys.First();
        ApplyProfile();
        RelayoutExact();
        NormalizeCurrentPage();
        ApplyPageVisibility();
        ScheduleSave();
    }

    /// <summary>
    /// 把当前排布写入当前方案（覆盖旧快照）。这是快照的唯一更新入口：
    /// 栅栏移动、新建都不会自动改方案。
    /// </summary>
    public void SaveArrangementForThisSession()
    {
        if (!WindowsBuilt) return;
        var profile = CurrentProfile();
        profile.Description = Monitors.Describe();
        profile.PrimaryWorkArea = Document.PrimaryWorkArea;
        profile.Updated = DateTime.Now;
        profile.Fences.Clear();
        foreach (var m in Document.Fences) profile.Fences[m.Id] = Snapshot(m);
        ScheduleSave();
    }

    // ---- 桌面分页：多页栅栏 -----------------------------------------------------------------

    /// <summary>分页配置或分页快捷键变化时调用（AppHost 重新注册全局热键，设置窗口刷新）。</summary>
    public event Action? PagesChanged;

    /// <summary>全部页码（0 起，升序）：即文档里配置的分页（至少 1 页，最多 9 页）。</summary>
    public List<int> Pages => Enumerable.Range(0, Math.Max(1, Document.Pages.Count)).ToList();

    public int CurrentPage => Document.CurrentPage;

    /// <summary>某一页实际生效的切换快捷键。</summary>
    public string PageHotkey(int page) => Document.HotkeyFor(page);

    /// <summary>是否还能新增分页（最多 <see cref="LayoutDocument.MaxPages"/> 页）。</summary>
    public bool CanAddPage => Document.Pages.Count < LayoutDocument.MaxPages;

    private void NormalizeCurrentPage()
    {
        if (Document.CurrentPage < 0 || Document.CurrentPage >= Document.Pages.Count) Document.CurrentPage = 0;
    }

    /// <summary>添加一个空分页并返回其页码；已达上限时返回 -1。</summary>
    public int AddPage()
    {
        if (!WindowsBuilt || !CanAddPage) return -1;
        Document.Pages.Add(new PageModel());
        NormalizeCurrentPage();
        ScheduleSave();
        PagesChanged?.Invoke();
        return Document.Pages.Count - 1;
    }

    /// <summary>
    /// 删除一个分页（第 1 页不能删除）。该页上的栅栏全部搬到第 1 页，
    /// 后面的分页序号依次前移，快照与当前页同步更新。
    /// </summary>
    public void DeletePage(int page)
    {
        if (!WindowsBuilt || page <= 0 || page >= Document.Pages.Count) return;
        foreach (var m in Document.Fences)
            m.Page = m.Page == page ? 0 : m.Page > page ? m.Page - 1 : m.Page;
        // 所有布局方案快照里的页码同样平移，否则切回方案时栅栏会落到不存在的页
        foreach (var (_, profile) in Document.Profiles)
            foreach (var g in profile.Fences.Values)
                if (g.Page is { } p)
                    g.Page = p == page ? 0 : p > page ? p - 1 : p;
        Document.Pages.RemoveAt(page);
        if (Document.CurrentPage == page) Document.CurrentPage = 0;
        else if (Document.CurrentPage > page) Document.CurrentPage--;
        NormalizeCurrentPage();
        ApplyPageVisibility();
        ScheduleSave();
        PagesChanged?.Invoke();
    }

    /// <summary>设置某页的切换快捷键；null 表示恢复默认快捷键。</summary>
    public void SetPageHotkey(int page, string? hotkey)
    {
        if (page < 0 || page >= Document.Pages.Count) return;
        Document.Pages[page].Hotkey = string.IsNullOrWhiteSpace(hotkey) ? null : hotkey;
        ScheduleSave();
        PagesChanged?.Invoke();
    }

    /// <summary>切到另一页：只显示这一页的栅栏（总开关关闭时都不显示）。</summary>
    public void SwitchPage(int page)
    {
        if (!WindowsBuilt || page == Document.CurrentPage || page < 0 || page >= Document.Pages.Count) return;
        Document.CurrentPage = page;
        foreach (var f in _fences) if (f.Model.Page == page) f.Touch();
        ApplyPageVisibility();
        ScheduleSave();
    }

    /// <summary>切到下一页（循环）。</summary>
    public void NextPage()
    {
        if (!WindowsBuilt) return;
        var pages = Pages;
        if (pages.Count <= 1) return;
        SwitchPage(pages[(pages.IndexOf(Document.CurrentPage) + 1) % pages.Count]);
    }

    /// <summary>把栅栏移到某一页；若当前页因此变空了，就切到还有栅栏的页。</summary>
    public void MoveFenceToPage(FenceWindow f, int page)
    {
        if (!WindowsBuilt || f.Model.Page == page || page < 0 || page >= Document.Pages.Count) return;
        f.Model.Page = page;
        NormalizeCurrentPage();
        ApplyPageVisibility();
        ScheduleSave();
    }

    /// <summary>把栅栏移到新的一页，并立刻切到那一页；已到分页上限时不动。</summary>
    public void MoveFenceToNewPage(FenceWindow f)
    {
        if (!WindowsBuilt || !CanAddPage) return;
        int page = AddPage();
        if (page < 0) return;
        f.Model.Page = page;
        Document.CurrentPage = page;
        ApplyPageVisibility();
        ScheduleSave();
    }

    /// <summary>
    /// Puts every fence back on the screen: a grid on the primary monitor's work area. For when a change of
    /// monitors left fences outside the visible area, where no drag can reach them. A fence keeps its size
    /// where that fits and is shrunk where it does not. Pinned fences are moved too: being out of sight is
    /// never what pinning meant to allow.
    /// </summary>
    public void ResetFencePositions()
    {
        var fences = _fences.Where(f => f.Model.Page == Document.CurrentPage).ToList();
        if (fences.Count == 0) return;
        var mon = Monitors.Primary;
        var wa = mon.WorkArea;
        var placed = Placement.Grid(fences.ConvertAll(f => f.Body), wa, LayoutGap);

        Document.PrimaryWorkArea = wa;
        for (int i = 0; i < fences.Count; i++)
        {
            var f = fences[i];
            f.SetPlace(placed[i], mon.Dpi);
            (f.Model.Bounds, f.Model.Monitor, f.Model.MonitorWorkArea, f.Model.Dpi) =
                (Placement.ToRelative(placed[i], wa), mon.Device, mon.WorkArea, mon.Dpi);
        }
        SaveArrangementForThisSession(); // where they are now is where this session keeps them
    }

    public POINT ToParent(POINT screen)
    {
        if (Explorer.DefView != 0) Native.ScreenToClient(Explorer.DefView, ref screen);
        return screen;
    }

    /// <summary>What a moved fence snaps to.</summary>
    public (List<RectI> WorkAreas, List<RectI> Fences) SnapTargets(FenceWindow self) =>
        (Monitors.All.Select(m => m.WorkArea).ToList(), _fences.Where(f => f != self).Select(f => f.VisibleRect).ToList());

    public Task UpdateWallpaperAsync() => UpdateWallpaperAsync(WallpaperComposer.ComposeAsync());

    private async Task UpdateWallpaperAsync(Task<WallpaperImage> composing)
    {
        _composing = composing;
        try
        {
            var img = await composing;
            if (_composing != composing || _space.Ended) return; // a newer one is on its way, or already here
            Renderer.Wallpaper = img;
            InvalidateAll();
        }
        catch (Exception) when (composing == _prefetch.Wallpaper) // begun before Explorer, which knows the wallpaper, was up
        {
            if (_composing == composing) _ = UpdateWallpaperAsync();
        }
        catch (Exception ex) { Log.Error("Wallpaper composition failed; using a plain background", ex); }
    }

    /// <summary>Sets the theme: null = follow Windows, "light" or "dark"; takes effect at once.</summary>
    public void SetTheme(string? preference)
    {
        Document.Theme = preference is "light" or "dark" ? preference : null;
        PopupMenu.FollowTheme();
        if (_renderer is not null) _renderer.Theme = Theme.Resolve(Document.Theme);
        InvalidateAll();
        ScheduleSave();
    }

    /// <summary>Call for every settings change; most have nothing to do with colours.</summary>
    public void OnThemeMayHaveChanged()
    {
        var now = Theme.Resolve(Document.Theme);
        if (_renderer is null || now == _renderer.Theme) return;
        _renderer.Theme = now;
        PopupMenu.FollowTheme();
        InvalidateAll();
    }

    // ---- painting ---------------------------------------------------------------------------

    private static readonly string? s_dumpDir = AppPaths.NonEmpty("OPENFENCES_DUMP");

    public void Paint(FenceView v, FenceWindow to)
    {
        var portal = Portals.Of(to.Model);
        portal?.IconUse.NextFrame();
        Painter.Paint(_canvas, v, (item, size) => Icons.Get(item, size, portal, v.ShortcutArrows));
        _canvas.Present(to.Hwnd);
        if (s_dumpDir is not null) _canvas.Dump(Path.Combine(s_dumpDir, $"fence-{to.Model.Id:N}.bgra"));
    }

    private void OnIconChanged(string path)
    {
        foreach (var f in _fences) if (f.Model.IsPortal ? Portals.Of(f.Model)?.Contains(path) == true : f.Model.Items.Contains(path)) Invalidate(f);
        LogStartIfComplete();
    }

    private void Invalidate(FenceWindow f)
    {
        if (_outdated.Count == 0) Arm(TimerRender, 10);
        _outdated.Add(f);
    }

    public void InvalidateAll() => _fences.ForEach(Invalidate);

    public void Animate(FenceWindow f)
    {
        if (_animating.Count == 0) { _lastTick = Stopwatch.GetTimestamp(); Arm(TimerAnimate, 8); }
        _animating.Add(f);
    }

    public void ScheduleSave() => Arm(TimerSave, 600);

    public void OnTimer(nuint id)
    {
        if (id is not (TimerAnimate or TimerAudit)) Native.KillTimer(_host, id); // the others run once
        switch (id)
        {
            case TimerAnimate:
                long now = Stopwatch.GetTimestamp();
                float seconds = Math.Min(0.05f, (now - _lastTick) / (float)Stopwatch.Frequency);
                _lastTick = now;
                _animating.RemoveWhere(f => !f.Tick(seconds));
                if (_animating.Count == 0) Native.KillTimer(_host, TimerAnimate);
                break;
            case TimerRender:
                var outdated = _outdated.ToList();
                _outdated.Clear();
                foreach (var f in outdated) f.Render();
                break;
            case TimerSave: _space.Save(); break;
            case TimerRefresh:
                _refreshClock.Clear();
                _ = RefreshAsync();
                break;
            case TimerDesktopChanged: _ = RefreshAsync(); break; // new and removed icons, and escaped ones
            case TimerReattach: Reattach(); break;
            case TimerAudit: _ = AuditAsync(); RollUpIdleFences(); break;
            // Only looks again at the files it knows about, unless it still needs a complete list from Explorer.
            case TimerCollect: _ = _collecting.Armed ? _collecting.RunAsync() : RefreshAsync(); break;
            case TimerSlowDrop:
                if (_arrivals.NeedsRefresh()) _ = RefreshAsync();
                else if (_arrivals.LookAgain.SlowMs is > 0 and var ms) Arm(TimerSlowDrop, ms);
                break;
        }
    }

    // ---- end --------------------------------------------------------------------------------

    private bool _shutDown, _stuckAtSessionEnd;

    /// <summary>
    /// Restores a normal desktop: stored items moved back, icons laid out where their fences were,
    /// original folder flags back.
    /// </summary>
    /// <param name="keepStored">
    /// Windows is logging off and OpenFences starts with Windows: leave stored items in storage, so
    /// they don't flash onto the desktop at the next sign-in before OpenFences is running again.
    /// </param>
    /// <param name="sessionEnding">Windows is logging off: no UI may be shown.</param>
    public void Shutdown(bool keepStored = false, bool sessionEnding = false)
    {
        if (_shutDown || _space.Ended) return;
        _shutDown = true;
        _space.End();
        Icons.End();
        _hook.Dispose();
        OpenStorageForExit();

        var slots = _fences.Select(f => (f.Model, Slots: SlotsOf(f))).ToList();
        List<string> stuck = [];
        if (!keepStored) stuck = _space.ReturnAll();
        else
        {
            Log.Info("Session ending: fenced items stay in the storage folder until the next start.");
            if (_space.Storage?.List().Count > 0) AutoStart.ScheduleStorageRestore("fenced files kept in storage over sign-out");
        }
        _stuckAtSessionEnd = sessionEnding && stuck.Count > 0;
        _space.Save(); // fence entries now name desktop paths again: persist before anything else can fail

        // Destroy our child windows *before* blocking on Explorer, so Explorer can never be
        // waiting on a window owned by this (blocked) thread.
        Portals.Dispose();
        _sandboxWatcher?.Dispose();
        foreach (var f in _fences) f.Dispose();
        _fences.Clear();

        _parking.RestoreDesktop(slots.ConvertAll(s => (s.Model.Items.ToArray(), s.Slots)));
        _space.Save();
        // After a normal exit the items have their desktop names again, and the cache written at start-up is
        // better than one with only the icons that happen to have such a name.
        if (keepStored && Icons.ForCache(Document.IsFenced) is { Count: > 0 } icons)
            try { IconCache.Save(StartupPrefetch.IconCachePath, icons); }
            catch (Exception ex) { Log.Error("Saving the icon cache failed", ex); }

        if (stuck.Count > 0 && !sessionEnding)
            Native.MessageBoxW(0,
                L.T("{0} fenced item(s) are open in another program and could not be moved back to the desktop:\n\n{1}\n\nThey are safe in \"{2}\" and stay in their fence. They return to the desktop the next time OpenFences exits.",
                    stuck.Count, string.Join("\n", stuck.Select(Path.GetFileName)), _space.Storage!.Dir),
                "OpenFences", Native.MB_ICONINFORMATION);
    }

    /// <summary>
    /// The end came while StartAsync was still waiting for the storage folder: its files need it now. If it
    /// doesn't open in time, Windows has them returned at the next sign-in.
    /// </summary>
    private void OpenStorageForExit()
    {
        if (_space.Storage is not null) return;
        var opening = _prefetch.Storage;
        DesktopStorage? storage = null;
        try { if (opening.Wait(3_000)) storage = opening.Result; }
        catch (AggregateException ex) { Log.Error("Opening the storage folder failed", ex); }
        if (!opening.IsCompletedSuccessfully) AutoStart.ScheduleStorageRestore("ended while starting");
        OpenStorage(storage); // brings the layout in line before files return, or some would come back as "x (2)"
    }

    /// <summary>Puts stored items back on the desktop after <see cref="Shutdown"/> kept them (log-off cancelled).</summary>
    public void ReleaseStorage()
    {
        var stuck = _space.ReturnAll();
        _space.Save();
        ReportInUse(stuck, 0);
    }

    /// <summary>
    /// WM_ENDSESSION(TRUE): editors that still held fenced documents at WM_QUERYENDSESSION have closed
    /// them by now, so retry. Anything still stuck is moved back by a RunOnce entry at the next sign-in.
    /// </summary>
    public void FinishSessionEnd()
    {
        if (!_stuckAtSessionEnd) return;
        var stuck = _space.ReturnAll();
        _space.Save();
        if (stuck.Count > 0) AutoStart.ScheduleStorageRestore("files still in use at sign-out");
    }

    /// <summary>
    /// Last-chance restore from an unhandled exception on an arbitrary thread: touches no windows,
    /// moves stored files back and asks Explorer (via the bridge thread) to restore icons and flags.
    /// </summary>
    public void EmergencyRestore()
    {
        if (_space.Ended) return;
        _space.End(); // waits for a move that is under way on the UI thread; stops any further one
        // Independent steps: a failure in one never skips the next.
        void Try(string step, Action run)
        {
            try { run(); }
            catch (Exception ex) { Log.Error($"Emergency restore: {step} failed", ex); }
        }
        List<(FenceModel Model, FenceSlots Slots)> slots = [];
        Try("opening the storage folder", OpenStorageForExit);
        Try("reading fence geometry", () => slots = _fences.ToArray().Select(f => (f.Model, SlotsOf(f))).ToList());
        Try("moving stored items back", () => { if (_space.ReturnAll().Count > 0) AutoStart.ScheduleStorageRestore("files still in use after a crash"); });
        _space.Save();
        Try("restoring the desktop", () => _parking.RestoreDesktop(slots.ConvertAll(s => (s.Model.Items.ToArray(), s.Slots))));
        _space.Save();
    }

    public void Dispose()
    {
        Shutdown();
        Watcher?.Dispose();
        _storageWatcher?.Dispose();
        _loader.Dispose();
        _bridge.Dispose();
        _guides.Dispose();
        _desktopClick.Dispose();
        _canvas.Dispose();
        _renderer?.Dispose(); // not the property: it throws again if creating the renderer failed
    }
}
