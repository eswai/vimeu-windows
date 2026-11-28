using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Vimeu.Tsf;

/// <summary>
/// Windows 10/11 taskbar IME mode indicator (<c>GUID_LBI_INPUTMODE</c>) displaying
/// <c>あ</c> (Japanese input) or <c>A</c> (Direct alphanumeric input).
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class LangBarIndicator : ITfLangBarItemButton, ITfSource
{
    private const uint TF_LBI_STYLE_SHOWNINTRAY = 0x00000002;
    private const uint TF_LBI_STYLE_BTN_BUTTON = 0x00010000;
    private const uint TF_LBI_ICON = 0x00000001;
    private const uint TF_LBI_TEXT = 0x00000002;
    private const uint TF_LBI_TOOLTIP = 0x00000004;
    private const uint SinkCookie = 1;

    private readonly Func<bool> _getIsOpen;
    private readonly Action _onToggleClick;
    private ITfLangBarItemSink? _sink;

    public LangBarIndicator(Func<bool> getIsOpen, Action onToggleClick)
    {
        _getIsOpen = getIsOpen;
        _onToggleClick = onToggleClick;
    }

    public void NotifyUpdated()
    {
        _sink?.OnUpdate(TF_LBI_ICON | TF_LBI_TEXT | TF_LBI_TOOLTIP);
    }

    // ── ITfLangBarItem ──────────────────────────────────────────────────────

    public int GetInfo(out TfLangBarItemInfo pInfo)
    {
        pInfo = new TfLangBarItemInfo
        {
            ClsidService = VimeuGuids.TextServiceClsid,
            GuidItem = VimeuGuids.GuidLbiInputMode,
            DwStyle = TF_LBI_STYLE_BTN_BUTTON | TF_LBI_STYLE_SHOWNINTRAY,
            UlSort = 0,
        };
        const string desc = "Vimeu Input Mode";
        fixed (char* dst = pInfo.SzDescription)
        {
            for (int i = 0; i < desc.Length && i < 31; i++)
                dst[i] = desc[i];
            dst[Math.Min(desc.Length, 31)] = '\0';
        }
        return TsfConstants.S_OK;
    }

    public int GetStatus(out uint pdwStatus)
    {
        pdwStatus = 0;
        return TsfConstants.S_OK;
    }

    public int Show(bool fShow) => TsfConstants.E_NOTIMPL;

    public int GetTooltipString(out nint pbstrToolTip)
    {
        string tip = _getIsOpen() ? "Vimeu: 日本語入力 (あ)" : "Vimeu: 直接入力 (A)";
        pbstrToolTip = Marshal.StringToBSTR(tip);
        return TsfConstants.S_OK;
    }

    // ── ITfLangBarItemButton ────────────────────────────────────────────────

    public int OnClick(int click, Win32Point pt, in Win32Rect prcArea)
    {
        _onToggleClick();
        return TsfConstants.S_OK;
    }

    public int InitMenu(nint pMenu) => TsfConstants.E_NOTIMPL;
    public int OnMenuSelect(uint wID) => TsfConstants.E_NOTIMPL;

    public int GetIcon(out nint phIcon)
    {
        bool isOpen = _getIsOpen();
        phIcon = CreateModeIcon(isOpen ? "あ" : "A");
        return phIcon != 0 ? TsfConstants.S_OK : TsfConstants.E_FAIL;
    }

    public int GetText(out nint pbstrText)
    {
        pbstrText = Marshal.StringToBSTR(_getIsOpen() ? "あ" : "A");
        return TsfConstants.S_OK;
    }

    // ── ITfSource ───────────────────────────────────────────────────────────

    public int AdviseSink(in Guid riid, nint punk, out uint pdwCookie)
    {
        pdwCookie = TsfConstants.TF_INVALID_COOKIE;
        if (riid != VimeuGuids.IidITfLangBarItemSink || punk == 0)
            return TsfConstants.E_NOINTERFACE;

        _sink = (ITfLangBarItemSink)DllExports.ComWrappers.GetOrCreateObjectForComInstance(punk, CreateObjectFlags.None);
        pdwCookie = SinkCookie;
        return TsfConstants.S_OK;
    }

    public int UnadviseSink(uint dwCookie)
    {
        if (dwCookie != SinkCookie) return TsfConstants.E_INVALIDARG;
        _sink = null;
        return TsfConstants.S_OK;
    }

    // ── Crisp GDI HICON Renderer (あ / A) ───────────────────────────────────

    private static nint CreateModeIcon(string glyph)
    {
        const int size = 32;
        bool lightTaskbar = IsLightTaskbar();
        // High-contrast glyph color for Windows 11 taskbar
        uint textColor = lightTaskbar ? 0x001A1A1Au : 0x00FFFFFFu;

        nint screenDc = GetDC(0);
        nint memDc = CreateCompatibleDC(screenDc);
        var bmi = new BitmapInfoHeader
        {
            BiSize = (uint)sizeof(BitmapInfoHeader),
            BiWidth = size,
            BiHeight = -size, // top-down DIB
            BiPlanes = 1,
            BiBitCount = 32,
            BiCompression = 0, // BI_RGB
        };

        void* bits = null;
        nint colorBmp = CreateDIBSection(memDc, &bmi, 0, &bits, 0, 0);
        nint maskBmp = CreateBitmap(size, size, 1, 1, null);
        nint font = CreateFontW(-26, 0, 0, 0, 600, 0, 0, 0, 128, 0, 0, 4 /* ANTIALIASED_QUALITY */, 0, "Yu Gothic UI");

        try
        {
            if (colorBmp == 0 || bits == null) return 0;

            // Clear to transparent black
            new Span<byte>(bits, size * size * 4).Clear();

            nint oldBmp = SelectObject(memDc, colorBmp);
            nint oldFont = font != 0 ? SelectObject(memDc, font) : 0;
            try
            {
                SetBkMode(memDc, 1 /* TRANSPARENT */);
                SetTextColor(memDc, textColor);
                var rect = new Win32Rect { Left = 0, Top = 0, Right = size, Bottom = size };
                fixed (char* pGlyph = glyph)
                {
                    DrawTextW(memDc, pGlyph, glyph.Length, &rect, 0x0001 | 0x0004 | 0x0020 | 0x0800 /* CENTER|VCENTER|SINGLELINE|NOPREFIX */);
                }
            }
            finally
            {
                if (oldFont != 0) SelectObject(memDc, oldFont);
                SelectObject(memDc, oldBmp);
            }

            // GDI DrawText leaves alpha=0 on drawn pixels; synthesize proper premultiplied alpha from luminance.
            uint* px = (uint*)bits;
            for (int i = 0; i < size * size; i++)
            {
                uint c = px[i];
                byte b = (byte)(c & 0xFF);
                byte g = (byte)((c >> 8) & 0xFF);
                byte r = (byte)((c >> 16) & 0xFF);
                if (r != 0 || g != 0 || b != 0)
                {
                    if (lightTaskbar)
                    {
                        // Dark text on transparent: intensity is derived from non-zero channel
                        px[i] = 0xFF1A1A1Au;
                    }
                    else
                    {
                        byte a = Math.Max(r, Math.Max(g, b));
                        px[i] = ((uint)a << 24) | ((uint)a << 16) | ((uint)a << 8) | a;
                    }
                }
            }

            var iconInfo = new IconInfo
            {
                FIcon = 1,
                HbmMask = maskBmp,
                HbmColor = colorBmp,
            };
            return CreateIconIndirect(&iconInfo);
        }
        finally
        {
            if (font != 0) DeleteObject(font);
            if (maskBmp != 0) DeleteObject(maskBmp);
            if (colorBmp != 0) DeleteObject(colorBmp);
            if (memDc != 0) DeleteDC(memDc);
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    private static bool IsLightTaskbar()
    {
        nint HKEY_CURRENT_USER = unchecked((nint)0x80000001);
        if (RegOpenKeyExW(HKEY_CURRENT_USER, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", 0, 0x20019 /* KEY_READ */, out nint hKey) != 0)
            return false;
        try
        {
            uint val = 0;
            uint size = sizeof(uint);
            if (RegQueryValueExW(hKey, "SystemUsesLightTheme", 0, out _, &val, ref size) == 0)
                return val != 0;
            return false;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int FIcon;
        public uint XHotspot;
        public uint YHotspot;
        public nint HbmMask;
        public nint HbmColor;
    }

    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("user32.dll")] private static extern int DrawTextW(nint hdc, char* lpchText, int cchText, Win32Rect* lprc, uint format);
    [DllImport("user32.dll")] private static extern nint CreateIconIndirect(IconInfo* piconinfo);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, BitmapInfoHeader* pbmi, uint usage, void** ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, void* lpBits);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint hdc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily,
        string pszFaceName);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(nint hKey, string lpValueName, nint lpReserved, out uint lpType, uint* lpData, ref uint lpcbData);
    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint hKey);
}
