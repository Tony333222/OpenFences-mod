using OpenFences.App;
using OpenFences.Interop;
using OpenFences.Rendering;

namespace OpenFences.Fences;

/// <summary>
/// 拖动栅栏时显示的对齐参考线：竖线 + 横线两条置顶、点透的细线窗口。
/// 只在某轴确实吸附到屏幕边或别的栅栏时显示；内容只在尺寸/颜色变化时重画一次，移动仅 SetWindowPos。
/// 只在拖动期间存在并显示，平时隐藏，不参与渲染循环。
/// </summary>
internal sealed class AlignmentGuides : IDisposable
{
    private const int Thickness = 2;

    private sealed class Line : Win32Window
    {
        private readonly bool _vertical;
        private readonly Canvas _canvas = new();
        private uint _color;
        private int _w, _h;
        private bool _drawn, _visible;
        private int _x = int.MinValue, _y = int.MinValue;

        public Line(bool vertical) => _vertical = vertical;

        public void Show(int at, int start, int end, uint color)
        {
            if (Hwnd == 0)
                Create(Native.WS_EX_LAYERED | Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW
                        | 0x20 /*WS_EX_TRANSPARENT*/ | 0x08000000 /*WS_EX_NOACTIVATE*/,
                    Native.WS_POPUP, 0, 0, Thickness, Thickness, 0, "OpenFences guides");
            int length = Math.Max(1, end - start), w = _vertical ? Thickness : length, h = _vertical ? length : Thickness;
            if (!_drawn || _color != color || _w != w || _h != h)
            {
                _canvas.Resize(w, h);
                for (int row = 0; row < h; row++) _canvas.Row(row).Fill(color);
                _canvas.Present(Hwnd);
                (_color, _w, _h, _drawn) = (color, w, h, true);
            }
            int x = _vertical ? at : start, y = _vertical ? start : at;
            if (_visible && x == _x && y == _y) return;
            Native.SetWindowPos(Hwnd, -1 /*HWND_TOPMOST*/, x, y, w, h, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            (_x, _y, _visible) = (x, y, true);
        }

        public void Hide()
        {
            if (!_visible) return;
            _visible = false;
            _x = _y = int.MinValue;
            if (Hwnd != 0) Native.ShowWindow(Hwnd, Native.SW_HIDE);
        }

        protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
        {
            handled = false;
            return 0;
        }

        public override void Dispose()
        {
            _canvas.Dispose();
            base.Dispose();
        }
    }

    private readonly Line _vertical = new(true), _horizontal = new(false);
    private bool _active;

    /// <summary>显示吸附到的参考线（屏幕坐标）；某轴为 null 则隐藏该轴。</summary>
    public void Show(int? x, int? y, uint color)
    {
        var vs = Native.VirtualScreen();
        if (x is { } gx) _vertical.Show(gx, vs.Top, vs.Bottom, color); else _vertical.Hide();
        if (y is { } gy) _horizontal.Show(gy, vs.Left, vs.Right, color); else _horizontal.Hide();
        _active = x is not null || y is not null;
    }

    public void Hide()
    {
        if (!_active) return;
        _active = false;
        _vertical.Hide();
        _horizontal.Hide();
    }

    public void Dispose()
    {
        _vertical.Dispose();
        _horizontal.Dispose();
    }
}
