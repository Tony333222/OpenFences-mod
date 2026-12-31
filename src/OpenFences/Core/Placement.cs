namespace OpenFences.Core;

public sealed record MonitorDesc(string Device, RectI Bounds, RectI WorkArea, uint Dpi, bool Primary);

/// <summary>
/// Monitor-aware fence placement.
///
/// A fence's bounds are stored relative to the top-left corner of the primary monitor's work area,
/// not in desktop-absolute coordinates. Desktop-absolute coordinates depend on where every monitor
/// happens to sit, so they shift whenever the topology changes: a remote desktop session, docking or
/// undocking a laptop, or a rearranged pair of monitors. Relative to the primary monitor, the place a
/// fence belongs to stays put, and the fence goes back there.
///
/// The document also remembers the primary work area at save time, and each fence remembers its own
/// monitor's work area and DPI, so a fence whose monitor changed resolution or scaling is re-anchored
/// the way it was: one that hugged the right edge still hugs it.
/// </summary>
public static class Placement
{
    public const int EdgeAnchor = 24;
    /// <summary>No fence can be made smaller than this: the saved size is damaged.</summary>
    private const int Smallest = 48;

    /// <summary>A stored (primary-relative) rect in the desktop-absolute frame of the session that saved it.</summary>
    public static RectI ToAbsolute(RectI relative, RectI primaryWorkArea) => relative.Offset(primaryWorkArea.X, primaryWorkArea.Y);

    /// <summary>A desktop-absolute rect in the stored primary-relative frame.</summary>
    public static RectI ToRelative(RectI absolute, RectI primaryWorkArea) => absolute.Offset(-primaryWorkArea.X, -primaryWorkArea.Y);

    /// <summary>
    /// 选出栅栏现在应该落在哪块显示器上。
    /// 设备名（\.\DISPLAYn）在 Windows 重启后可能重新分配，主屏也不一定是 DISPLAY1，
    /// 所以不能只信名字：保存时在主屏的栅栏回到当前主屏；保存时在副屏的栅栏按名字匹配，
    /// 但匹配到当前主屏说明编号已变，改为按保存时的方位与相对落点找同一块副屏。
    /// </summary>
    /// <param name="relativeBounds">保存的栅栏位置（相对主屏工作区）。</param>
    /// <param name="savedPrimaryWorkArea">保存时主屏的工作区。</param>
    /// <param name="savedWorkArea">保存时栅栏所在显示器的工作区；空表示没有保存过。</param>
    public static MonitorDesc PickMonitor(string? device, RectI relativeBounds, RectI savedPrimaryWorkArea,
        RectI savedWorkArea, IReadOnlyList<MonitorDesc> monitors)
    {
        var primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        // 保存时在主屏（主屏与保存的主屏工作区相同；副屏原点不同，不会相等）：
        // 直接回到当前主屏，设备名怎么变都不影响。
        if (!savedWorkArea.IsEmpty && savedWorkArea == savedPrimaryWorkArea) return primary;

        var byName = monitors.FirstOrDefault(m => m.Device == device);
        // 保存时在副屏，名字匹配到的却是当前主屏：重启后设备编号已经换了，不能用这个名字。
        if (byName is not null && byName != primary) return byName;

        // 名字不可靠：按保存时相对主屏的方位，找现在同一方位的副屏（右侧的还在右侧）。
        if (!savedWorkArea.IsEmpty && !savedPrimaryWorkArea.IsEmpty)
        {
            (MonitorDesc? Monitor, float Score) best = (null, 0f);
            foreach (var m in monitors)
            {
                if (m == primary) continue;
                float score = SideMatch(savedPrimaryWorkArea, savedWorkArea, primary.WorkArea, m.WorkArea);
                if (score > best.Score) best = (m, score);
            }
            if (best.Monitor is not null) return best.Monitor;
        }

        // 最后按相对主屏的落点选屏，落不到任何一块就回主屏。
        var absolute = ToAbsolute(relativeBounds, primary.WorkArea);
        return monitors.FirstOrDefault(m => m.Bounds.Contains(absolute.CenterX, absolute.CenterY)) ?? primary;
    }

    /// <summary>保存时副屏相对主屏的方位与现在某块显示器方位的一致程度：同方向为 +1，反方向为 -1。</summary>
    private static float SideMatch(RectI savedPrimary, RectI saved, RectI nowPrimary, RectI now)
    {
        float sx = saved.CenterX - savedPrimary.CenterX, sy = saved.CenterY - savedPrimary.CenterY;
        float nx = now.CenterX - nowPrimary.CenterX, ny = now.CenterY - nowPrimary.CenterY;
        float s = MathF.Sqrt(sx * sx + sy * sy), n = MathF.Sqrt(nx * nx + ny * ny);
        return s == 0 || n == 0 ? 0 : (sx * nx + sy * ny) / (s * n);
    }

