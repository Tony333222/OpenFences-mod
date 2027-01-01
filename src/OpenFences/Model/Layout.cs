using System.Text.Json;
using System.Text.Json.Serialization;
using OpenFences.Core;

namespace OpenFences.Model;

public sealed class FenceModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "New fence";
    /// <summary>
    /// Where the fence is, relative to the top-left corner of the primary monitor's work area (v2).
    /// v1 stored desktop-absolute coordinates, which break when the display topology changes
    /// (remote desktop, docking). LayoutStore.Migrate converts old files on load.
    /// </summary>
    public RectI Bounds { get; set; }
    public string? Monitor { get; set; }
    public RectI MonitorWorkArea { get; set; }
    public uint Dpi { get; set; } = 96;
    public bool RolledUp { get; set; }
    /// <summary>True = the fence is pinned: it can't be moved or resized.</summary>
    public bool Locked { get; set; }
    /// <summary>桌面分页的页码（0 = 第一页）。</summary>
    public int Page { get; set; }
    /// <summary>Desktop-absolute parsing names, in display order.</summary>
    public ItemList Items { get; set; } = [];
    /// <summary>
    /// Icon size in logical pixels; 0 = follow the desktop's icon size;
    /// <see cref="IconSizeList"/> = Windows list view (16 px icons, one column with labels on the right).
    /// </summary>
    public int IconSize { get; set; }
    /// <summary>图标大小选择“Windows 列表模式”时的取值。</summary>
    public const int IconSizeList = -1;
    /// <summary>Windows 列表模式下的图标大小（逻辑像素，随 DPI 缩放）。</summary>
    public const int ListViewIconSize = 16;
    [JsonIgnore]
    public bool IsListView => IconSize == IconSizeList;
    /// <summary>Show the system shortcut arrow on shortcut icons; off = the plain icon.</summary>
    public bool ShortcutArrows { get; set; } = true;
    /// <summary>Mouse click-through: clicks on the content area go to the desktop; the title bar stays usable.</summary>
    public bool ClickThrough { get; set; }
    /// <summary>Background transparency in percent: 0 = solid acrylic, 100 = only icons and labels.</summary>
    public int Transparency { get; set; }
    /// <summary>Non-null = folder portal: the fence shows this folder and <see cref="Items"/> stays empty.</summary>
    public string? FolderPath { get; set; }
    [JsonIgnore]
    public bool IsPortal => FolderPath is not null;
    /// <summary>Display order of a portal.</summary>
    public SortMode Sort { get; set; }
    /// <summary>
    /// 自由排列（Sort = Free）时用户拖动决定的顺序：门户项目的解析路径，按显示顺序排列。
    /// 不在此表中的新项目（如文件夹里新建的文件）按名称排在后面。普通栅栏不用它。
    /// </summary>
    private List<string> _freeOrder = [];
    public List<string> FreeOrder { get => _freeOrder; set => _freeOrder = value ?? []; }
    /// <summary>Kinds of new desktop items this fence collects.</summary>
    public ItemKinds Collect { get; set; }
    /// <summary>Name patterns of new desktop items this fence collects, see <see cref="NamePattern"/>.</summary>
    public string? CollectPattern { get; set; }
    /// <summary>Inactive for portals: they never take files.</summary>
    [JsonIgnore]
    public CollectRule Rule => IsPortal ? default : new(Collect, CollectPattern);
    /// <summary>"#RRGGBB", or null for the default colour.</summary>
    public string? Tint { get; set; }

    public static int ClampTransparency(int percent) => Math.Clamp(percent, 0, 100);
}

/// <summary>
/// 一个桌面分页的配置。列表中的索引即 <see cref="FenceModel.Page"/>（0 = 第 1 页）。
/// </summary>
public sealed class PageModel
{
    /// <summary>切换到此页的全局快捷键；null = 使用默认快捷键（Ctrl+Shift+页码）。</summary>
    public string? Hotkey { get; set; }
}

/// <summary>
/// 一套布局方案的快照：每块栅栏的位置、大小、所在页与卷起状态。名字、内容与外观属于栅栏本身，
/// 不随方案变化，仍保存在 <see cref="FenceModel"/> 上。方案只在用户显式保存时更新。
/// </summary>
public sealed class LayoutProfile
{
    /// <summary>User-visible name of this arrangement (empty = one of the old session-kind ones).</summary>
    public string Name { get; set; } = "";
    /// <summary>
    /// 旧版记录的显示器组合签名（见 <see cref="Desktop.Monitors.Signature"/>），保留仅为兼容旧数据；
    /// 现在方案只由用户手动切换，不再按显示器组合自动匹配。
    /// </summary>
    public string? Match { get; set; }
    /// <summary>For the user: what the monitors looked like when this arrangement was saved.</summary>
    public string Description { get; set; } = "";
    public DateTime Updated { get; set; }
    /// <summary>The primary monitor's work area the bounds below are measured against.</summary>
    public RectI PrimaryWorkArea { get; set; }
    /// <summary>Keyed by <see cref="FenceModel.Id"/>, so a fence keeps its place when it is renamed or re-sorted.</summary>
    public Dictionary<Guid, FenceGeometry> Fences { get; set; } = [];
}

