using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Shell;

namespace OpenFences.Fences;

internal sealed partial class FenceWindow : IDropHandler
{
    /// <summary>Where the dragged items come from, which decides who moves them.</summary>
    private enum DropKind
    {
        None,
        /// <summary>This or another fence: only the layout changes.</summary>
        Fence,
        /// <summary>Icons on the desktop: OpenFences stores them.</summary>
        Desktop,
        /// <summary>Anything else: the shell copies, moves or links it into the storage folder.</summary>
        Outside,
        /// <summary>This fence is a portal: the shell puts it into the portal's folder.</summary>
        Portal,
    }

    private DropKind _dropKind;
    private List<string> _dropNames = [];
    private nint _dropData;
    private DesktopDropForwarder? _portalDrop;
    /// <summary>Files dropped onto a folder icon inside this fence go into that folder, not into the fence.</summary>
    private DesktopDropForwarder? _folderDrop;
    private string? _folderDropDir;
    private bool _outsideIn; // the storage-folder target is currently entered
    private bool _freeReorder; // 自由排列：本次拖入是本门户自己的项目，放下时重排顺序而不是搬动文件

    // ---- dragging items out ---------------------------------------------------------------------

    private void StartItemDrag()
    {
        var items = SelectedItems();
        if (items.Count == 0) return;
        nint data = ShellOps.GetDataObject(items.ConvertAll(i => i.Pidl), Hwnd);
        if (data == 0) return;
        try
        {
            if (Model.IsPortal) DragFromPortal(data);
            else DragFromFence(data, items.ConvertAll(i => i.ParsingName));
        }
        finally { Marshal.Release(data); }
    }

    private void DragFromFence(nint data, List<string> names)
    {
        var source = new FenceDropSource(effect => IsOverBareDesktop(data, effect));
        var drag = _mgr.Drag = new FenceManager.OwnDrag();
        int hr;
        try { hr = Drag(data, source); }
        finally { _mgr.Drag = null; }
        if (source.ReleasedOnDesktop)
        {
            Native.GetCursorPos(out var at);
            _mgr.ReleaseToDesktop(names, at, this);
        }
        else if (hr == Native.DRAGDROP_S_DROP && !drag.Taken) _mgr.OnShellWork(Model, names);
    }

    /// <summary>
    /// A plain shell drag, as from a folder window: Explorer moves or copies the files wherever they are
    /// dropped, the desktop included. The returned effect is ignored: this side never deletes anything.
    /// </summary>
    private void DragFromPortal(nint data)
    {
        // A sandbox must not put files on the real desktop, so there (only) the release is cancelled.
        int hr = Drag(data, AppPaths.Sandbox ? new FenceDropSource(effect => IsOverBareDesktop(data, effect)) : null);
        if (hr == Native.DRAGDROP_S_DROP) _mgr.OnShellWork(Model, []);
    }

    private int Drag(nint data, FenceDropSource? source)
    {
        nint src = source?.AsPointer() ?? 0;
        try { return Native.SHDoDragDrop(Hwnd, data, src, DropEffect.Copy | DropEffect.Move | DropEffect.Link, out _); }
        finally { if (src != 0) Marshal.Release(src); }
    }

    private bool IsOverBareDesktop(nint data, uint lastEffect)
    {
        Native.GetCursorPos(out var at);
        if (!DesktopWindows.IsDesktopSurface(Native.WindowFromPoint(at), _mgr.Explorer)) return false;
        if (AppPaths.Sandbox) return true; // never let Explorer drop a sandbox file on the real desktop
        bool described = ShellOps.TryReadDropDescription(data, out int image, out string insert);
        return DropTargetClassifier.IsBareDesktopRelease(true, DesktopWindows.HasDropHighlightedItem(_mgr.Explorer.ListView), lastEffect,
            image, described ? insert : null, ShellOps.DesktopDisplayName());
    }

    // ---- dropping items here --------------------------------------------------------------------

    private int InsertionIndex(POINT at) => Metrics.InsertionIndex(at.X - Body.X, at.Y - Body.Y, (int)MathF.Round(_scroll));

