using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32;
using Vimeu.Tsf;

namespace Vimeu.Reg;

internal static partial class Program
{
    private const string Usage = """
usage: vimeu-reg <register|unregister> [options]

  register     Register Vimeu TSF COM DLL and Japanese IME profile (requires Administrator)
                 --dll64 <path>    Path to 64-bit VimeuTip.dll (required)
                 --dll32 <path>    Path to 32-bit VimeuTip32.dll (optional, for WOW64 apps)
                 --icon  <path>    Path to vimeu.ico for taskbar IME profile icon (optional)
                 --host  <path>    Path to VimeuHost.exe to register in user Startup (optional)

  unregister   Unregister Vimeu TSF profile and COM CLSID (requires Administrator)
""";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        string cmd = args[0].ToLowerInvariant();
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
                flags[args[i][2..]] = args[i + 1];
        }

        try
        {
            switch (cmd)
            {
                case "register":
                    if (!flags.TryGetValue("dll64", out string? dll64) || !File.Exists(dll64))
                        throw new FileNotFoundException("Missing valid --dll64 path to VimeuTip.dll");
                    Register(
                        Path.GetFullPath(dll64),
                        flags.GetValueOrDefault("dll32"),
                        flags.GetValueOrDefault("icon"),
                        flags.GetValueOrDefault("host"));
                    Console.WriteLine("Vimeu TSF IME registered successfully.");
                    return 0;

                case "unregister":
                    Unregister();
                    Console.WriteLine("Vimeu TSF IME unregistered successfully.");
                    return 0;

                default:
                    Console.Error.WriteLine($"Unknown command '{cmd}'\n\n{Usage}");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"vimeu-reg: {ex.Message}");
            return 1;
        }
    }

    private static unsafe void Register(string dll64, string? dll32, string? iconPath, string? hostExe)
    {
        string clsidBrace = $"{{{VimeuGuids.TextServiceClsidString}}}";

        WriteClsidKey(RegistryView.Registry64, clsidBrace, dll64);
        if (!string.IsNullOrWhiteSpace(dll32) && File.Exists(dll32))
            WriteClsidKey(RegistryView.Registry32, clsidBrace, Path.GetFullPath(dll32));

        // Resolve profile icon (prefer explicit --icon, then vimeu.ico beside dll64, else dll64)
        string resolvedIcon = dll64;
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            resolvedIcon = Path.GetFullPath(iconPath);
        }
        else
        {
            string beside = Path.Combine(Path.GetDirectoryName(dll64) ?? "", "vimeu.ico");
            if (File.Exists(beside)) resolvedIcon = beside;
        }

        // Register TSF Profile (unregister first so icon/description updates take effect cleanly)
        Guid clsidProfileMgr = new("33C53A50-F456-4884-B049-85FD643ECFED"); // CLSID_TF_InputProcessorProfiles
        Guid iidProfileMgr = new("71C6E74C-0F28-11D8-A82A-00065B84435C");
        int hr = CoCreateInstance(in clsidProfileMgr, 0, 1 /* CLSCTX_INPROC_SERVER */, in iidProfileMgr, out nint pProfMgr);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        try
        {
            var mgr = (ITfInputProcessorProfileMgr)new StrategyBasedComWrappers()
                .GetOrCreateObjectForComInstance(pProfMgr, CreateObjectFlags.None);
            _ = mgr.UnregisterProfile(in VimeuGuids.TextServiceClsid, VimeuGuids.JapaneseLangId, in VimeuGuids.ProfileGuid, 0);
            string desc = "Vimeu";
            fixed (char* pDesc = desc)
            fixed (char* pIcon = resolvedIcon)
            {
                hr = mgr.RegisterProfile(
                    in VimeuGuids.TextServiceClsid,
                    VimeuGuids.JapaneseLangId,
                    in VimeuGuids.ProfileGuid,
                    pDesc, (uint)desc.Length,
                    pIcon, (uint)resolvedIcon.Length,
                    0, 0, 0, 1, 0);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            }
        }
        finally
        {
            Marshal.Release(pProfMgr);
        }

        // Register TSF Categories
        Guid clsidCatMgr = new("A4B544A1-438D-4B41-9325-869523E2D6C7"); // CLSID_TF_CategoryMgr
        Guid iidCatMgr = new("C3ACEFB5-F69D-4905-938F-FCADCF4BE830");
        hr = CoCreateInstance(in clsidCatMgr, 0, 1, in iidCatMgr, out nint pCatMgr);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        try
        {
            var catMgr = (ITfCategoryMgr)new StrategyBasedComWrappers()
                .GetOrCreateObjectForComInstance(pCatMgr, CreateObjectFlags.None);

            Guid[] categories =
            [
                VimeuGuids.CatTipKeyboard,
                VimeuGuids.CatTipCapSecureMode,
                VimeuGuids.CatTipCapUilessMode,
                VimeuGuids.CatTipCapImmersiveSupport,
                VimeuGuids.CatTipCapSysTraySupport,
                VimeuGuids.CatTipCapComless,
                VimeuGuids.CatDisplayAttributeProvider,
            ];

            foreach (Guid cat in categories)
            {
                hr = catMgr.RegisterCategory(in VimeuGuids.TextServiceClsid, in cat, in VimeuGuids.TextServiceClsid);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            }
        }
        finally
        {
            Marshal.Release(pCatMgr);
        }

        if (!string.IsNullOrWhiteSpace(hostExe) && File.Exists(hostExe))
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            runKey?.SetValue("VimeuHost", $"\"{Path.GetFullPath(hostExe)}\"");
        }
    }

    private static void Unregister()
    {
        Guid clsidProfileMgr = new("33C53A50-F456-4884-B049-85FD643ECFED");
        Guid iidProfileMgr = new("71C6E74C-0F28-11D8-A82A-00065B84435C");
        if (CoCreateInstance(in clsidProfileMgr, 0, 1, in iidProfileMgr, out nint pProfMgr) == 0)
        {
            try
            {
                var mgr = (ITfInputProcessorProfileMgr)new StrategyBasedComWrappers()
                    .GetOrCreateObjectForComInstance(pProfMgr, CreateObjectFlags.None);
                _ = mgr.UnregisterProfile(in VimeuGuids.TextServiceClsid, VimeuGuids.JapaneseLangId, in VimeuGuids.ProfileGuid, 0);
            }
            finally { Marshal.Release(pProfMgr); }
        }

        string clsidBrace = $"{{{VimeuGuids.TextServiceClsidString}}}";
        DeleteClsidKey(RegistryView.Registry64, clsidBrace);
        DeleteClsidKey(RegistryView.Registry32, clsidBrace);

        using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        runKey?.DeleteValue("VimeuHost", throwOnMissingValue: false);
    }

    private static void WriteClsidKey(RegistryView view, string clsidBrace, string dllPath)
    {
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using RegistryKey clsidKey = hklm.CreateSubKey($@"SOFTWARE\Classes\CLSID\{clsidBrace}");
        clsidKey.SetValue(null, "Vimeu IME");
        using RegistryKey inproc = clsidKey.CreateSubKey("InprocServer32");
        inproc.SetValue(null, dllPath);
        inproc.SetValue("ThreadingModel", "Apartment");
    }

    private static void DeleteClsidKey(RegistryView view, string clsidBrace)
    {
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        hklm.DeleteSubKeyTree($@"SOFTWARE\Classes\CLSID\{clsidBrace}", throwOnMissingSubKey: false);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [GeneratedComInterface]
    [Guid("71C6E74C-0F28-11D8-A82A-00065B84435C")]
    internal partial interface ITfInputProcessorProfileMgr
    {
        [PreserveSig] int ActivateProfile(uint dwProfileType, ushort langid, in Guid clsid, in Guid guidProfile, nint hkl, uint dwFlags);
        [PreserveSig] int DeactivateProfile(uint dwProfileType, ushort langid, in Guid clsid, in Guid guidProfile, nint hkl, uint dwFlags);
        [PreserveSig] int GetProfile(uint dwProfileType, ushort langid, in Guid clsid, in Guid guidProfile, nint hkl, out nint pProfile);
        [PreserveSig] int EnumProfiles(ushort langid, out nint ppEnum);
        [PreserveSig] int ReleaseInputProcessor(in Guid rclsid, uint dwFlags);
        [PreserveSig] unsafe int RegisterProfile(in Guid rclsid, ushort langid, in Guid guidProfile, char* pchDesc, uint cchDesc, char* pchIconFile, uint cchFile, uint uIconIndex, nint hklsubstitute, uint dwPreferredLayout, int bEnabledByDefault, uint dwFlags);
        [PreserveSig] int UnregisterProfile(in Guid rclsid, ushort langid, in Guid guidProfile, uint dwFlags);
        [PreserveSig] int GetActiveProfile(in Guid catid, out nint pProfile);
    }

    [GeneratedComInterface]
    [Guid("C3ACEFB5-F69D-4905-938F-FCADCF4BE830")]
    internal partial interface ITfCategoryMgr
    {
        [PreserveSig] int RegisterCategory(in Guid rclsid, in Guid rcatid, in Guid rguid);
        [PreserveSig] int UnregisterCategory(in Guid rclsid, in Guid rcatid, in Guid rguid);
        [PreserveSig] int EnumCategoriesInItem(in Guid rguid, out nint ppEnum);
        [PreserveSig] int EnumItemsInCategory(in Guid rcatid, out nint ppEnum);
        [PreserveSig] int FindClosestCategory(in Guid rguid, out Guid pcatid, nint ppcatidList, uint ulCount);
        [PreserveSig] int RegisterGUIDDescription(in Guid rclsid, in Guid rguid, nint pchDesc, uint cch);
        [PreserveSig] int UnregisterGUIDDescription(in Guid rclsid, in Guid rguid);
        [PreserveSig] int GetGUIDDescription(in Guid rguid, out nint pbstrDesc);
        [PreserveSig] int RegisterGUIDDWORD(in Guid rclsid, in Guid rguid, uint dw);
        [PreserveSig] int UnregisterGUIDDWORD(in Guid rclsid, in Guid rguid);
        [PreserveSig] int GetGUIDDWORD(in Guid rguid, out uint pdw);
        [PreserveSig] int RegisterGUID(in Guid rguid, out uint pdw);
        [PreserveSig] int GetGUID(uint guidatom, out Guid pguid);
        [PreserveSig] int IsEqualTfGuidAtom(uint guidatom, in Guid rguid, out int pfEqual);
    }
}