    /// <summary>
    /// Puts a fence back on <paramref name="target"/>, the monitor it belongs to now.
    /// </summary>
    /// <param name="relativeBounds">The stored rect, relative to the primary work area at save time.</param>
    /// <param name="savedPrimaryWorkArea">The primary work area at save time: the frame <paramref name="relativeBounds"/> is expressed in.</param>
    /// <param name="savedWorkArea">The work area of the fence's own monitor at save time.</param>
    /// <param name="savedDpi">That monitor's DPI at save time.</param>
    /// <param name="target">The monitor the fence lands on now.</param>
    /// <param name="primaryWorkArea">The primary work area now.</param>
    public static RectI Restore(RectI relativeBounds, RectI savedPrimaryWorkArea, RectI savedWorkArea, uint savedDpi, MonitorDesc target, RectI primaryWorkArea)
    {
        var wa = target.WorkArea;
        if (savedWorkArea.IsEmpty) savedWorkArea = savedPrimaryWorkArea; // nothing was saved about the monitor
        if (savedPrimaryWorkArea.IsEmpty) savedPrimaryWorkArea = primaryWorkArea;

        // Nothing about that monitor changed *and* the frame it was measured in is the frame there is now:
        // the fence goes exactly back where it was put. When the origin moved, adding it back would put the
        // fence somewhere it never was, so that case goes through the anchoring below instead — which
        // measures the offset in the frame it was saved in and is right either way.
        if (savedWorkArea == wa && savedDpi == target.Dpi && savedPrimaryWorkArea == primaryWorkArea)
            return Clamp(ToAbsolute(relativeBounds, primaryWorkArea), wa);

        // Its resolution, scaling or the origin changed, so keep the fence's place within its own work area
        // rather than its place within the desktop: both offsets are measured in the frame they were saved in.
        var saved = ToAbsolute(relativeBounds, savedPrimaryWorkArea).Offset(-savedWorkArea.X, -savedWorkArea.Y);
        float scale = savedDpi == 0 ? 1f : target.Dpi / (float)savedDpi;
        int w = (int)MathF.Round(saved.W * scale), h = (int)MathF.Round(saved.H * scale);
        if (Math.Min(w, h) < Smallest) return Clamp(new RectI(wa.X + 32, wa.Y + 32, 300, 220), wa);

        int x = AnchorAxis(saved.X, w, savedWorkArea.W, wa.X, wa.W, w);
        int y = AnchorAxis(saved.Y, h, savedWorkArea.H, wa.Y, wa.H, h);
        return Clamp(new RectI(x, y, w, h), wa);
    }

    /// <summary>
    /// Maps one axis of a fence from the work area it was saved in onto a new one: it stays near the
    /// edge it was near, or keeps its proportion when it sat in the middle.
    /// </summary>
    /// <param name="savedPos">The fence's offset from the left (or top) of the work area it was saved in.</param>
    /// <param name="size">The fence's size on that axis, already scaled to the new monitor.</param>
    /// <param name="savedExtent">The width (or height) of the work area it was saved in.</param>
    private static int AnchorAxis(int savedPos, int size, int savedExtent, int newOrigin, int newExtent, int newSize)
    {
        int lead = savedPos, trail = savedExtent - (savedPos + size);
        if (lead <= EdgeAnchor) return newOrigin + lead;
        if (trail <= EdgeAnchor) return newOrigin + newExtent - trail - newSize;
        float centre = savedExtent <= 0 ? 0.5f : (lead + size / 2f) / savedExtent;
        return newOrigin + (int)MathF.Round(centre * newExtent - newSize / 2f);
    }

