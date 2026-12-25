using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using VideoTriage.Services;

namespace VideoTriage.Controls;

/// <summary>
/// Lightweight native Win32 HwndHost with a solid BLACK_BRUSH background for LibVLC video rendering.
/// Avoids LibVLCSharp.WPF VideoView's transparent ForegroundWindow and white-background airspace bugs.
/// </summary>
public sealed class VlcVideoHost : HwndHost
{
    private const string WindowClassName = "VideoTriageVlcSurfaceClass";
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_DISABLED = 0x08000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_VREDRAW = 0x0001;
    private const uint CS_DBLCLKS = 0x0008;
    private const int BLACK_BRUSH = 4;

    private static bool _classRegistered;
    private static readonly object ClassLock = new();

    private IntPtr _hwnd;

    public static readonly DependencyProperty PlayerControllerProperty = DependencyProperty.Register(
        nameof(PlayerController),
        typeof(VlcPlayerController),
        typeof(VlcVideoHost),
        new PropertyMetadata(null, OnPlayerControllerChanged));

    public VlcPlayerController? PlayerController
    {
        get => (VlcPlayerController?)GetValue(PlayerControllerProperty);
        set => SetValue(PlayerControllerProperty, value);
    }

    private static void OnPlayerControllerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not VlcVideoHost host)
        {
            return;
        }

        if (e.OldValue is VlcPlayerController oldController && host._hwnd != IntPtr.Zero)
        {
            oldController.DetachVideoWindow(host._hwnd);
        }

        if (e.NewValue is VlcPlayerController newController && host._hwnd != IntPtr.Zero)
        {
            newController.AttachVideoWindow(host._hwnd);
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureWindowClassRegistered();

        IntPtr hInstance = GetModuleHandleW(null);
        int width = Math.Max(1, (int)ActualWidth);
        int height = Math.Max(1, (int)ActualHeight);

        // WS_DISABLED lets Win32 pass all mouse wheel/click events through to MainWindow while D3D11 renders normally.
        _hwnd = CreateWindowExW(
            dwExStyle: 0,
            lpClassName: WindowClassName,
            lpWindowName: string.Empty,
            dwStyle: WS_CHILD | WS_VISIBLE | WS_DISABLED | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            x: 0,
            y: 0,
            nWidth: width,
            nHeight: height,
            hWndParent: hwndParent.Handle,
            hMenu: IntPtr.Zero,
            hInstance: hInstance,
            lpParam: IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"CreateWindowExW failed for VlcVideoHost (Win32 error: {Marshal.GetLastWin32Error()}).");
        }

        PlayerController?.AttachVideoWindow(_hwnd);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_hwnd != IntPtr.Zero)
        {
            PlayerController?.DetachVideoWindow(_hwnd);
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private static void EnsureWindowClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered)
            {
                return;
            }

            IntPtr user32 = GetModuleHandleW("user32.dll");
            IntPtr defWndProc = GetProcAddress(user32, "DefWindowProcW");
            IntPtr hInstance = GetModuleHandleW(null);

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = defWndProc,
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = hInstance,
                hIcon = IntPtr.Zero,
                hCursor = IntPtr.Zero,
                hbrBackground = GetStockObject(BLACK_BRUSH),
                lpszMenuName = null,
                lpszClassName = WindowClassName,
                hIconSm = IntPtr.Zero
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    throw new InvalidOperationException($"RegisterClassExW failed (Win32 error: {err}).");
                }
            }

            _classRegistered = true;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
}
