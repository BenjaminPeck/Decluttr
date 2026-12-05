using System.Runtime.InteropServices;

namespace Decluttr.App;

internal static class NativeMethods
{
    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(nint hwnd);
}
