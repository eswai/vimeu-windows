using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Vimeu.Tsf;

/// <summary>
/// Display attribute descriptors for Vimeu:
/// - Input / Composing: dotted/dashed underline (TF_LS_DOT = 2)
/// - Converted / Converting: solid underline (TF_LS_SOLID = 1)
/// </summary>
[GeneratedComClass]
internal sealed partial class VimeuDisplayAttributeInfo(Guid guid, string description, TfDisplayAttribute attr)
    : ITfDisplayAttributeInfo
{
    public static VimeuDisplayAttributeInfo CreateInput() => new(
        VimeuGuids.DisplayAttrInput,
        "Vimeu Input",
        new TfDisplayAttribute
        {
            CrText = default,
            CrBk = default,
            LsStyle = 2,   // TF_LS_DOT (破線/点線)
            FBoldLine = 0,
            CrLine = default,
            BAttr = 0,     // TF_ATTR_INPUT
        });

    public static VimeuDisplayAttributeInfo CreateConverted() => new(
        VimeuGuids.DisplayAttrConverted,
        "Vimeu Converted",
        new TfDisplayAttribute
        {
            CrText = default,
            CrBk = default,
            LsStyle = 1,   // TF_LS_SOLID (実線)
            FBoldLine = 1, // Bold solid line for active conversion
            CrLine = default,
            BAttr = 1,     // TF_ATTR_TARGET_CONVERTED
        });

    public int GetGUID(out Guid pguid)
    {
        pguid = guid;
        return TsfConstants.S_OK;
    }

    public int GetDescription(out nint pbstrDesc)
    {
        pbstrDesc = Marshal.StringToBSTR(description);
        return TsfConstants.S_OK;
    }

    public int GetAttributeInfo(out TfDisplayAttribute pda)
    {
        pda = attr;
        return TsfConstants.S_OK;
    }

    public int SetAttributeInfo(in TfDisplayAttribute pda) => TsfConstants.E_NOTIMPL;

    public int Reset() => TsfConstants.S_OK;
}

[GeneratedComClass]
internal sealed partial class VimeuEnumDisplayAttributeInfo : IEnumTfDisplayAttributeInfo
{
    private readonly VimeuDisplayAttributeInfo[] _items =
    [
        VimeuDisplayAttributeInfo.CreateInput(),
        VimeuDisplayAttributeInfo.CreateConverted(),
    ];
    private int _index;

    public int Clone(out IEnumTfDisplayAttributeInfo ppEnum)
    {
        ppEnum = new VimeuEnumDisplayAttributeInfo { _index = _index };
        return TsfConstants.S_OK;
    }

    public unsafe int Next(uint ulCount, nint* rgInfo, out uint pcFetched)
    {
        pcFetched = 0;
        if (rgInfo == null) return TsfConstants.E_INVALIDARG;

        uint fetched = 0;
        while (fetched < ulCount && _index < _items.Length)
        {
            nint punk = DllExports.ComWrappers.GetOrCreateComInterfaceForObject(_items[_index], CreateComInterfaceFlags.None);
            rgInfo[fetched] = punk;
            fetched++;
            _index++;
        }

        pcFetched = fetched;
        return fetched == ulCount ? TsfConstants.S_OK : TsfConstants.S_FALSE;
    }

    public int Reset()
    {
        _index = 0;
        return TsfConstants.S_OK;
    }

    public int Skip(uint ulCount)
    {
        long next = _index + ulCount;
        if (next >= _items.Length)
        {
            _index = _items.Length;
            return TsfConstants.S_FALSE;
        }
        _index = (int)next;
        return TsfConstants.S_OK;
    }
}
