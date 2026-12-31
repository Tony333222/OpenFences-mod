using System.Runtime.InteropServices;
using OpenFences.Core;
using OpenFences.Interop;

namespace OpenFences.Desktop;

/// <summary>The monitors and their work areas. Asked once, until Windows says that something changed.</summary>
internal static unsafe class Monitors
{
    private static List<MonitorDesc>? s_all;
    [ThreadStatic] private static List<MonitorDesc>? s_found;

    public static IReadOnlyList<MonitorDesc> All => s_all ??= Enumerate();
    public static MonitorDesc Primary => All.FirstOrDefault(m => m.Primary) ?? All[0];

    /// <summary>
    /// Which kind of session this is: "rdp" inside a remote desktop, "console" otherwise. The two have
    /// different monitor setups and different coordinate spaces, so each keeps its own fence arrangement.
    /// Deliberately coarse — a remote session with one monitor and one with two share an arrangement, and
    /// a changed resolution is handled by re-anchoring rather than by a separate arrangement.
    /// </summary>
    public static string SessionKind => Native.GetSystemMetrics(Native.SM_REMOTESESSION) != 0 ? "rdp" : "console";

    /// <summary>A short human-readable summary of the monitors, for showing the user which arrangement is which.</summary>
    public static string Describe() =>
        $"{All.Count} {(All.Count == 1 ? "monitor" : "monitors")}, {string.Join(" + ", All.Select(m => $"{m.WorkArea.W}×{m.WorkArea.H}@{m.Dpi}"))}";

    /// <summary>
    /// A stable key for the monitor setup: session kind, count, and for every monitor its resolution,
    /// scaling, offset from the primary monitor and whether it is the primary one. Device names and
    /// the absolute origin are left out, so it survives restarts and renumbered displays — a layout
    /// profile remembers the displays it was made for by this key.
    /// </summary>
    public static string Signature()
    {
        var primary = Primary;
        var monitors = All.OrderBy(m => m.Bounds.X - primary.Bounds.X).ThenBy(m => m.Bounds.Y - primary.Bounds.Y).ToList();
        var parts = new List<string>(monitors.Count + 2) { SessionKind, FormattableString.Invariant($"{monitors.Count}") };
        foreach (var m in monitors)
            parts.Add(FormattableString.Invariant(
                $"{m.Bounds.W}x{m.Bounds.H}@{m.Dpi}@{m.Bounds.X - primary.Bounds.X},{m.Bounds.Y - primary.Bounds.Y}{(m.Primary ? "*" : "")}"));
        return string.Join("|", parts);
    }

    /// <summary>A monitor, its resolution, its scaling or the taskbar changed.</summary>
    public static void Changed() => s_all = null;

    /// <summary>The monitor that shows most of the rectangle, or the nearest one.</summary>
    public static MonitorDesc Of(RectI r) => All.MaxBy(m => (Overlap(m.Bounds, r), -Distance(m.Bounds, r)))!;

    private static long Overlap(RectI a, RectI b) =>
        (long)Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X)) * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));

    private static long Distance(RectI a, RectI b)
    {
        long dx = Math.Max(0, Math.Max(a.X - b.Right, b.X - a.Right)), dy = Math.Max(0, Math.Max(a.Y - b.Bottom, b.Y - a.Bottom));
        return dx * dx + dy * dy;
    }

    private static List<MonitorDesc> Enumerate()
    {
        s_found = [];
        Native.EnumDisplayMonitors(0, 0, &Found, 0);
        if (s_found.Count == 0)
        {
            var vs = Native.VirtualScreen();
            var r = RectI.FromLTRB(vs.Left, vs.Top, vs.Right, vs.Bottom);
            s_found.Add(new MonitorDesc("", r, r, 96, true));
        }
        return s_found;
    }

    [UnmanagedCallersOnly]
    private static int Found(nint mon, nint hdc, RECT* rc, nint data)
    {
        MONITORINFOEXW mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (Native.GetMonitorInfoW(mon, &mi))
            s_found!.Add(new MonitorDesc(new string(mi.szDevice), ToRect(mi.rcMonitor), ToRect(mi.rcWork),
                Native.GetDpiForMonitor(mon, Native.MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 ? dpi : 96, (mi.dwFlags & 1) != 0));
        return 1;
    }

    private static RectI ToRect(RECT r) => RectI.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
}