/// <summary>One fence's place in one kind of session.</summary>
public sealed class FenceGeometry
{
    /// <summary>Relative to <see cref="LayoutProfile.PrimaryWorkArea"/>, not to the desktop.</summary>
    public RectI Bounds { get; set; }
    public string? Monitor { get; set; }
    public RectI MonitorWorkArea { get; set; }
    public uint Dpi { get; set; }
    /// <summary>桌面分页页码；null = 这套方案没记录（旧数据），应用时保持原值。</summary>
    public int? Page { get; set; }
    /// <summary>是否卷起；null = 没记录（旧数据），应用时保持原值。</summary>
    public bool? RolledUp { get; set; }
}

public sealed class LayoutDocument
{
    /// <summary>
    /// 3 = arrangements are kept per kind of session (see <see cref="Profiles"/>).
    /// 2 = bounds are relative to the primary monitor's work area, not desktop-absolute.
    /// </summary>
    public int Version { get; set; } = 3;
    public List<FenceModel> Fences { get; set; } = [];
    /// <summary>
    /// The primary monitor's work area the fence bounds were written against: the origin of the frame
    /// <see cref="FenceModel.Bounds"/> lives in. Saved so a fence can be put back relative to the primary
    /// monitor even when this session's topology (and therefore the origin) is a different one.
    /// </summary>
    public RectI PrimaryWorkArea { get; set; }
    /// <summary>
    /// One arrangement per kind of session, keyed by <see cref="Desktop.Monitors.SessionKind"/> ("console",
    /// "rdp"). A remote desktop shows the same monitors in a different coordinate space, so the arrangement
    /// that fits the local desktop does not fit it; each kind keeps its own.
    /// </summary>
    public Dictionary<string, LayoutProfile> Profiles { get; set; } = [];
    /// <summary>This arrangement is used when no profile matches the current displays.</summary>
    public string? DefaultProfile { get; set; }
    /// <summary>Key in <see cref="Profiles"/> of the profile in force (the one manual changes are saved to).</summary>
    public string? ActiveProfile { get; set; }
    /// <summary>Desktop folder flags captured before OpenFences changed them; restored on exit.</summary>
    public uint? OriginalFolderFlags { get; set; }
    /// <summary>Peek a rolled-up fence open while hovering it.</summary>
    public bool HoverPeek { get; set; } = true;
    /// <summary>UI theme: null = follow Windows, "light" or "dark".</summary>
    public string? Theme { get; set; }
    /// <summary>New fences show the system shortcut arrow (each fence keeps its own setting).</summary>
    public bool ShortcutArrowsDefault { get; set; } = true;
    /// <summary>Automatic collecting of new desktop items is paused; manual commands still work.</summary>
    public bool AutoCollectPaused { get; set; }
    /// <summary>桌面分页允许的最大数量。</summary>
    public const int MaxPages = 9;
    /// <summary>桌面分页配置（至少 1 页，最多 <see cref="MaxPages"/> 页）；索引即 <see cref="FenceModel.Page"/>。</summary>
    public List<PageModel> Pages { get; set; } = [];
    /// <summary>当前显示的桌面分页。</summary>
    public int CurrentPage { get; set; }

    /// <summary>某一页的默认快捷键（第 1 页 = Ctrl+Shift+1，以此类推）。</summary>
    public static string DefaultHotkey(int page) => $"Ctrl+Shift+{page + 1}";

    /// <summary>某一页实际生效的快捷键：配置了就用配置的，否则用默认快捷键。</summary>
    public string HotkeyFor(int page) =>
        page >= 0 && page < Pages.Count && !string.IsNullOrWhiteSpace(Pages[page].Hotkey)
            ? Pages[page].Hotkey!
            : DefaultHotkey(page);
    /// <summary>双击桌面空白隐藏/恢复所有图标。</summary>
    public bool HideIconsOnDoubleClick { get; set; } = true;
    /// <summary>闲置多少分钟后自动卷起栅栏；0 = 关闭。</summary>
    public int AutoRollUpMinutes { get; set; } = 30;
    /// <summary>UI language: null = Windows language, "en" or "zh-Hans".</summary>
    public string? Language { get; set; }
    /// <summary>Global hotkey that shows/hides the fences, e.g. "Ctrl+Alt+F". null = none set.</summary>
    public string? ShowFencesHotkey { get; set; }
    /// <summary>
    /// Entries may name files in storage that are on the desktop. Written before files go back there and
    /// removed afterwards: found at a start, the exit was cut off (or the layout is an older one).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReturningFiles { get; set; }

