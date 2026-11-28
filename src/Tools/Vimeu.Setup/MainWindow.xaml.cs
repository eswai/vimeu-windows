using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;

namespace Vimeu.Setup;

public partial class MainWindow : Window
{
    private const string UninstallRegPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Vimeu";
    private const string AppVersion = "0.1.0";
    private readonly string _installDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Vimeu");
    private readonly bool _uninstallMode;

    public MainWindow(bool uninstallMode)
    {
        _uninstallMode = uninstallMode;
        InitializeComponent();
        InstallDirBox.Text = _installDir;

        bool alreadyInstalled = File.Exists(Path.Combine(_installDir, "VimeuTip64.dll"));
        if (alreadyInstalled)
            InstallButton.Content = "更新インストール";
        UninstallButton.IsEnabled = alreadyInstalled;

        if (_uninstallMode)
        {
            SubtitleText.Text = "Vimeu IME をアンインストールします";
            InstallButton.Visibility = Visibility.Collapsed;
            Log("「アンインストール」をクリックすると Vimeu IME を削除します。");
        }
        else
        {
            Log(alreadyInstalled
                ? "既存の Vimeu IME が見つかりました。「更新インストール」で最新版へ更新できます。"
                : "「インストール」をクリックして Vimeu IME をセットアップします。");
        }
    }

    private void Log(string message)
    {
        Dispatcher.Invoke(() =>
        {
            LogBox.AppendText(message + Environment.NewLine);
            LogBox.ScrollToEnd();
        });
    }

    private void SetProgress(double value) => Dispatcher.Invoke(() => Progress.Value = value);

    private void SetBusy(bool busy)
    {
        InstallButton.IsEnabled = !busy;
        UninstallButton.IsEnabled = !busy && File.Exists(Path.Combine(_installDir, "VimeuTip64.dll"));
        CloseButton.IsEnabled = !busy;
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        LogBox.Clear();
        SetProgress(5);
        try
        {
            await Task.Run(RunInstall);
            SetProgress(100);
            Log("");
            Log("インストールが完了しました！");
            Log("Win + Space で入力方式から「Vimeu」を選択してください。");
            InstallButton.Content = "完了";
            InstallButton.IsEnabled = false;
            UninstallButton.IsEnabled = true;
            CloseButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Log($"エラー: {ex.Message}");
            SetBusy(false);
        }
    }