    uint IDropHandler.DragEnter(nint data, uint keys, POINT at, uint allowed)
    {
        _dropNames = ShellOps.NamesFromDataObject(data);
        _dropData = data; // DragOver gets no data object, but entering a folder target mid-drag needs one
        if (Model.RolledUp) Peek(true);
        uint effect;
        if (Model.IsPortal)
        {
            _dropKind = DropKind.Portal;
            // 自由排列：把本门户的项目拖回门户内是重排顺序，不转发给文件夹目标，也不搬动文件。
            if (Model.Sort == SortMode.Free && IsOwnDrop(keys))
            {
                _freeReorder = true;
                return ShowDrop(keys, at, DropEffect.Move);
            }
            // Over a subfolder icon inside the portal: the shell puts the file into that folder.
            string? dir = FolderPathAt(at);
            _folderDropDir = dir;
            if (dir is not null)
            {
                _folderDrop = new DesktopDropForwarder { TargetDir = dir };
                effect = _folderDrop.DragEnter(data, keys, at, allowed);
                if (effect != DropEffect.None) return ShowDrop(keys, at, effect);
                _folderDrop = null; _folderDropDir = null; // that folder refuses it: the portal takes it instead
            }
            _portalDrop = PortalTarget(); // null: don't make the shell look for a missing folder
            effect = _portalDrop?.DragEnter(data, keys, at, allowed) ?? DropEffect.None;
        }
        else
        {
            _dropKind = _mgr.Drag is not null ? DropKind.Fence
                : _dropNames.Count > 0 && _dropNames.TrueForAll(_mgr.IsDesktopItem) ? DropKind.Desktop : DropKind.Outside;
            // Over a folder icon: the shell does the job into that folder, as in Explorer.
            string? dir = FolderPathAt(at);
            _folderDropDir = dir;
            if (dir is not null)
            {
                _folderDrop = new DesktopDropForwarder { TargetDir = dir };
                effect = _folderDrop.DragEnter(data, keys, at, allowed);
                if (effect != DropEffect.None) return ShowDrop(keys, at, effect);
                _folderDrop = null; _folderDropDir = null; // that folder refuses it: the fence takes it instead
            }
            return ShowDrop(keys, at, EnterFence(data, keys, at, allowed));
        }
        return ShowDrop(keys, at, effect);
    }

    uint IDropHandler.DragOver(uint keys, POINT at, uint allowed) => ShowDrop(keys, at,
        _dropKind == DropKind.None ? DropEffect.None
            : _freeReorder ? DropEffect.Move // 自由排列重排：不转发给文件夹目标
            : RouteTo(_dropData, keys, at, allowed, FolderPathAt(at)));