    /// <summary>
    /// Lays the fences out in a grid that fits <paramref name="workArea">, so that none of them is left
    /// outside the screen. Cells are as large as the largest fence asked for and are shrunk until the grid
    /// fits; each fence keeps its own size inside its cell, or the cell's when its own does not fit.
    /// </summary>
    /// <param name="sizes">The size each fence wants to keep, in order.</param>
    public static List<RectI> Grid(IReadOnlyList<RectI> sizes, RectI workArea, int gap)
    {
        var placed = new List<RectI>(sizes.Count);
        if (sizes.Count == 0) return placed;

        int cellW = Math.Max(1, sizes.Max(s => s.W));
        int cellH = Math.Max(1, sizes.Max(s => s.H));
        if (cellW + gap > workArea.W) // not even one column fits across: shrink to what is there
        {
            float k = (float)(workArea.W - gap) / (cellW + gap);
            cellW = Math.Max(1, (int)(cellW * k));
            cellH = Math.Max(1, (int)(cellH * k));
        }
        int cols = Math.Max(1, (workArea.W + gap) / (cellW + gap));
        int rows = (sizes.Count + cols - 1) / cols;
        if ((long)cellH * rows + gap * (rows - 1) > workArea.H) // and down the screen
            cellH = Math.Max(1, (int)((workArea.H - gap * (rows - 1)) / (double)rows));

        for (int i = 0; i < sizes.Count; i++)
            placed.Add(Clamp(new RectI(
                workArea.X + (i % cols) * (cellW + gap), workArea.Y + (i / cols) * (cellH + gap),
                Math.Min(sizes[i].W, cellW), Math.Min(sizes[i].H, cellH)), workArea));
        return placed;
    }

    public static RectI Clamp(RectI r, RectI wa)
    {
        int w = Math.Min(r.W, wa.W), h = Math.Min(r.H, wa.H);
        int x = Math.Clamp(r.X, wa.X, wa.Right - w), y = Math.Clamp(r.Y, wa.Y, wa.Bottom - h);
        return new RectI(x, y, w, h);
    }

    /// <summary>
    /// 把一块工作区内的一组栅栏矩形排开，任意两块都不重叠（彼此至少相隔 <c>gap</c>）。
    /// 尽量保留每块栅栏原来的位置：与已排好的重叠时挪到最近的空位；空位不够就整体退回
    /// <see cref="Grid"/> 网格重排（必要时缩小尺寸）。返回与输入同序的矩形。
    /// </summary>
    public static List<RectI> Separate(IReadOnlyList<RectI> rects, RectI workArea, int gap)
    {
        if (rects.Count == 0) return [];
        if (rects.Count == 1) return [Clamp(rects[0], workArea)];
        gap = Math.Max(0, gap);
        var placed = new List<RectI>(rects.Count);
        foreach (var raw in rects)
        {
            var r = Clamp(raw, workArea);
            if (placed.Exists(o => Overlaps(o, r, gap)))
            {
                if (FindSpot(r, placed, workArea, gap) is not { } spot) return Grid(rects, workArea, gap);
                r = spot;
            }
            placed.Add(r);
        }
        return placed;
    }

    /// <summary>两块矩形是否重叠，或间隔小于 <paramref name="gap" />。</summary>
    private static bool Overlaps(RectI a, RectI b, int gap) =>
        a.X < b.Right + gap && b.X < a.Right + gap && a.Y < b.Bottom + gap && b.Y < a.Bottom + gap;

    /// <summary>在工作区里找一个不撞上已排矩形、且离原位置最近的位置；没有就返回 null。</summary>
    private static RectI? FindSpot(RectI r, List<RectI> placed, RectI wa, int gap)
    {
        int maxX = wa.Right - r.W, maxY = wa.Bottom - r.H;
        if (maxX < wa.X || maxY < wa.Y) return null;
        // 候选坐标只取工作区边缘与已排矩形的边（含间隔）——足够覆盖所有可行空位，
        // 再按与原来位置的远近挑一个最近的。
        var xs = new HashSet<int> { wa.X, maxX };
        var ys = new HashSet<int> { wa.Y, maxY };
        foreach (var o in placed)
        {
            xs.Add(Math.Clamp(o.X, wa.X, maxX));
            xs.Add(Math.Clamp(o.Right + gap, wa.X, maxX));
            xs.Add(Math.Clamp(o.X - gap - r.W, wa.X, maxX));
            ys.Add(Math.Clamp(o.Y, wa.Y, maxY));
            ys.Add(Math.Clamp(o.Bottom + gap, wa.Y, maxY));
            ys.Add(Math.Clamp(o.Y - gap - r.H, wa.Y, maxY));
        }
        RectI? best = null;
        long bestDist = long.MaxValue;
        foreach (int x in xs)
            foreach (int y in ys)
            {
                var c = new RectI(x, y, r.W, r.H);
                if (placed.Exists(o => Overlaps(o, c, gap))) continue;
                long dx = x - r.X, dy = y - r.Y, d = dx * dx + dy * dy;
                if (d < bestDist) { bestDist = d; best = c; }
            }
        return best;
    }}