    private async void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        LogBox.Clear();
        SetProgress(10);
        try
        {
            await Task.Run(RunUninstall);
            SetProgress(100);
            Log("");
            Log("アンインストールが完了しました。");
            UninstallButton.IsEnabled = false;
            InstallButton.Content = "インストール";
            InstallButton.IsEnabled = !_uninstallMode;
            CloseButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Log($"エラー: {ex.Message}");
            SetBusy(false);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void RunInstall()
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        using Stream? payloadStream = asm.GetManifestResourceStream("Vimeu.Setup.payload.zip");
        if (payloadStream is null)
            throw new InvalidOperationException("インストーラにペイロード (payload.zip) が含まれていません。scripts\\build-installer.ps1 でビルドしてください。");

        Log("1/5 VimeuHost を停止しています...");
        StopVimeuHost();
        SetProgress(15);

        Directory.CreateDirectory(_installDir);

        // Clean old renamed DLLs no longer locked
        foreach (string oldFile in Directory.GetFiles(_installDir, "*.old*"))
        {
            try { File.Delete(oldFile); } catch { }
        }

        // Safely rename currently locked TSF DLLs so replacement succeeds immediately
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        foreach (string dll in new[] { "VimeuTip64.dll", "VimeuTip32.dll" })
        {
            string target = Path.Combine(_installDir, dll);
            if (File.Exists(target))
                File.Move(target, $"{target}.old.{stamp}", overwrite: true);
        }

        Log($"2/5 ファイルを {_installDir} に展開しています...");
        using (var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read))
        {
            int total = Math.Max(1, archive.Entries.Count);
            int done = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                string destPath = Path.Combine(_installDir, entry.FullName);
                string? destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);
                entry.ExtractToFile(destPath, overwrite: true);
                done++;
                SetProgress(15 + (done * 50.0 / total));
            }
        }

        Log("3/5 AppContainer (UWP/Edge) アクセス権限を設定しています...");
        RunProcess("icacls.exe", $"\"{_installDir}\" /grant \"*S-1-15-2-1:(OI)(CI)(RX)\" /T /Q");
        SetProgress(75);

        Log("4/5 Windows TSF IME プロファイルを登録しています...");
        string regExe = Path.Combine(_installDir, "vimeu-reg.exe");
        string dll64 = Path.Combine(_installDir, "VimeuTip64.dll");
        string dll32 = Path.Combine(_installDir, "VimeuTip32.dll");
        string iconIco = Path.Combine(_installDir, "vimeu.ico");
        string hostExe = Path.Combine(_installDir, "VimeuHost.exe");

        string regArgs = $"register --dll64 \"{dll64}\" --host \"{hostExe}\"";
        if (File.Exists(dll32)) regArgs += $" --dll32 \"{dll32}\"";
        if (File.Exists(iconIco)) regArgs += $" --icon \"{iconIco}\"";

        int rc = RunProcess(regExe, regArgs);
        if (rc != 0)
            throw new InvalidOperationException($"vimeu-reg register が終了コード {rc} で失敗しました。");
        SetProgress(88);

        // Register in Windows "Installed Apps" (Add/Remove Programs)
        WriteUninstallEntry(iconIco);

        Log("5/5 VimeuHost を起動しています...");
        // Launch via explorer.exe so VimeuHost starts at Medium Integrity (non-elevated) in the user's session.
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{hostExe}\"",
            UseShellExecute = false,
        });
    }

    private void RunUninstall()
    {
        Log("1/3 Windows TSF IME プロファイルを解除しています...");
        string regExe = Path.Combine(_installDir, "vimeu-reg.exe");
        if (File.Exists(regExe))
            _ = RunProcess(regExe, "unregister");
        SetProgress(40);

        Log("2/3 VimeuHost を停止しています...");
        StopVimeuHost();
        SetProgress(65);

        Log("3/3 インストールファイルを削除しています...");
        using (RegistryKey? hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        {
            hklm.DeleteSubKeyTree(UninstallRegPath, throwOnMissingSubKey: false);
        }

        if (Directory.Exists(_installDir))
        {
            foreach (string file in Directory.GetFiles(_installDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); } catch { }
            }
            try { Directory.Delete(_installDir, recursive: true); } catch { }
        }
    }

    private void WriteUninstallEntry(string iconIco)
    {
        string uninstallerCopy = Path.Combine(_installDir, "VimeuUninstall.exe");
        try
        {
            string? selfPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(selfPath) &&
                !string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallerCopy), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfPath, uninstallerCopy, overwrite: true);
            }
        }
        catch { }

        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey key = hklm.CreateSubKey(UninstallRegPath);
        key.SetValue("DisplayName", "Vimeu IME");
        key.SetValue("DisplayVersion", AppVersion);
        key.SetValue("Publisher", "Vimeu");
        key.SetValue("InstallLocation", _installDir);
        if (File.Exists(iconIco))
            key.SetValue("DisplayIcon", iconIco);
        key.SetValue("UninstallString", $"\"{uninstallerCopy}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void StopVimeuHost()
    {
        foreach (Process p in Process.GetProcessesByName("VimeuHost"))
        {
            try
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(2000);
            }
            catch { }
            finally { p.Dispose(); }
        }
        Thread.Sleep(250);
    }

    private static int RunProcess(string fileName, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException($"プロセスを起動できませんでした: {fileName}");
        proc.WaitForExit();
        return proc.ExitCode;
    }
}
