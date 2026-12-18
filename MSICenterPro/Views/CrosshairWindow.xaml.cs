using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MSICenterPro.Views;

/// <summary>
/// Transparent, always-on-top, mouse-transparent crosshair centered on the
/// primary display. Used by the "屏幕准星" general setting.
/// </summary>
public partial class CrosshairWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    public CrosshairWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => CenterOnPrimaryScreen();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GwlExStyle);
        exStyle |= WsExTransparent | WsExToolWindow | WsExLayered | WsExNoActivate;
        SetWindowLong(hwnd, GwlExStyle, exStyle);
    }

    private void CenterOnPrimaryScreen()
    {
        Left = SystemParameters.PrimaryScreenWidth / 2 - Width / 2;
        Top = SystemParameters.PrimaryScreenHeight / 2 - Height / 2;
    }
}
