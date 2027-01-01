using System.Globalization;

namespace OpenFences.App;

/// <summary>
/// UI localisation. The English text is the key, so call sites stay readable and a missing entry
/// degrades to English. A plain dictionary rather than satellite .resx assemblies: the app ships as
/// one native exe. Log messages are not translated.
/// </summary>
internal static class L
{
    private static bool s_chinese;

    /// <param name="setting">null = Windows UI language (any "zh*" → zh-Hans, else English).</param>
    public static void Init(string? setting) => Init(setting, CultureInfo.CurrentUICulture);

    internal static void Init(string? setting, CultureInfo windows)
    {
        string language = string.IsNullOrEmpty(setting) ? windows.Name : setting;
        s_chinese = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string english) => s_chinese && Chinese.TryGetValue(english, out var zh) ? zh : english;

    public static string T(string english, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(english), args);

    internal static readonly Dictionary<string, string> Chinese = new(StringComparer.Ordinal)
    {
        // ---- tray -----------------------------------------------------------------------
        ["New fence"] = "新建栅栏",
        ["New folder portal…"] = "新建文件夹栅栏…",
        ["Show fences"] = "显示栅栏",
        ["Show fences shortcut…"] = "显示栅栏快捷键…",
        ["Layout profiles"] = "布局方案",
        ["Save current arrangement to this profile"] = "保存当前排布到此方案",
        ["Save as new profile"] = "另存为新方案",
        ["Delete current profile"] = "删除当前方案",
        ["Profile {0}"] = "方案 {0}",
        ["Local desktop"] = "本地桌面",
        ["Remote desktop"] = "远程桌面",
        ["Reset fence positions"] = "重置栅栏位置",
        ["Quick tidy"] = "一键整理",
        ["Collect desktop icons"] = "收纳桌面图标",
        ["Roll up all fences"] = "卷起全部栅栏",
        ["Expand all fences"] = "展开全部栅栏",
        ["Sort all fences by name"] = "全部按名称排齐",
        ["Sort all fences by type"] = "全部按类型排齐",
        ["Sort all fences by date"] = "全部按修改日期排齐",
        ["Set a shortcut to show or hide the fences"] = "设置显示或隐藏栅栏的快捷键",
        ["Press a key combination…"] = "请按下快捷键组合…",
        ["Hold Ctrl, Alt, Shift or Win"] = "请按住 Ctrl、Alt、Shift 或 Win",
        ["That key can't be used"] = "这个键不能用作快捷键",
        ["Esc cancels, Delete clears"] = "Esc 取消，Delete 清除",
        ["Peek rolled-up fences on hover"] = "悬停时临时展开卷起的栅栏",
        ["Refresh desktop icons"] = "刷新桌面图标",
        ["Start with Windows"] = "开机启动",
        ["Settings"] = "设置",
        ["General"] = "常规",
        ["Auto-collect"] = "自动收纳",
        ["Desktop pages"] = "桌面分页",
        ["Page {0}"] = "第 {0} 页",
        ["Move to page {0}"] = "移动到第 {0} 页",
        ["Page"] = "页",
        ["New page"] = "新建页",
        ["Next page"] = "下一页",
        ["Page management"] = "分页管理",
        ["Add page"] = "添加分页",
        ["Delete"] = "删除",
        ["Page 1 can't be deleted; deleting another page moves its fences to page 1. Up to {0} pages."] = "第 1 页不能删除；删除其他分页时，该页上的栅栏会移到第 1 页。分页最多 {0} 个。",
        ["Set a shortcut to switch to page {0}"] = "设置切换到第 {0} 页的快捷键",
        ["Esc cancels, Delete restores the default"] = "Esc 取消，Delete 恢复默认",
        ["The maximum of {0} pages has been reached."] = "已达到分页上限（{0} 个）。",
        ["Each page can have its own shortcut; the default is Ctrl+Shift+1 … Ctrl+Shift+9."] = "每个分页可设置各自的切换快捷键，默认为 Ctrl+Shift+1 … Ctrl+Shift+9。",
        ["Double-click desktop hides all icons"] = "双击桌面空白隐藏所有图标",
        ["Auto-roll idle fences"] = "闲置自动卷起栅栏",
        ["Off"] = "关闭",
        ["{0} minutes"] = "{0} 分钟",
        ["Theme"] = "主题",
        ["Light"] = "浅色",
        ["Dark"] = "深色",
        ["None"] = "无",
        ["Set…"] = "设置…",
        ["Show fences shortcut"] = "显示栅栏快捷键",
        ["New fences show shortcut arrows"] = "新栅栏显示快捷方式图标箭头",
        ["Shortcut arrows are set per fence in its Appearance menu; the default above is for new fences."] = "快捷方式图标箭头按栅栏分别设置（在栅栏右键菜单 → 外观 中切换）；上面的默认值用于新栅栏。",
        ["Pause automatic collecting"] = "暂停自动收纳",
        ["Not set"] = "未设置",
        ["…and {0} more"] = "……还有 {0} 个",
        ["Displays: {0}"] = "显示器：{0}",
        ["Edit each fence's types and name pattern in the fence menu: Collect new desktop items."] = "每块栅栏的收纳类型和名称规则在栅栏右键菜单 → 自动收纳新的桌面项目 中编辑。",
        ["Profiles are snapshots you switch between by hand; save over the active one to update it."] = "布局方案是手动切换的快照；点“保存当前排布到此方案”可更新当前方案。",
        ["Undo: {0}"] = "撤销：{0}",
        ["Language"] = "语言",
        ["Windows default"] = "跟随 Windows",
        ["Open settings folder"] = "打开设置文件夹",
        ["OpenFences (tony333222修改版)"] = "OpenFences (tony333222修改版)",
        ["Exit (icons stay where the fences were)"] = "退出（图标停留在原栅栏位置）",

        // ---- name conflicts -------------------------------------------------------------
        ["\"{0}\" already exists in \"{1}\"."] = "“{1}”中已有“{0}”。",
        ["\"{0}\" already exists in a fence."] = "栅栏中已有“{0}”。",
        ["New item (Desktop): {0}\nExisting item ({1}): {2}"] = "新项目（桌面）：{0}\n现有项目（{1}）：{2}",
        ["Fence"] = "栅栏",
        ["Replace the existing item\nSend the existing item to the Recycle Bin and keep the new one."] =
            "替换现有项目\n将现有项目移到回收站，保留新项目。",
        ["Keep both items\nAdd the new item as \"{0}\"."] = "保留两个项目\n新项目以“{0}”为名添加。",
        ["Do this for all {0} conflicts"] = "对全部 {0} 个冲突执行此操作",
        ["Yes — replace the existing item (the old one goes to the Recycle Bin)\nNo — keep both (add as \"{0}\")\nCancel — leave the item on the desktop"] =
            "“是”：替换现有项目（原项目移到回收站）\n“否”：两个都保留（新项目命名为“{0}”）\n“取消”：将项目留在桌面上",
        ["Folder, modified {0:g}"] = "文件夹，修改时间 {0:g}",
        ["{0}, modified {1:g}"] = "{0}，修改时间 {1:g}",
        ["Unavailable"] = "无法读取",

        // ---- fence body ----------------------------------------------------------------------
        ["Drop to add"] = "松开即可添加",
        ["Drag desktop icons here"] = "将桌面图标拖到此处",
        ["New desktop items that match are collected here"] = "匹配的新桌面项目会自动收纳到此处",
        ["This folder is empty"] = "此文件夹为空",
        ["Folder not available"] = "文件夹当前不可用",
        ["This folder can't be shown"] = "无法显示此文件夹",
        ["Loading…"] = "正在加载…",

        // ---- fence menu ----------------------------------------------------------------------
        ["Remove from fence"] = "从栅栏中移出",
        ["Paste"] = "粘贴",
        ["Move to fence"] = "移到栅栏",
        ["Sort"] = "排序",
        ["Remove fence"] = "删除栅栏",
        ["Rename fence"] = "重命名栅栏",
        ["Appearance"] = "外观",
        ["Mouse click-through"] = "鼠标穿透",
        ["Open all {0} selected items?"] = "要打开选中的全部 {0} 个项目吗？",
        ["Expand"] = "展开",
        ["Roll up"] = "卷起",
        ["Lock position"] = "固定位置",
        ["Unlock position"] = "取消固定位置",
        ["Transparency"] = "透明度",
        ["Solid"] = "不透明",
        ["Fully transparent"] = "完全透明",
        ["Apply to all fences"] = "应用到所有栅栏",
        ["Ctrl + mouse wheel to fine-tune ({0} %)"] = "Ctrl + 鼠标滚轮微调（{0}%）",
        ["Color"] = "颜色",
        ["Default"] = "默认",
        ["Blue"] = "蓝色",
        ["Teal"] = "青色",
        ["Green"] = "绿色",
        ["Yellow"] = "黄色",
        ["Orange"] = "橙色",
        ["Red"] = "红色",
        ["Pink"] = "粉色",
        ["Purple"] = "紫色",
        ["Icon size"] = "图标大小",
        ["Show shortcut arrows"] = "显示快捷方式图标箭头",
        ["Match desktop"] = "与桌面一致",
        ["Windows list view"] = "Windows 列表模式",
        ["Small"] = "小",
        ["Medium"] = "中",
        ["Large"] = "大",
        ["Extra large"] = "超大",
        ["Sort by"] = "排序方式",
        ["Name"] = "名称",
        ["Type"] = "类型",
        ["Date modified"] = "修改日期",
        ["Free arrangement"] = "自由排列",
        ["Remove fence (icons return to the desktop)"] = "删除栅栏（图标移回桌面）",
        ["Remove fence (the folder and its files stay as they are)"] = "删除栅栏（文件夹及其文件保持不变）",

        // ---- folder portals ------------------------------------------------------------------
        ["Open folder"] = "打开文件夹",
        ["Change folder…"] = "更改文件夹…",
        ["Showing the first {0} of {1} items"] = "仅显示前 {0} 项（共 {1} 项）",
        ["Choose the folder to show in the fence"] = "选择要在栅栏中显示的文件夹",
        ["OpenFences keeps the files of your fences in this folder, so it can't be shown in a folder portal. Please choose another folder."] = "OpenFences 将栅栏中的文件收纳在此文件夹里，因此无法将它用作文件夹栅栏。请选择其他文件夹。",

        ["A folder portal shows this folder, or one inside it. In a fence the portal would lose it, so it stays on the desktop:\n\n{0}"] = "有文件夹栅栏正在显示此文件夹或其中的文件夹。将它放入栅栏会使该文件夹栅栏失效，因此它仍留在桌面上：\n\n{0}",

        // ---- auto-collect --------------------------------------------------------------------
        ["Collect new desktop items"] = "自动收纳新的桌面项目",
        ["Collect matching items now"] = "立即收纳匹配的项目",
        ["Apps and shortcuts"] = "应用和快捷方式",
        ["Folders"] = "文件夹",
        ["Documents"] = "文档",
        ["Pictures"] = "图片",
        ["Videos"] = "视频",
        ["Music"] = "音乐",
        ["Archives"] = "压缩文件",
        ["Other files"] = "其他文件",
        ["Name pattern…"] = "按名称匹配…",
        ["Name pattern: {0}"] = "按名称匹配：{0}",
        ["Names to collect, e.g. *.pdf; invoice"] = "要收纳的名称，例如 *.pdf; 发票",

        // ---- messages ------------------------------------------------------------------------
        ["OpenFences can't start, because its settings file can't be read right now:\n\n{0}\n\nYour fences and files are unchanged. Please close programs that may be using the file, then start OpenFences again."] = "OpenFences 无法启动，因为目前无法读取它的设置文件：\n\n{0}\n\n您的栅栏和文件没有任何变化。请关闭可能正在使用该文件的程序，然后重新启动 OpenFences。",
        ["Fence {0}"] = "栅栏 {0}",
        ["{0} item(s) are open in another program and stay in the fence for now:\n\n{1}\n\nClose them, then try again."] = "{0} 个项目正被其他程序打开，暂时留在栅栏中：\n\n{1}\n\n请关闭它们后重试。",
        ["{0} file(s) stay on the desktop, because the old or the new one is open in another program:\n\n{1}\n\nClose it, then try again."] = "{0} 个文件仍留在桌面上，因为旧文件或新文件正被其他程序打开：\n\n{1}\n\n请关闭后重试。",
        ["{0} fenced item(s) are open in another program and could not be moved back to the desktop:\n\n{1}\n\nThey are safe in \"{2}\" and stay in their fence. They return to the desktop the next time OpenFences exits."] = "栅栏中有 {0} 个项目正被其他程序打开，无法移回桌面：\n\n{1}\n\n它们安全地保存在“{2}”中，并仍留在原栅栏里，下次退出 OpenFences 时会移回桌面。",
    };
}
