using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Rendering;

namespace OpenFences.Shell;

/// <summary>
/// Extracts icons/thumbnails on a background STA thread via IShellItemImageFactory so slow
/// thumbnail providers (video, PSD, network shortcuts) never block rendering. Results are
/// delivered through the captured UI SynchronizationContext. LIFO so the most recently
/// requested (= visible) icons win when the queue is long.
/// </summary>
public sealed class IconLoader : IDisposable
{
    private const uint SIIGBF_RESIZETOFIT = 0x0;

    private readonly BlockingCollection<(Pidl Pidl, int Size, bool Arrows, Action<Picture?> Done)> _queue = new(new ConcurrentStack<(Pidl, int, bool, Action<Picture?>)>());
    private readonly SynchronizationContext _ui;
    private volatile bool _disposed;

    /// <summary>
    /// Several extraction threads: one slow provider (a shortcut whose target is on a sleeping network
    /// drive, a big video thumbnail) no longer holds up every icon behind it. Normal priority: right
    /// after sign-in, a below-normal thread got almost no CPU while a dozen apps were starting.
    /// </summary>
    public IconLoader(SynchronizationContext ui, int threads = 0)
    {
        _ui = ui;
        if (threads == 0) threads = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        for (int i = 0; i < threads; i++)
        {
            var t = new Thread(Run) { IsBackground = true, Name = $"OpenFences.Icons{i}" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }

    public void Request(Pidl pidl, int size, bool arrows, Action<Picture?> done) => _queue.Add((pidl, size, arrows, done));

    private void Run()
    {
        foreach (var (pidl, size, arrows, done) in _queue.GetConsumingEnumerable())
        {
            if (_disposed) continue; // nobody wants the rest of the queue any more
            Picture? px = null;
            long t0 = Environment.TickCount64;
            try
            {
                px = Load(pidl, size);
                if (px is not null) px = px.FitTo(size);
                // 快捷方式才叠系统箭头角标（在所有尺寸缩完之后，按最终像素叠一次）。
                if (px is not null && arrows && ShellOps.ParsingName(pidl) is { } name && DesktopStorage.IsShortcut(name))
                    px = AddShortcutArrow(px);
            }
            catch { /* broken shell extension: fall back to placeholder */ }
            long ms = Environment.TickCount64 - t0;
            if (ms > 1000) App.Log.Info($"Slow icon: {ShellOps.ParsingName(pidl)} took {ms} ms.");
            _ui.Post(_ => done(px), null);
        }
    }

    internal static unsafe Picture? Load(Pidl pidl, int size)
    {
        // Bypass shell32's process-global icon cache for .exe/.ico files and shortcuts pointing to
        // them: IShellItemImageFactory keeps returning the first bitmap it ever extracted for a path
        // even after an app updates its executable or .ico file in place.
        if (TryLoadDirect(ShellOps.ParsingName(pidl), size) is { } direct)
            return direct;

        using var pin = pidl.Pin();
        if (Native.SHCreateItemFromIDList(pin.Ptr, typeof(IShellItemImageFactory).GUID, out nint pf) < 0) return null;
        var factory = ComHelper.Wrap<IShellItemImageFactory>(pf);
        try
        {
            // Thumbnails for images/videos (like Explorer's large icons); falls back to the icon.
            if (factory.GetImage(new SIZE(size, size), SIIGBF_RESIZETOFIT, out nint hbmp) < 0 || hbmp == 0)
                return null;
            try { return Extract(hbmp); }
            finally { Native.DeleteObject(hbmp); }
        }
        finally { ComHelper.Dispose(factory); }
    }

    private static Picture? TryLoadDirect(string? path, int size)
    {
        if (string.IsNullOrEmpty(path) || size <= 0) return null;
        if (DesktopStorage.IsShortcut(path))
        {
            if (ShellOps.ReadShortcutTarget(path) is not { } target) return null;
            if (target.IconPath.Length > 0)
            {
                // Explicit custom icon: extract directly when it resolves to an existing file on disk;
                // otherwise fall back to IShellItemImageFactory (handles system DLL search paths / fallbacks).
                return IsExistingFile(target.IconPath)
                    ? TryExtractIconFromFile(target.IconPath, target.IconIndex, size)
                    : null;
            }
            if (target.TargetPath.Length > 0
                && target.TargetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && IsExistingFile(target.TargetPath))
                return TryExtractIconFromFile(target.TargetPath, target.IconIndex, size);
            return null;
        }
        string ext = Path.GetExtension(path);
        if ((ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
            && IsExistingFile(path))
            return TryExtractIconFromFile(path, 0, size);
        return null;
    }

    private static bool IsExistingFile(string path)
    {
        try { return Path.IsPathRooted(path) && File.Exists(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo32
    {
        public BITMAPINFOHEADER Header;
        public uint Pad0, Pad1, Pad2;
    }

    private static unsafe Picture? TryExtractIconFromFile(string file, int index, int size)
    {
        uint count = Native.PrivateExtractIconsW(file, index, size, size, out nint hIcon, out _, 1, 0);
        if (count == 0 || count == uint.MaxValue || hIcon == 0)
        {
            if (hIcon != 0) Native.DestroyIcon(hIcon);
            return null;
        }
        try
        {
            if (!Native.GetIconInfo(hIcon, out ICONINFO ii)) return null;
            try
            {
                if (ii.hbmColor == 0) return null; // monochrome icon: let shell image factory render it
                BITMAP bm;
                if (Native.GetObjectW(ii.hbmColor, sizeof(BITMAP), &bm) == 0) return null;
                int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
                if (w is <= 0 or > 512 || h is <= 0 or > 512) return null;

                nint dc = Native.GetDC(0);
                if (dc == 0) return null;
                try
                {
                    var colorBi = CreateTopDown32BppHeader(w, h);
                    var bits = new byte[w * h * 4];
                    fixed (byte* pBits = bits)
                    {
                        if (Native.GetDIBits(dc, ii.hbmColor, 0, (uint)h, pBits, &colorBi.Header, 0 /*DIB_RGB_COLORS*/) == 0)
                            return null;
                    }

                    bool hasAlpha = false;
                    for (int i = 3; i < bits.Length; i += 4)
                    {
                        if (bits[i] != 0) { hasAlpha = true; break; }
                    }

                    if (hasAlpha)
                    {
                        FixAlpha(bits);
                    }
                    else if (ii.hbmMask != 0
                        && Native.GetObjectW(ii.hbmMask, sizeof(BITMAP), &bm) != 0
                        && bm.bmWidth == w && Math.Abs(bm.bmHeight) == h)
                    {
                        var maskBi = CreateTopDown32BppHeader(w, h);
                        var mask = new byte[w * h * 4];
                        fixed (byte* pMask = mask)
                        {
                            if (Native.GetDIBits(dc, ii.hbmMask, 0, (uint)h, pMask, &maskBi.Header, 0) != 0)
                            {
                                for (int i = 0; i < bits.Length; i += 4)
                                {
                                    if (mask[i] != 0) { bits[i] = 0; bits[i + 1] = 0; bits[i + 2] = 0; bits[i + 3] = 0; }
                                    else bits[i + 3] = 255;
                                }
                            }
                            else FixAlpha(bits);
                        }
                    }
                    else
                    {
                        FixAlpha(bits);
                    }

                    return new Picture(w, h, bits);
                }
                finally
                {
                    Native.ReleaseDC(0, dc);
                }
            }
            finally
            {
                if (ii.hbmColor != 0) Native.DeleteObject(ii.hbmColor);
                if (ii.hbmMask != 0) Native.DeleteObject(ii.hbmMask);
            }
        }
        finally
        {
            Native.DestroyIcon(hIcon);
        }
    }

    private static unsafe BitmapInfo32 CreateTopDown32BppHeader(int w, int h) => new()
    {
        Header = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = w,
            biHeight = -h, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        },
    };

    private static unsafe Picture? Extract(nint hbmp)
    {
        BITMAP bm;
        // IShellItemImageFactory always hands back a 32bpp DIB section; anything else is unusable.
        if (Native.GetObjectW(hbmp, sizeof(BITMAP), &bm) == 0 || bm.bmBitsPixel != 32 || bm.bmBits == 0) return null;

        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight), stride = bm.bmWidthBytes;
        var dst = new byte[w * h * 4];
        // DIB sections from the image factory are bottom-up (positive height).
        bool bottomUp = bm.bmHeight > 0;
        var src = new ReadOnlySpan<byte>((void*)bm.bmBits, stride * h);
        for (int y = 0; y < h; y++)
        {
            int sy = bottomUp ? h - 1 - y : y;
            src.Slice(sy * stride, w * 4).CopyTo(dst.AsSpan(y * w * 4));
        }
        FixAlpha(dst);
        return new Picture(w, h, dst);
    }

    /// <summary>
    /// Normalises image-factory output to premultiplied BGRA, which Direct2D and UpdateLayeredWindow
    /// require. Providers disagree: some return opaque bitmaps with alpha = 0 everywhere (treat as
    /// opaque), many icons come back with *straight* alpha. Straight alpha is detectable because a
    /// colour channel exceeds alpha, which is impossible for premultiplied data. Left as-is it
    /// produces coloured fringes on transparent fences.
    /// </summary>
    internal static void FixAlpha(Span<byte> bgra)
    {
        bool anyAlpha = false, straight = false;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a != 0) anyAlpha = true;
            if (bgra[i] > a || bgra[i + 1] > a || bgra[i + 2] > a) straight = true;
        }
        if (!anyAlpha)
        {
            for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
            return;
        }
        if (!straight) return;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            bgra[i] = (byte)((bgra[i] * a + 127) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _queue.CompleteAdding();
    }

    // ---- shortcut arrow overlay ------------------------------------------------------------

    /// <summary>系统图像列表的四个尺寸档：快捷方式箭头也按原尺寸从对应档取，和 Explorer 一样清晰。</summary>
    private static readonly (int List, int Size)[] ArrowLists = [(1, 16), (0, 32), (2, 48), (4, 256)];

    private static readonly object s_arrowLock = new();
    private static readonly Picture?[] s_arrows = new Picture?[ArrowLists.Length];
    private static readonly bool[] s_arrowTried = new bool[ArrowLists.Length];

    /// <summary>
    /// 系统自带的快捷方式箭头角标（和 Explorer 显示的一样），按尺寸档从系统图像列表取。
    /// 只在第一次需要该档时提取一次；取不到就返回 null，图标照旧显示。
    /// </summary>
    private static (Picture Px, int Size)? ShortcutArrow(int slot)
    {
        lock (s_arrowLock)
        {
            if (!s_arrowTried[slot])
            {
                s_arrowTried[slot] = true;
                var (list, size) = ArrowLists[slot];
                try { s_arrows[slot] = ExtractShortcutArrow(list, size); } catch { s_arrows[slot] = null; }
            }
            return s_arrows[slot] is { } px ? (px, ArrowLists[slot].Size) : null;
        }
    }

    /// <summary>
    /// 在同一个系统图像列表里，把同一个系统图标分别叠上、不叠上快捷方式箭头各画一遍，
    /// 两张图不同的地方就是箭头的范围；再用两组不同底色的图标做差，反解出箭头自己的颜色和透明度
    /// （只取系统原图，不重画）。
    /// </summary>
    private static unsafe Picture? ExtractShortcutArrow(int listId, int size)
    {
        // 系统用 overlay 槽位 2 做快捷方式箭头；读不到标准映射时也按这个默认槽位试。
        int overlay = Native.SHGetIconOverlayIndexW(Path.Combine(Environment.SystemDirectory, "shell32.dll"), 29);
        if (overlay <= 0) overlay = 2;
        if (Native.SHGetImageList(listId, typeof(IImageList).GUID, out nint p) < 0 || p == 0) return null;
        var list = ComHelper.Wrap<IImageList>(p);
        try
        {
            int S = size;
            byte[]? base1 = null, over1 = null;
            int bx0 = 0, by0 = 0, bx1 = -1, by1 = -1, index1 = -1;
            for (int index = 0; index < 40 && over1 is null; index++)
            {
                var b = DrawListIcon(list, index, 0, S);
                if (b.Length == 0) continue;
                var c = DrawListIcon(list, index, overlay, S);
                if (c.Length == 0) continue;
                if (DiffBounds(b, c, S, out int x0, out int y0, out int x1, out int y1))
                    (index1, base1, over1, bx0, by0, bx1, by1) = (index, b, c, x0, y0, x1, y1);
            }
            if (base1 is null || over1 is null) return null;

            // 第二张底色不同的底图，用来把箭头和它下面的图标分开。
            byte[]? base2 = null, over2 = null;
            for (int index = 0; index < 40 && over2 is null; index++)
            {
                if (index == index1) continue;
                var b = DrawListIcon(list, index, 0, S);
                if (b.Length == 0 || ColorDistance(base1, b, S, bx0, by0, bx1, by1) < 24) continue;
                var c = DrawListIcon(list, index, overlay, S);
                if (c.Length == 0) continue;
                (base2, over2) = (b, c);
            }

            int w = bx1 - bx0 + 1, h = by1 - by0 + 1;
            if (w <= 0 || h <= 0) return null;
            var arrow = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int si = ((by0 + y) * S + bx0 + x) * 4, di = (y * w + x) * 4;
                    float alpha;
                    if (base2 is not null && over2 is not null)
                    {
                        int ch = -1, best = 11;
                        for (int k = 0; k < 3; k++)
                        {
                            int d = Math.Abs(base1[si + k] - base2[si + k]);
                            if (d > best) { best = d; ch = k; }
                        }
                        if (ch >= 0)
                        {
                            // C1 = a·O + (1-a)·B1，C2 = a·O + (1-a)·B2 → 1-a = (C1-C2)/(B1-B2)
                            float denom = base1[si + ch] - base2[si + ch];
                            alpha = 1 - Math.Clamp((over1[si + ch] - over2[si + ch]) / denom, 0f, 1f);
                        }
                        else alpha = Differs(base1, over1, si) || Differs(base2, over2, si) ? 1 : 0;
                    }
                    else alpha = Differs(base1, over1, si) ? 1 : 0;
                    if (alpha <= 0.002f) continue;
                    int aByte = Math.Clamp((int)MathF.Round(alpha * 255), 0, 255);
                    float rest = 1 - alpha;
                    for (int k = 0; k < 3; k++)
                    {
                        int v = (int)MathF.Round(over1[si + k] - rest * base1[si + k]);
                        arrow[di + k] = (byte)Math.Clamp(v, 0, aByte);
                    }
                    arrow[di + 3] = (byte)aByte;
                }
            return new Picture(w, h, arrow);
        }
        finally { ComHelper.Dispose(list); }
    }

    private static unsafe byte[] DrawListIcon(IImageList list, int index, int overlay, int size)
    {
        nint screen = Native.GetDC(0);
        if (screen == 0) return [];
        try
        {
            var bi = CreateTopDown32BppHeader(size, size);
            nint hbmp = Native.CreateDIBSection(screen, &bi.Header, 0, out nint bits, 0, 0);
            if (hbmp == 0) return [];
            nint dc = Native.CreateCompatibleDC(screen);
            try
            {
                if (dc == 0) return [];
                nint old = Native.SelectObject(dc, hbmp);
                try
                {
                    new Span<byte>((void*)bits, size * size * 4).Clear();
                    IMAGELISTDRAWPARAMS p = default;
                    p.cbSize = (uint)sizeof(IMAGELISTDRAWPARAMS);
                    p.i = index;
                    p.hdcDst = dc;
                    p.cx = size;
                    p.cy = size;
                    p.fStyle = Native.ILD_TRANSPARENT | (uint)(overlay << 8); // INDEXTOOVERLAYMASK
                    p.dwRop = 0x00CC0020; // SRCCOPY
                    if (list.Draw(&p) < 0) return [];
                    var px = new byte[size * size * 4];
                    new ReadOnlySpan<byte>((void*)bits, px.Length).CopyTo(px);
                    return px;
                }
                finally { Native.SelectObject(dc, old); }
            }
            finally
            {
                if (dc != 0) Native.DeleteDC(dc);
                Native.DeleteObject(hbmp);
            }
        }
        finally { Native.ReleaseDC(0, screen); }
    }

    /// <summary>两张图不同像素的范围（箭头总在左下角，范围之外就是普通图标）。</summary>
    private static bool DiffBounds(byte[] a, byte[] b, int size, out int x0, out int y0, out int x1, out int y1)
    {
        x0 = size; y0 = size; x1 = -1; y1 = -1;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int i = (y * size + x) * 4;
                if (Math.Abs(a[i] - b[i]) <= 8 && Math.Abs(a[i + 1] - b[i + 1]) <= 8 && Math.Abs(a[i + 2] - b[i + 2]) <= 8) continue;
                x0 = Math.Min(x0, x);
                x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y);
                y1 = Math.Max(y1, y);
            }
        return x1 >= x0;
    }

