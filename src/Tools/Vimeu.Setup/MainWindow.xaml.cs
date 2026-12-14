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

        bool alreadyInstalled = IsExistingInstallPresent(_installDir);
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
        UninstallButton.IsEnabled = !busy && IsExistingInstallPresent(_installDir);
        CloseButton.IsEnabled = !busy;
    }

    private static bool IsExistingInstallPresent(string installDir) =>
        File.Exists(Path.Combine(installDir, "VimeuTip64.dll")) ||
        File.Exists(Path.Combine(installDir, "VimeuHost.exe")) ||
        File.Exists(Path.Combine(installDir, "VimeuUninstall.exe"));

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

        Directory.CreateDirectory(_installDir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        string stagingDir = Path.Combine(_installDir, $".staging_{stamp}");

        string hostTarget = Path.Combine(_installDir, "VimeuHost.exe");
        string? movedHostBackup = null;
        try
        {
            Log("1/5 ペイロードを一時領域に展開しています...");
            Directory.CreateDirectory(stagingDir);
            using (var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read))
            {
                int total = Math.Max(1, archive.Entries.Count);
                int done = 0;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string stagedPath = Path.Combine(stagingDir, entry.FullName);
                    string? stagedParent = Path.GetDirectoryName(stagedPath);
                    if (!string.IsNullOrEmpty(stagedParent))
                        Directory.CreateDirectory(stagedParent);
                    entry.ExtractToFile(stagedPath, overwrite: true);
                    done++;
                    SetProgress(5 + (done * 35.0 / total));
                }
            }

            Log("2/5 VimeuHost を停止しています...");
            // Rename VimeuHost.exe before killing running VimeuHost processes so loaded VimeuTip.dll
            // instances in other apps cannot auto-respawn VimeuHost.exe mid-update and re-lock vimeu.dic.
            if (File.Exists(hostTarget))
            {
                movedHostBackup = $"{hostTarget}.old.{stamp}";
                File.Move(hostTarget, movedHostBackup, overwrite: true);
            }
            StopVimeuHost();
            SetProgress(48);

            // Clean old renamed files that are no longer locked
            foreach (string oldFile in Directory.GetFiles(_installDir, "*.old*"))
            {
                if (string.Equals(oldFile, movedHostBackup, StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(oldFile); } catch { }
            }

            // Remove legacy managed VimeuTip.dll/pdb if left over from older installs
            foreach (string legacy in new[] { "VimeuTip.dll", "VimeuTip.pdb" })
            {
                string legacyPath = Path.Combine(_installDir, legacy);
                if (File.Exists(legacyPath))
                {
                    try { File.Delete(legacyPath); } catch { }
                }
            }

            Log($"3/5 ファイルを {_installDir} に配置しています...");
            string[] stagedFiles = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories);
            // Place VimeuHost.exe last so nothing can launch it before all DLLs and vimeu.dic are ready.
            Array.Sort(stagedFiles, static (a, b) =>
            {
                bool aIsHost = string.Equals(Path.GetFileName(a), "VimeuHost.exe", StringComparison.OrdinalIgnoreCase);
                bool bIsHost = string.Equals(Path.GetFileName(b), "VimeuHost.exe", StringComparison.OrdinalIgnoreCase);
                return aIsHost.CompareTo(bIsHost);
            });

            for (int i = 0; i < stagedFiles.Length; i++)
            {
                string src = stagedFiles[i];
                string rel = Path.GetRelativePath(stagingDir, src);
                string dst = Path.Combine(_installDir, rel);
                string? dstParent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstParent))
                    Directory.CreateDirectory(dstParent);

                ReplaceFileSafely(src, dst, stamp);
                SetProgress(48 + ((i + 1) * 20.0 / Math.Max(1, stagedFiles.Length)));
            }

            if (movedHostBackup is not null)
            {
                try { File.Delete(movedHostBackup); } catch { }
            }
        }
        finally
        {
            if (movedHostBackup is not null && !File.Exists(hostTarget) && File.Exists(movedHostBackup))
            {
                try { File.Move(movedHostBackup, hostTarget, overwrite: true); } catch { }
            }
            try
            {
                if (Directory.Exists(stagingDir))
                    Directory.Delete(stagingDir, recursive: true);
            }
            catch { }
        }

        Log("4/5 AppContainer 権限と Windows TSF IME プロファイルを登録しています...");
        RunProcess("icacls.exe", $"\"{_installDir}\" /grant \"*S-1-15-2-1:(OI)(CI)(RX)\" /T /Q");
        SetProgress(76);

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
        SetProgress(90);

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

    private static void ReplaceFileSafely(string stagedSrc, string destPath, string stamp)
    {
        if (!File.Exists(destPath))
        {
            File.Move(stagedSrc, destPath, overwrite: true);
            return;
        }

        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.Move(stagedSrc, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 3)
                {
                    StopVimeuHost();
                    Thread.Sleep(150);
                }
            }
        }

        // Destination is locked by another process (e.g. VimeuTip64.dll / VimeuTip32.dll loaded in apps):
        // rename existing file to .old.<stamp> and immediately place the new file, rolling back on failure.
        string backupPath = $"{destPath}.old.{stamp}";
        File.Move(destPath, backupPath, overwrite: true);
        try
        {
            File.Move(stagedSrc, destPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (!File.Exists(destPath) && File.Exists(backupPath))
                    File.Move(backupPath, destPath, overwrite: true);
            }
            catch { }
            throw;
        }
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
