using System.Runtime.InteropServices;
using Vimeu.Ipc;

namespace Vimeu.Tsf;

/// <summary>
/// Lightweight in-process Win32 candidate popup window with Windows 11 rounded corners,
/// plus a hidden <c>HWND_MESSAGE</c> window for marshalling async host updates onto the STA UI thread.
/// Runs at the client process's own integrity level so it works over Elevated (Admin) apps without UIPI issues.
/// </summary>
internal sealed unsafe class CandidateWindow : IDisposable
{
    public const uint WmVimeuAsyncUpdate = 0x0400 + 101; // WM_USER + 101

    private const string WindowClassName = "VimeuCandidateWindowClass";
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_BORDER = 0x00800000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint DT_LEFT = 0x0000;
    private const uint DT_VCENTER = 0x0004;
    private const uint DT_SINGLELINE = 0x0020;
    private const uint DT_NOPREFIX = 0x0800;
    private const int TRANSPARENT = 1;
    private const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint HWND_MESSAGE = new(-3);
    private static bool _classRegistered;
    private static readonly Lock ClassLock = new();

    private readonly Action _onAsyncMessage;
    private nint _hwnd;
    private nint _msgHwnd;
    private nint _font;
    private IpcCandidatePage? _page;
    private GCHandle _selfHandle;

    public nint MessageWindowHandle => _msgHwnd;

    public CandidateWindow(Action onAsyncMessage)
    {
        _onAsyncMessage = onAsyncMessage;
        _selfHandle = GCHandle.Alloc(this);
        EnsureClassRegistered();

        nint hInstance = GetModuleHandleW(null);
        _hwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            WindowClassName,
            "",
            WS_POPUP | WS_BORDER,
            0, 0, 220, 200,
            0, 0, hInstance, GCHandle.ToIntPtr(_selfHandle));

