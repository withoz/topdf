using System.Windows;
using System.Windows.Interop;

namespace Topdf;

internal static class MouseNavigation
{
    const int WmXButtonUp = 0x020C;
    const int WmAppCommand = 0x0319;
    const int BrowserBack = 1;
    const int BrowserForward = 2;

    public static void Attach(Window window, Action<int> navigate)
    {
        window.SourceInitialized += (_, _) => {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            source?.AddHook(HandleMessage);
        };

        nint HandleMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            // The original XBUTTONUP is consumed before Windows can generate the same browser command.
            var button = message switch {
                WmXButtonUp => (int)((wParam.ToInt64() >> 16) & 0xffff),
                WmAppCommand => (int)((lParam.ToInt64() >> 16) & 0x0fff),
                _ => 0
            };
            if (button is not (BrowserBack or BrowserForward)) return 0;
            handled = true;
            window.Dispatcher.InvokeAsync(() => {
                if (window.IsActive && window.IsEnabled) navigate(button == BrowserBack ? -1 : 1);
            });
            return 1;
        }
    }
}
