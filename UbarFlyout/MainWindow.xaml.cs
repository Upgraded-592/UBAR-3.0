using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Composition;
using Windows.Graphics;
using Windows.UI;
using static Microsoft.UI.Colors;
using WinRT;
using WinRT.Interop;

namespace UbarFlyout;

public sealed partial class MainWindow : Window
{
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRoundRectRgn(
        int left,
        int top,
        int right,
        int bottom,
        int ellipseWidth,
        int ellipseHeight);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowRgn(
        IntPtr hWnd,
        IntPtr hRgn,
        bool redraw);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private static void ApplyRoundedRegion(
        IntPtr hwnd,
        int width,
        int height,
        int radius)
    {
        IntPtr region = CreateRoundRectRgn(
            0,
            0,
            width + 1,
            height + 1,
            radius * 2,
            radius * 2);

        if (region == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        if (SetWindowRgn(hwnd, region, true) == 0)
        {
            int error = Marshal.GetLastWin32Error();
            DeleteObject(region);
            throw new Win32Exception(error);
        }

        // Windows owns the region after SetWindowRgn succeeds.
    }
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private const long WS_POPUP = 0x80000000L;
    private const long WS_CAPTION = 0x00C00000L;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_SYSMENU = 0x00080000L;
    private const long WS_MINIMIZEBOX = 0x00020000L;
    private const long WS_MAXIMIZEBOX = 0x00010000L;

    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;

    private const uint SW_HIDE = 0;
    private const uint SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private MainPage? _page;
    private bool _isVisible;

    public MainWindow()
    {
        InitializeComponent();

        // WinUI 3 draws through DirectComposition. WS_EX_LAYERED alone does not
        // make its XAML surface transparent; give the composition tree an actual
        // alpha-zero system backdrop instead. This is the important transparency fix.

        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow;

        RootFrame.Navigate(typeof(MainPage));
        _page = RootFrame.Content as MainPage;

        if (_page is not null)
        {
            _page.DismissRequested += (_, _) => HideFlyout();
        }

        ConfigureOverlayWindow();
        HideFlyout();
    }

    /// <summary>
    /// Shows the full-screen transparent host. The actual flyout panel is drawn
    /// inside MainPage at the requested screen position.
    /// </summary>
    public void ShowFlyout(
        int screenX,
        int screenY,
        int width = 360,
        int height = 390,
        string flyoutId = "calendar")
    {
        if (string.Equals(flyoutId, "bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            width = 500;
            height = 450;
        }
        if (string.Equals(flyoutId, "wifi", StringComparison.OrdinalIgnoreCase))
        {
            width = 500;
            height = 520;
        }
        if (width < 1 || height < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "Flyout dimensions must be positive.");

        if (_page is null)
            return;

        var display = DisplayArea.GetFromPoint(new PointInt32(screenX, screenY), DisplayAreaFallback.Nearest);
        var area = display.WorkArea;

        // Position the panel relative to the overlay window's monitor work-area origin.
        _page.SetFlyoutBounds(screenX - area.X, screenY - area.Y, width, height);
        _appWindow.MoveAndResize(area);

        if (!SetWindowPos(_hwnd, HWND_TOPMOST, area.X, area.Y, area.Width, area.Height,
                SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED | SWP_NOOWNERZORDER))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        _isVisible = true;
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        _page.ShowPanel(flyoutId);
    }

    public void HideFlyout()
    {
        _isVisible = false;
        _page?.HidePanel();
        if (_hwnd != IntPtr.Zero)
            ShowWindow(_hwnd, SW_HIDE);
    }

    private void ConfigureOverlayWindow()
    {
        long style = GetWindowLongPtr(_hwnd, GWL_STYLE).ToInt64();
        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
        style |= WS_POPUP;
        SetWindowLongPtr(_hwnd, GWL_STYLE, new IntPtr(style));

        long exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        // Do not set WS_EX_LAYERED here: WinUI 3 renders via DirectComposition,
        // and the GDI layered-window color-key path is not compatible with it.
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

        // The XAML root draws transparent except for the panel.
        _appWindow.IsShownInSwitchers = false;
        _appWindow.MoveAndResize(new RectInt32(0, 0, 1, 1));

        if (!SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 1, 1,
                SWP_NOACTIVATE | SWP_FRAMECHANGED))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    //private void ConfigureTransparentComposition()
    //{
    //    this.SystemBackdrop = null; //new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
    //}

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int index) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, index)
            : new IntPtr(GetWindowLong32(hWnd, index));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, index, value)
            : new IntPtr(SetWindowLong32(hWnd, index, value.ToInt32()));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, uint nCmdShow);
}