    // ---- which item is in which fence: in one at most ----

    public FenceModel? OwnerOf(string item)
    {
        foreach (var m in Fences) if (m.Items.Contains(item)) return m;
        return null;
    }

    public bool IsFenced(string item) => OwnerOf(item) is not null;

    [JsonIgnore]
    public IEnumerable<string> AllItems => Fences.SelectMany(m => m.Items);

    /// <summary>Puts items into a fence at a place in its list, and takes them out of every other place.</summary>
    public void Place(IReadOnlyList<string> items, FenceModel fence, int index)
    {
        index = Math.Clamp(index, 0, fence.Items.Count);
        foreach (var item in items)
        {
            if (fence.Items.IndexOf(item) is >= 0 and var old && old < index) index--;
            Release(item);
        }
        foreach (var item in items)
        {
            int before = fence.Items.Count;
            fence.Items.Insert(index, item);
            index += fence.Items.Count - before; // the same item twice in the drop
        }
    }

    public void Release(string item)
    {
        foreach (var m in Fences) m.Items.Remove(item);
    }

    /// <summary>The item goes on under a new path, in its old place. No other entry keeps that path.</summary>
    public bool Rename(string from, string to)
    {
        if (OwnerOf(from) is not { } fence) return false;
        foreach (var m in Fences) if (m != fence) m.Items.Remove(to);
        return fence.Items.Replace(from, to);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LayoutDocument))]
internal sealed partial class LayoutJson : JsonSerializerContext;

/// <summary>
/// Crash-safe persistence: writes go to a temp file followed by an atomic replace, and are
/// debounced so dragging a fence doesn't hammer the disk. The layout before the last save is kept as
/// layout.json.bak, so a damaged file costs one change, not all fences.
/// </summary>
public sealed class LayoutStore
{
    private readonly string _path;
    private readonly int _lockedRetryMs;
    private readonly Func<Core.RectI> _primaryWorkArea;
    private readonly object _saving = new(); // the crash handler saves from any thread

    /// <param name="lockedRetryMs">How long <see cref="Load"/> waits for another program (a virus scanner) to let go of the file.</param>
    /// <param name="primaryWorkArea">The primary monitor's work area right now; only used to migrate v1 layouts.</param>
    public LayoutStore(string path, int lockedRetryMs = 3_000, Func<Core.RectI>? primaryWorkArea = null)
        => (_path, _lockedRetryMs, _primaryWorkArea) = (path, lockedRetryMs, primaryWorkArea ?? (() => Desktop.Monitors.Primary.WorkArea));

    public static string DefaultPath =>
        App.AppPaths.LayoutPath;

    /// <summary>The last <see cref="Load"/> had to fall back to layout.json.bak.</summary>
    public bool RecoveredFromBackup { get; private set; }

    private string BackupPath => _path + ".bak";

    // layout.json as this instance last read or wrote it, and whether it is a layout with fences.
    private (long Length, DateTime Written)? _checked;
    private bool _checkedGood;

    /// <exception cref="IOException">The file is there but can't be read: better to fail than to start without the fences.</exception>
    public LayoutDocument Load()
    {
        RecoveredFromBackup = false;
        if (File.Exists(_path))
        {
            var stamp = Stamp(_path);
            var doc = ReadPatiently(_path);
            (_checked, _checkedGood) = (stamp, doc?.Fences.Count > 0);
            if (doc is not null) return Migrate(doc);
            KeepDamaged();
        }
        // Starting empty would send every stored file back to the desktop, so prefer the last good copy.
        if (File.Exists(BackupPath) && ReadPatiently(BackupPath) is { } backup)
        {
            RecoveredFromBackup = true;
            return Migrate(backup);
        }
        var fresh = new LayoutDocument();
        fresh.Pages.Add(new PageModel()); // 新布局至少有一页
        return fresh;
    }

