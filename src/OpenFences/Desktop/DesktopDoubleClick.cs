using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Interop;

namespace OpenFences.Desktop;

/// <summary>
/// 全局低级鼠标钩子（WH_MOUSE_LL）：只识别“可能的双击”（两次左键按下在系统双击时间内、位置在双击范围内），
/// 然后把屏幕坐标 Post 给主窗口去判断是不是桌面空白。回调里只做整数比较，不碰 UI/COM。
/// </summary>
internal sealed unsafe class DesktopDoubleClick(nint notifyWindow, uint message) : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int SM_CXDOUBLECLK = 36, SM_CYDOUBLECLK = 37;
    private static nint s_notify;
    private static uint s_message;
    private static bool s_hasLast;
    private static long s_lastTick;
    private static POINT s_lastPoint;
    private nint _hook;

    public void Start()
    {
        (s_notify, s_message) = (notifyWindow, message);
        _hook = Native.SetWindowsHookExW(WH_MOUSE_LL, &HookProc, Native.GetModuleHandleW(null), 0);
        if (_hook == 0) Log.Error("Could not install the desktop double-click hook.");
    }

    [UnmanagedCallersOnly]
    private static nint HookProc(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && wParam == Native.WM_LBUTTONDOWN)
        {
            var ms = (MSLLHOOKSTRUCT*)lParam;
            long now = Environment.TickCount64;
            bool dbl = s_hasLast && now - s_lastTick <= Native.GetDoubleClickTime()
                && Math.Abs(ms->pt.X - s_lastPoint.X) <= Native.GetSystemMetrics(SM_CXDOUBLECLK)
                && Math.Abs(ms->pt.Y - s_lastPoint.Y) <= Native.GetSystemMetrics(SM_CYDOUBLECLK);
            if (dbl)
            {
                s_hasLast = false; // 三次连击不会触发两次
                long packed = ((long)(ms->pt.Y & 0xFFFF) << 16) | (uint)(ms->pt.X & 0xFFFF);
                Native.PostMessageW(s_notify, s_message, 0, (nint)packed);
            }
            else
            {
                s_hasLast = true;
                s_lastTick = now;
                s_lastPoint = ms->pt;
            }
        }
        return Native.CallNextHookEx(0, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != 0) Native.UnhookWindowsHookEx(_hook);
        _hook = 0;
    }
}
