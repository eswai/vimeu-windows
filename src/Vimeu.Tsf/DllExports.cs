using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Vimeu.Tsf;

/// <summary>
/// NativeAOT COM DLL entry points (<c>DllGetClassObject</c>, <c>DllCanUnloadNow</c>)
/// and <see cref="IClassFactory"/> implementation.
/// </summary>
public static unsafe class DllExports
{
    internal static readonly StaComWrappers ComWrappers = StaComWrappers.Instance;
    private static readonly VimeuClassFactory Factory = new();

    [UnmanagedCallersOnly(EntryPoint = "DllGetClassObject")]
    public static int DllGetClassObject(Guid* rclsid, Guid* riid, nint* ppv)
    {
        if (ppv == null) return TsfConstants.E_FAIL;
        *ppv = 0;

        try
        {
            if (rclsid == null || riid == null) return TsfConstants.E_FAIL;
            if (*rclsid != VimeuGuids.TextServiceClsid)
                return TsfConstants.CLASS_E_CLASSNOTAVAILABLE;

            if (*riid != VimeuGuids.IidIClassFactory && *riid != VimeuGuids.IidIUnknown)
                return TsfConstants.E_NOINTERFACE;

            nint punk = ComWrappers.GetOrCreateComInterfaceForObject(Factory, CreateComInterfaceFlags.None);
            int hr = Marshal.QueryInterface(punk, in *riid, out nint target);
            Marshal.Release(punk);
            if (hr < 0) return hr;

            *ppv = target;
            return TsfConstants.S_OK;
        }
        catch
        {
            *ppv = 0;
            return TsfConstants.E_FAIL;
        }
    }

    /// <summary>
    /// Always returns S_FALSE: NativeAOT runtime does not support unloading and re-initializing.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "DllCanUnloadNow")]
    public static int DllCanUnloadNow() => TsfConstants.S_FALSE;
}

[GeneratedComClass]
internal sealed partial class VimeuClassFactory : IClassFactory
{
    public int CreateInstance(nint pUnkOuter, in Guid riid, out nint ppvObject)
    {
        ppvObject = 0;
        if (pUnkOuter != 0)
            return TsfConstants.CLASS_E_NOAGGREGATION;

        var tip = new VimeuTextService();
        nint punk = DllExports.ComWrappers.GetOrCreateComInterfaceForObject(tip, CreateComInterfaceFlags.None);
        int hr = Marshal.QueryInterface(punk, in riid, out nint target);
        Marshal.Release(punk);
        if (hr < 0) return hr;

        ppvObject = target;
        return TsfConstants.S_OK;
    }

    public int LockServer(bool fLock) => TsfConstants.S_OK;
}