    /// <summary>
    /// Brings an older layout up to date, and drops arrangements of fences that no longer exist.
    ///
    /// v1 stored desktop-absolute bounds, in one frame for the whole document: converted to the v2 frame by
    /// subtracting the primary work area's origin, the same origin for every fence so they all stay in one
    /// frame relative to the primary monitor. v1 did not record that origin, so the one from this session is
    /// the best available guess; a layout saved on the same desktop converts exactly.
    ///
    /// v2 kept a single arrangement for every session. v3 keeps one per kind of session, so that arrangement
    /// becomes the console one — the places the fences had on the local desktop, which is what a remote
    /// session should stop borrowing.
    /// </summary>
    private LayoutDocument Migrate(LayoutDocument doc)
    {
        // 分页配置：旧布局没有这个字段，按栅栏所在的页码推导出页数（至少 1 页）。
        doc.Pages = (doc.Pages ?? []).Where(p => p is not null).ToList();
        if (doc.Pages.Count == 0)
        {
            int count = 1;
            foreach (var m in doc.Fences) count = Math.Max(count, m.Page + 1);
            for (int i = 0; i < Math.Min(count, LayoutDocument.MaxPages); i++) doc.Pages.Add(new PageModel());
        }
        if (doc.Pages.Count > LayoutDocument.MaxPages)
            doc.Pages.RemoveRange(LayoutDocument.MaxPages, doc.Pages.Count - LayoutDocument.MaxPages);
        foreach (var m in doc.Fences)
            if (m.Page < 0 || m.Page >= doc.Pages.Count) m.Page = 0;
        if (doc.CurrentPage < 0 || doc.CurrentPage >= doc.Pages.Count) doc.CurrentPage = 0;

        if (doc.Version < 2)
        {
            var primaryWa = _primaryWorkArea();
            foreach (var m in doc.Fences) m.Bounds = m.Bounds.Offset(-primaryWa.X, -primaryWa.Y);
            doc.PrimaryWorkArea = primaryWa;
            doc.Version = 2;
        }
        if (doc.Version < 3)
        {
            var console = new LayoutProfile
            {
                Description = Desktop.Monitors.Describe(),
                Updated = DateTime.Now,
                PrimaryWorkArea = doc.PrimaryWorkArea,
            };
            foreach (var m in doc.Fences)
                console.Fences[m.Id] = new FenceGeometry
                {
                    Bounds = m.Bounds, Monitor = m.Monitor, MonitorWorkArea = m.MonitorWorkArea, Dpi = m.Dpi
                };
            doc.Profiles["console"] = console;
            doc.DefaultProfile ??= "console";
            doc.Version = 3;
        }

        var alive = doc.Fences.Select(m => m.Id).ToHashSet();
        foreach (var (_, profile) in doc.Profiles)
            foreach (var id in profile.Fences.Keys.Where(id => !alive.Contains(id)).ToList())
                profile.Fences.Remove(id);
        return doc;
    }

    public void Save(LayoutDocument doc)
    {
        lock (_saving)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tmp = _path + ".tmp";
            using (var s = File.Create(tmp))
            {
                JsonSerializer.Serialize(s, doc, LayoutJson.Default.LayoutDocument);
                // Without this a power cut can leave the renamed file full of zeros.
                s.Flush(flushToDisk: true);
            }
            var stamp = Stamp(tmp);
            // A damaged layout, or one without fences, must never replace a backup that still has some.
            if (CurrentIsGood()) KeepAsBackup();
            File.Move(tmp, _path, overwrite: true);
            (_checked, _checkedGood) = (stamp, doc.Fences.Count > 0);
        }
    }

    /// <summary>Whether layout.json is a layout with fences right now. Only read again if another program changed it.</summary>
    private bool CurrentIsGood()
    {
        try
        {
            if (Stamp(_path) is not { } now) return false;
            if (now != _checked) (_checkedGood, _checked) = (Read(_path)?.Fences.Count > 0, now);
            return _checkedGood;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// layout.json gets a second name, layout.json.bak, and loses the first one when the new layout is
    /// renamed over it. It stays in place until then, and nothing is written to the disk twice.
    /// </summary>
    private void KeepAsBackup()
    {
        try
        {
            string tmp = BackupPath + ".tmp";
            File.Delete(tmp);
            if (!Interop.Native.CreateHardLinkW(tmp, _path, 0)) File.Copy(_path, tmp); // FAT has no hard links
            File.Move(tmp, BackupPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: saving the layout itself matters more.
        }
    }

    /// <summary>For the user, instead of silently overwriting it. Best effort: it must not get in the way of recovering.</summary>
    private void KeepDamaged()
    {
        try { File.Copy(_path, _path + ".corrupt", overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Log.Error("Keeping a copy of the damaged layout failed", e); }
    }

    private static (long Length, DateTime Written)? Stamp(string path) =>
        new FileInfo(path) is { Exists: true } f ? (f.Length, f.LastWriteTimeUtc) : null;

    private LayoutDocument? ReadPatiently(string path)
    {
        long giveUp = Environment.TickCount64 + _lockedRetryMs;
        while (true)
        {
            try { return Read(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Environment.TickCount64 < giveUp) { Thread.Sleep(50); }
        }
    }

    /// <summary>Null when the content is not a layout. I/O errors propagate.</summary>
    private static LayoutDocument? Read(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var doc = JsonSerializer.Deserialize(s, LayoutJson.Default.LayoutDocument);
            // The deserializer accepts null anywhere, the fences don't.
            return doc?.Fences is { } fences && fences.All(m => m is { Title: not null, Items: { } items } && !items.Contains(null!)) ? doc : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