        if (_hwnd != 0)
        {
            int pref = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, &pref, sizeof(int));
        }

        _msgHwnd = CreateWindowExW(
            0,
            WindowClassName,
            "",
            0,
            0, 0, 0, 0,
            HWND_MESSAGE, 0, hInstance, GCHandle.ToIntPtr(_selfHandle));

        StaComDispatcher.AttachWindow(_msgHwnd);

        _font = CreateFontW(
            -18, 0, 0, 0, 400, 0, 0, 0, 128, 0, 0, 5, 0, "Yu Gothic UI");
    }

    public void Show(IpcCandidatePage page, Win32Rect caretRect)
    {
        if (_hwnd == 0) return;
        _page = page;

        const int rowHeight = 28;
        const int pad = 6;
        int footerHeight = page.TotalPages > 1 ? 22 : 0;
        int height = pad * 2 + page.Items.Length * rowHeight + footerHeight;

        int maxChars = 6;
        foreach (string item in page.Items)
            if (item.Length > maxChars) maxChars = item.Length;
        int width = Math.Clamp(64 + maxChars * 18, 180, 480);

        int x = caretRect.Left;
        int y = caretRect.Bottom + 4;

        // Clamp within current monitor work area
        var pt = new Win32Point { X = x, Y = y };
        nint monitor = MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
        var mi = new MonitorInfo { CbSize = sizeof(MonitorInfo) };
        if (monitor != 0 && GetMonitorInfoW(monitor, &mi))
        {
            if (x + width > mi.Work.Right) x = Math.Max(mi.Work.Left, mi.Work.Right - width);
            if (y + height > mi.Work.Bottom) y = Math.Max(mi.Work.Top, caretRect.Top - height - 4);
        }

        SetWindowPos(_hwnd, HWND_TOPMOST, x, y, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        InvalidateRect(_hwnd, null, true);
    }

    public void Hide()
    {
        _page = null;
        if (_hwnd != 0)
            ShowWindow(_hwnd, SW_HIDE);
    }

    public void PostAsyncNotification()
    {
        if (_msgHwnd != 0)
            _ = PostMessageW(_msgHwnd, WmVimeuAsyncUpdate, 0, 0);
    }

    private void Paint(nint hwnd)
    {
        PaintStruct ps;
        nint hdc = BeginPaint(hwnd, &ps);
        if (hdc == 0) return;
        try
        {
            Win32Rect client;
            GetClientRect(hwnd, &client);

            nint bgBrush = CreateSolidBrush(0x00FFFFFF); // Clean white surface
            nint selBrush = CreateSolidBrush(0x00D77800); // Windows accent blue (BGR)
            nint oldFont = _font != 0 ? SelectObject(hdc, _font) : 0;
            try
            {
                FillRect(hdc, &client, bgBrush);
                SetBkMode(hdc, TRANSPARENT);

                IpcCandidatePage? page = _page;
                if (page is not null)
                {
                    const int rowHeight = 28;
                    const int pad = 6;
                    for (int i = 0; i < page.Items.Length; i++)
                    {
                        var rowRect = new Win32Rect
                        {
                            Left = pad,
                            Top = pad + i * rowHeight,
                            Right = client.Right - pad,
                            Bottom = pad + (i + 1) * rowHeight,
                        };

                        bool selected = i == page.SelectedInPage;
                        if (selected)
                        {
                            FillRect(hdc, &rowRect, selBrush);
                            SetTextColor(hdc, 0x00FFFFFF);
                        }
                        else
                        {
                            SetTextColor(hdc, 0x001A1A1A);
                        }

                        var textRect = new Win32Rect
                        {
                            Left = rowRect.Left + 8,
                            Top = rowRect.Top,
                            Right = rowRect.Right - 8,
                            Bottom = rowRect.Bottom,
                        };
                        string label = i < 9 ? $"{i + 1}. {page.Items[i]}" : $"   {page.Items[i]}";
                        fixed (char* pText = label)
                        {
                            DrawTextW(hdc, pText, label.Length, &textRect, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
                        }
                    }

                    if (page.TotalPages > 1)
                    {
                        SetTextColor(hdc, 0x00666666);
                        var footRect = new Win32Rect
                        {
                            Left = pad + 8,
                            Top = client.Bottom - 22,
                            Right = client.Right - pad - 8,
                            Bottom = client.Bottom - 2,
                        };
                        string footer = $"{page.PageIndex + 1} / {page.TotalPages} ({page.TotalCandidates})";
                        fixed (char* pFoot = footer)
                        {
                            DrawTextW(hdc, pFoot, footer.Length, &footRect, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
                        }
                    }
                }
            }
            finally
            {
                if (oldFont != 0) SelectObject(hdc, oldFont);
                DeleteObject(bgBrush);
                DeleteObject(selBrush);
            }
        }
        finally
        {
            EndPaint(hwnd, &ps);
        }
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;
            nint hInstance = GetModuleHandleW(null);
            fixed (char* className = WindowClassName)
            {
                var wc = new WndClassExW
                {
                    CbSize = (uint)sizeof(WndClassExW),
                    Style = 0x0002 | 0x0001, // CS_HREDRAW | CS_VREDRAW
                    LpfnWndProc = &StaticWndProc,
                    HInstance = hInstance,
                    LpszClassName = className,
                };
                _ = RegisterClassExW(&wc);
            }
            _classRegistered = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint StaticWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        const uint WM_NCCREATE = 0x0081;
        const uint WM_NCDESTROY = 0x0082;
        const int GWLP_USERDATA = -21;

        try
        {
            if (msg == WM_NCCREATE)
            {
                var cs = (CreateStructW*)lParam;
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, cs->LpCreateParams);
                return DefWindowProcW(hwnd, msg, wParam, lParam);
            }

            if (msg == WM_NCDESTROY)
            {
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
                return DefWindowProcW(hwnd, msg, wParam, lParam);
            }

            if (msg == StaThreadReleaseQueue.WmVimeuReleaseCom)
            {
                StaComDispatcher.DrainCurrentThread();
                return 0;
            }

            nint userData = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
            if (userData != 0)
            {
                var handle = GCHandle.FromIntPtr(userData);
                if (handle.Target is CandidateWindow self)
                {
                    if (msg == WmVimeuAsyncUpdate)
                    {
                        self._onAsyncMessage();
                        return 0;
                    }
                    if (msg == WM_ERASEBKGND)
                        return 1;
                    if (msg == WM_PAINT)
                    {
                        self.Paint(hwnd);
                        return 0;
                    }
                }
            }

            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        catch
        {
            // Never allow a managed exception to escape an [UnmanagedCallersOnly] WndProc (NativeAOT FailFast).
            return 0;
        }
    }

    public void Dispose()
    {
        const int GWLP_USERDATA = -21;

        if (_msgHwnd != 0)
        {
            StaComDispatcher.DetachWindow(_msgHwnd);
            SetWindowLongPtrW(_msgHwnd, GWLP_USERDATA, 0);
            DestroyWindow(_msgHwnd);
            _msgHwnd = 0;
        }
        if (_hwnd != 0)
        {
            SetWindowLongPtrW(_hwnd, GWLP_USERDATA, 0);
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        if (_font != 0) { DeleteObject(_font); _font = 0; }
        if (_selfHandle.IsAllocated) _selfHandle.Free();
    }

    // ── Win32 Interop ───────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint CbSize;
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public nint HInstance;
        public nint HIcon;
        public nint HCursor;
        public nint HbrBackground;
        public char* LpszMenuName;
        public char* LpszClassName;
        public nint HIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreateStructW
    {
        public nint LpCreateParams;
        public nint HInstance;
        public nint HMenu;
        public nint HwndParent;
        public int Cy;
        public int Cx;
        public int Y;
        public int X;
        public int Style;
        public char* LpszName;
        public char* LpszClass;
        public uint DwExStyle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public nint Hdc;
        public int FErase;
        public Win32Rect RcPaint;
        public int FRestore;
        public int FIncUpdate;
        public fixed byte RgbReserved[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public Win32Rect Monitor;
        public Win32Rect Work;
        public uint Flags;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern ushort RegisterClassExW(WndClassExW* lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(nint hWnd, Win32Rect* lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint hWnd, PaintStruct* lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(nint hWnd, PaintStruct* lpPaint);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, Win32Rect* lpRect);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint hDC, Win32Rect* lprc, nint hbr);

    [DllImport("user32.dll")]
    private static extern int DrawTextW(nint hdc, char* lpchText, int cchText, Win32Rect* lprc, uint format);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Win32Point pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint hMonitor, MonitorInfo* lpmi);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily,
        string pszFaceName);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(nint hdc, uint color);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint dwAttribute, void* pvAttribute, int cbAttribute);
}
