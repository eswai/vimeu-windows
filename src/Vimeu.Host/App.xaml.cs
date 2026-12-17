using System.Drawing;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace Vimeu.Host;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private HostEngine? _engine;
    private SessionHost? _sessionHost;
    private PipeServer? _pipeServer;
    private AdjustmentWindow? _adjustmentWindow;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _liveConversionMenuItem;
    private Icon? _iconJapanese;
    private Icon? _iconDirect;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, "Local\\VimeuWindowsHost_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        _engine = new HostEngine(deferDictionaryLoad: true);
        _sessionHost = new SessionHost(_engine, OpenAdjustmentWindowFromBackground);
        _pipeServer = new PipeServer(_sessionHost);
        _pipeServer.Start();
        _ = Task.Run(() => _engine.EnsureDictionaryLoaded());

        SetupTrayIcon();
        _sessionHost.OpenStateChanged += OnOpenStateChanged;
    }

    private void SetupTrayIcon()
    {
        _iconJapanese = CreateModeTrayIcon("あ");
        _iconDirect = CreateModeTrayIcon("A");

        _liveConversionMenuItem = new WinForms.ToolStripMenuItem("ライブ変換")
        {
            Checked = _engine?.Settings.LiveConversion ?? true,
            CheckOnClick = true,
        };
        _liveConversionMenuItem.Click += (_, _) =>
        {
            if (_engine is null) return;
            _engine.Settings = _engine.Settings with { LiveConversion = _liveConversionMenuItem.Checked };
        };

        var adjustItem = new WinForms.ToolStripMenuItem("調整...");
        adjustItem.Click += (_, _) => ShowAdjustmentWindow(null);

        var exitItem = new WinForms.ToolStripMenuItem("終了");
        exitItem.Click += (_, _) => ExitHost();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_liveConversionMenuItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(adjustItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "Vimeu IME (あ - 日本語入力)",
            Icon = _iconJapanese,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _trayIcon.DoubleClick += (_, _) => ShowAdjustmentWindow(null);

        if (_engine is not null)
        {
            _engine.SettingsChanged += s =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_liveConversionMenuItem is not null)
                        _liveConversionMenuItem.Checked = s.LiveConversion;
                });
            };
        }
    }

    private void OnOpenStateChanged(bool isOpen)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_trayIcon is null) return;
            _trayIcon.Icon = isOpen ? _iconJapanese : _iconDirect;
            _trayIcon.Text = isOpen ? "Vimeu IME (あ - 日本語入力)" : "Vimeu IME (A - 直接入力)";
        });
    }

    private static Icon CreateModeTrayIcon(string glyph)
    {
        bool lightTaskbar = IsLightTaskbar();
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Yu Gothic UI", 20, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(lightTaskbar ? Color.FromArgb(26, 26, 26) : Color.White);
            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
            };
            g.DrawString(glyph, font, brush, new RectangleF(0, 0, 32, 32), sf);
        }
        nint hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static bool IsLightTaskbar()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    private void OpenAdjustmentWindowFromBackground(string? reading)
    {
        Dispatcher.BeginInvoke(() => ShowAdjustmentWindow(reading));
    }

    public void ShowAdjustmentWindow(string? reading)
    {
        if (_engine is null) return;
        _engine.EnsureDictionaryLoaded();
        if (_adjustmentWindow is null)
        {
            _adjustmentWindow = new AdjustmentWindow(_engine, hideOnClose: true);
        }
        _adjustmentWindow.OpenWithReading(reading);
    }

    private void ExitHost()
    {
        if (_adjustmentWindow is not null)
        {
            _adjustmentWindow.AllowClose();
            _adjustmentWindow.Close();
            _adjustmentWindow = null;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
        _iconJapanese?.Dispose();
        _iconDirect?.Dispose();
        _pipeServer?.Dispose();
        _sessionHost?.Dispose();
        _engine?.Dispose();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }
}