    /// <summary>The folder under the mouse, if the drop point is on a folder icon of this fence.</summary>
    private string? FolderPathAt(POINT at)
    {
        var hit = HitScreen(at);
        if (hit.Part != FencePart.Item || hit.Item < 0 || hit.Item >= Items.Count) return null;
        string path = Items[hit.Item].ParsingName;
        if (Directory.Exists(path)) return path;
        // A shortcut to a folder counts as that folder, too.
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            && ShellOps.ReadShortcutTarget(path) is { TargetPath: var target } && Directory.Exists(target))
            return target;
        return null;
    }

    /// <summary>Follows the mouse between the fence and the folder icons in it: the drop goes into the folder under it.</summary>
    private uint RouteTo(nint data, uint keys, POINT at, uint allowed, string? dir)
    {
        if (dir == _folderDropDir) // no crossing: keep the current target
            return _folderDrop is { } f ? f.DragOver(keys, at, allowed)
                : Model.IsPortal ? _portalDrop?.DragOver(keys, at, allowed) ?? DropEffect.None
                : _outsideIn ? _mgr.Outside.DragOver(keys, at, allowed) : DropEffects.ForAdoption(allowed);
        _folderDrop?.DragLeave();
        LeaveFence();
        _folderDropDir = dir;
        _folderDrop = dir is null ? null : new DesktopDropForwarder { TargetDir = dir };
        if (_folderDrop is not null)
        {
            uint eff = _folderDrop.DragEnter(data, keys, at, allowed);
            if (eff != DropEffect.None) return eff;
            _folderDrop = null; _folderDropDir = null; // the folder refuses it: the fence takes it instead
        }
        return EnterFence(data, keys, at, allowed);
    }

    /// <summary>The fence's own drop target: the portal folder, the storage folder for outside files, or plain adoption.</summary>
    private uint EnterFence(nint data, uint keys, POINT at, uint allowed)
    {
        if (Model.IsPortal)
        {
            _portalDrop ??= PortalTarget();
            return _portalDrop?.DragEnter(data, keys, at, allowed) ?? DropEffect.None;
        }
        if (_dropKind != DropKind.Outside) return DropEffects.ForAdoption(allowed);
        _outsideIn = true;
        return _mgr.Outside.DragEnter(data, keys, at, allowed);
    }

    private void LeaveFence()
    {
        if (Model.IsPortal) { _portalDrop?.DragLeave(); return; }
        if (!_outsideIn) return;
        _mgr.Outside.DragLeave();
        _outsideIn = false;
    }

    /// <summary>Marks the fence and the place, and scrolls near the edges.</summary>
    private uint ShowDrop(uint keys, POINT at, uint effect)
    {
        // Items dropped back onto the portal folder they are in already: only Ctrl (make copies) means something.
        // 自由排列除外：拖回门户内是重排，要显示可放置。
        if (_dropKind == DropKind.Portal && _folderDrop is null && IsOwnDrop(keys) && !_freeReorder) effect = DropEffect.None;
        int y = at.Y - Body.Y, near = Metrics.Px(20);
        if (y > Metrics.Title && y < Metrics.Title + near) ScrollBy(-Metrics.Px(12));
        else if (y > Math.Max(Metrics.Title, ShownHeight - near)) ScrollBy(Metrics.Px(12)); // not while it opens under the mouse
        var before = (_view.DropTarget, _view.InsertAt);
        _view.DropTarget = effect != DropEffect.None;
        // a portal is always sorted; a drop onto a folder icon lands in that folder, not between items.
        // 自由排列的门户例外：显示插入位置标记。
        _view.InsertAt = _view.DropTarget && (_freeReorder || (!Model.IsPortal && _folderDrop is null)) ? InsertionIndex(at) : null;
        if (before != (_view.DropTarget, _view.InsertAt)) Render();
        return effect;
    }

    private DesktopDropForwarder? PortalTarget() =>
        Portal is { IsReachable: true } p ? new DesktopDropForwarder { TargetDir = p.Folder, TargetPidl = p.FolderPidl } : null;

    /// <summary>Items dropped onto the folder they are in already: only Ctrl (make copies) means something.</summary>
    private bool IsOwnDrop(uint keys) =>
        (keys & Native.MK_CONTROL) == 0 && Portal is { } portal && _dropNames.Count > 0 && _dropNames.TrueForAll(portal.Contains);

    void IDropHandler.DragLeave()
    {
        LeaveFence();
        _portalDrop?.DragLeave();
        _folderDrop?.DragLeave();
        EndDrop();
    }

    private void EndDrop()
    {
        (_portalDrop, _folderDrop, _folderDropDir, _dropData, _dropKind, _view.DropTarget, _view.InsertAt) =
            (null, null, null, 0, DropKind.None, false, null);
        _outsideIn = false;
        _freeReorder = false;
        if (!_view.Hovered) ClosePeekSoon();
        Render();
    }

    uint IDropHandler.Drop(nint data, uint keys, POINT at, uint allowed)
    {
        if (_freeReorder) // 自由排列：门户内重排，不搬动文件
        {
            int dropIndex = InsertionIndex(at);
            var names = _dropNames;
            EndDrop();
            _mgr.ReorderPortal(this, names, dropIndex);
            return DropEffect.Move;
        }
        // The last DragOver may have been elsewhere: sync the target with the drop point.
        RouteTo(data, keys, at, allowed, FolderPathAt(at));
        var (kind, target, folder, index) = (_dropKind, _portalDrop, _folderDrop, InsertionIndex(at));
        EndDrop();
        switch (kind)
        {
            case DropKind.Fence when folder is null:
                // SAFETY: report DROPEFFECT_NONE. Returning MOVE to Explorer as the drag source would
                // let it perform an "unoptimized move" cleanup and delete the originals.
                if (_mgr.Drag is { } drag) drag.Taken = true;
                _mgr.Move(_dropNames, this, index);
                break;
            case DropKind.Desktop when folder is null:
                _mgr.AdoptFromDesktop(_dropNames, this, index);
                break;
            case DropKind.Outside when folder is null:
                return _mgr.TakeFromOutside(data, this, index, () => _mgr.Outside.Drop(data, keys, at, allowed));
            case DropKind.Fence or DropKind.Desktop or DropKind.Outside when folder is not null:
                // Move or copy the files into the folder under the mouse ourselves, as in Explorer,
                // without the folder's shell drop target (which would pop up the right-drag menu).
                // A fence drag source notices by itself which of its files are gone.
                uint intoFolder = MoveIntoFolder(folder.TargetDir, keys);
                folder.DragLeave(); // we did the move, so release the folder's shell drop target ourselves
                _mgr.OnShellWork(Model, []);
                return intoFolder;
            case DropKind.Portal when folder is not null:
                // Put the file into the subfolder under the mouse ourselves, as in Explorer.
                uint intoSub = MoveIntoFolder(folder.TargetDir, keys);
                folder.DragLeave(); // we did the move, so release the folder's shell drop target ourselves
                _mgr.OnShellWork(Model, []);
                return intoSub;
            case DropKind.Portal when target is not null:
                // Move into the portal's root folder ourselves. Forwarding the drop to the folder's shell
                // drop target pops up the right-drag "Move here / Copy here" menu. A fence drag source
                // notices by itself which of its files are gone: the move posts shell change notifications.
                uint effect = DropEffect.None;
                if (IsOwnDrop(keys)) target.DragLeave();
                else { effect = MoveIntoFolder(target.TargetDir, keys); target.DragLeave(); }
                _mgr.OnShellWork(Model, []);
                return effect;
        }
        return DropEffect.None;
    }

    /// <summary>
    /// Moves or copies the dropped files into the folder under the mouse, the way Explorer does,
    /// without forwarding to the folder's shell drop target (which would pop up the right-drag
    /// "Move here / Copy here / Create shortcuts" menu). Ctrl copies, otherwise the files are moved.
    /// A name collision gets an Explorer-style "name (2).ext" suffix instead of a replace prompt.
    /// </summary>
    private unsafe uint MoveIntoFolder(string? targetFolder, uint keys)
    {
        if (string.IsNullOrEmpty(targetFolder) || _dropNames.Count == 0) return DropEffect.None;
        bool copy = (keys & Native.MK_CONTROL) != 0;
        uint effect = DropEffect.None;
        foreach (string src in _dropNames)
        {
            if (!DesktopStorage.Exists(src)) continue;
            string name = Path.GetFileName(src);
            string dst = Path.Combine(targetFolder, name);
            if (DesktopStorage.Exists(dst)) dst = UniqueNameIn(targetFolder, name);
            bool isDir = Directory.Exists(src);
            string fromStr = src + "\0\0", toStr = dst + "\0\0";
            fixed (char* pFrom = fromStr, pTo = toStr)
            {
                var op = new SHFILEOPSTRUCTW
                {
                    wFunc = copy ? Native.FO_COPY : Native.FO_MOVE,
                    pFrom = pFrom,
                    pTo = pTo,
                    fFlags = (ushort)(Native.FOF_SILENT | Native.FOF_NOCONFIRMATION | Native.FOF_NOERRORUI),
                };
                if (Native.SHFileOperationW(&op) == 0)
                {
                    effect = copy ? DropEffect.Copy : DropEffect.Move;
                    Native.SHChangeNotifyPathNoWait(isDir ? ChangeWatcher.SHCNE_RMDIR : ChangeWatcher.SHCNE_DELETE, src);
                    Native.SHChangeNotifyPathNoWait(isDir ? ChangeWatcher.SHCNE_MKDIR : ChangeWatcher.SHCNE_CREATE, dst);
                }
                else Log.Error($"Could not {(copy ? "copy" : "move")} '{src}' into '{targetFolder}'.");
            }
        }
        if (effect != DropEffect.None) Native.SHChangeNotifyPathNoWait(ChangeWatcher.SHCNE_UPDATEDIR, targetFolder);
        return effect;
    }

    /// <summary>"name (2).ext", "name (3).ext", … — the first name in <paramref name="dir"/> that does not exist yet.</summary>
    private static string UniqueNameIn(string dir, string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
        for (int i = 2; ; i++)
        {
            string p = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!DesktopStorage.Exists(p)) return p;
        }
    }

    // ---- clipboard --------------------------------------------------------------------------------

    private void Paste()
    {
        if (Unreachable || !ShellOps.CanPaste() || Native.OleGetClipboard(out nint data) < 0 || data == 0) return;
        try { if (PasteFrom(data)) Native.OleSetClipboard(0); }
        finally { Marshal.Release(data); }
    }

    /// <summary>Puts copied or cut files after the item with the focus. True: they were cut, and can't be pasted again.</summary>
    internal bool PasteFrom(nint data)
    {
        bool cut = ShellOps.IsCut(data);
        int index = Selection.Count > 0 && Selection.Focus >= 0 ? Selection.Focus + 1 : Items.Count;
        var names = ShellOps.NamesFromDataObject(data);
        if (!Model.IsPortal && cut && names.Count > 0 && names.TrueForAll(_mgr.IsDesktopItem))
        {
            _mgr.AdoptFromDesktop(names, this, index);
            return true;
        }
        bool taken = false;
        if (Model.IsPortal)
        {
            taken = PortalTarget()?.Paste(data, cut) == true;
            _mgr.OnShellWork(Model, []);
        }
        else _mgr.TakeFromOutside(data, this, index, () => { taken = _mgr.Outside.Paste(data, cut); return DropEffect.None; });
        return taken && cut;
    }
}