    /// <summary>两张底图在箭头区域的平均颜色差（隔点抽查就够了）。</summary>
    private static int ColorDistance(byte[] a, byte[] b, int size, int x0, int y0, int x1, int y1)
    {
        long sum = 0;
        int n = 0;
        for (int y = y0; y <= y1; y += 2)
            for (int x = x0; x <= x1; x += 2)
            {
                int i = (y * size + x) * 4;
                sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
                n += 3;
            }
        return n == 0 ? 0 : (int)(sum / n);
    }

    private static bool Differs(byte[] a, byte[] b, int i) =>
        Math.Abs(a[i] - b[i]) > 2 || Math.Abs(a[i + 1] - b[i + 1]) > 2 || Math.Abs(a[i + 2] - b[i + 2]) > 2;


    /// <summary>把系统的快捷方式箭头角标叠到图标左下角（大小、位置和 Explorer 一致）。</summary>
    private static Picture AddShortcutArrow(Picture px)
    {
        int scale = Math.Max(px.Width, px.Height);
        int slot = scale <= 20 ? 0 : scale <= 40 ? 1 : scale <= 72 ? 2 : 3;
        var found = ShortcutArrow(slot);
        if (found is not { Px.Width: > 0, Px.Height: > 0 } && slot != 3) found = ShortcutArrow(3); // 备用：256px 档
        if (found is not { } f || f.Px.Width <= 0 || f.Px.Height <= 0) return px;
        var arrow = f.Px;
        int src = f.Size;
        int aw = Math.Max(1, (int)MathF.Round(arrow.Width * scale / (float)src));
        int ah = Math.Max(1, (int)MathF.Round(arrow.Height * scale / (float)src));
        var a = arrow.Width == aw && arrow.Height == ah ? arrow : arrow.FitTo(Math.Max(aw, ah));
        int y0 = px.Height - a.Height;
        if (y0 < 0 || a.Width > px.Width) return px;
        var dst = px.Bgra;
        var srcPixels = a.Bgra;
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
            {
                int si = (y * a.Width + x) * 4, di = ((y0 + y) * px.Width + x) * 4;
                int sa = srcPixels[si + 3];
                if (sa == 0) continue;
                if (sa == 255)
                {
                    dst[di] = srcPixels[si]; dst[di + 1] = srcPixels[si + 1]; dst[di + 2] = srcPixels[si + 2]; dst[di + 3] = 255;
                    continue;
                }
                int keep = 255 - sa;
                dst[di] = (byte)(srcPixels[si] + (dst[di] * keep + 127) / 255);
                dst[di + 1] = (byte)(srcPixels[si + 1] + (dst[di + 1] * keep + 127) / 255);
                dst[di + 2] = (byte)(srcPixels[si + 2] + (dst[di + 2] * keep + 127) / 255);
                dst[di + 3] = (byte)(sa + (dst[di + 3] * keep + 127) / 255);
            }
        return px;
    }
}
