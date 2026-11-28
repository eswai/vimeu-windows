using System.Drawing;
using System.Windows;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, "Local\\VimeuWindowsHost_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        _engine = new HostEngine();
        _sessionHost = new SessionHost(_engine, OpenAdjustmentWindowFromBackground);
        _pipeServer = new PipeServer(_sessionHost);
        _pipeServer.Start();

        SetupTrayIcon();
    }

    private void SetupTrayIcon()
    {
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
            Text = "Vimeu IME",
            Icon = SystemIcons.Application,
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

    private void OpenAdjustmentWindowFromBackground(string? reading)
    {
        Dispatcher.BeginInvoke(() => ShowAdjustmentWindow(reading));
    }

    public void ShowAdjustmentWindow(string? reading)
    {
        if (_engine is null) return;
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
        _pipeServer?.Dispose();
        _sessionHost?.Dispose();
        _engine?.Dispose();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }
}
