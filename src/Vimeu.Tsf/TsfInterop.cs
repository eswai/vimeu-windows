using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Vimeu.Tsf;

// ── Structs ─────────────────────────────────────────────────────────────────

[StructLayout(LayoutKind.Sequential)]
public struct Win32Rect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

[StructLayout(LayoutKind.Sequential)]
public struct Win32Point
{
    public int X;
    public int Y;
}

[StructLayout(LayoutKind.Sequential)]
public struct TfSelectionStyle
{
    public int ActiveSelectionEnd; // TF_AE_NONE=0, TF_AE_START=1, TF_AE_END=2
    public int InterimChar;
}

[StructLayout(LayoutKind.Sequential)]
public struct TfSelection
{
    public nint Range; // ITfRange*
    public TfSelectionStyle Style;
}

[StructLayout(LayoutKind.Sequential)]
public struct TfHaltCond
{
    public nint HaltRange;
    public int HaltPos;
    public uint Flags;
}

/// <summary>
/// ABI-exact Win32 <c>VARIANT</c> for <c>VT_I4</c> (24 bytes on x64, 16 bytes on x86).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VariantInt32
{
    public ushort Vt;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public nint Data1;
    public nint Data2;

    public const ushort VtI4 = 3;

    public readonly int IntVal => unchecked((int)Data1);

    public static VariantInt32 FromInt32(int value) => new()
    {
        Vt = VtI4,
        Data1 = (nint)(uint)value,
        Data2 = 0,
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct TfDaColor
{
    public int Type;   // 0=TF_CT_NONE, 1=TF_CT_SYSCOLOR, 2=TF_CT_COLORREF
    public int Value;
}

[StructLayout(LayoutKind.Sequential)]
public struct TfDisplayAttribute
{
    public TfDaColor CrText;
    public TfDaColor CrBk;
    public int LsStyle;   // 0=NONE, 1=SOLID, 2=DOT, 3=DASH, 4=SQUIGGLE
    public int FBoldLine; // BOOL
    public TfDaColor CrLine;
    public int BAttr;     // 0=INPUT, 1=TARGET_CONVERTED, 2=CONVERTED
}

public static class TsfConstants
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
    public const int CLASS_E_CLASSNOTAVAILABLE = unchecked((int)0x80040111);

    public const uint TF_ES_ASYNCDONTCARE = 0x0;
    public const uint TF_ES_SYNC = 0x1;
    public const uint TF_ES_READ = 0x2;
    public const uint TF_ES_READWRITE = 0x6;
    public const uint TF_ES_ASYNC = 0x8;

    public const uint TF_DEFAULT_SELECTION = 0xFFFFFFFF;
    public const uint TF_INVALID_COOKIE = 0xFFFFFFFF;
    public const uint TF_IAS_NOQUERY = 0x1;
    public const uint TF_IAS_QUERYONLY = 0x2;

    public const ulong TS_SD_READONLY = 0x1;
    public const ulong TS_SD_LOADING = 0x2;

    public const int TF_CONVERSIONMODE_NATIVE = 0x0001;
    public const int TF_CONVERSIONMODE_FULLSHAPE = 0x0008;
    public const int TF_CONVERSIONMODE_ROMAN = 0x0010;
}

// ── Source-Generated COM Interfaces (NativeAOT Compatible) ──────────────────

[GeneratedComInterface]
[Guid("00000001-0000-0000-C000-000000000046")]
public partial interface IClassFactory
{
    [PreserveSig]
    int CreateInstance(nint pUnkOuter, in Guid riid, out nint ppvObject);

    [PreserveSig]
    int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
}

[GeneratedComInterface]
[Guid("AA80E7F7-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfTextInputProcessor
{
    [PreserveSig]
    int Activate([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfThreadMgr>))] ITfThreadMgr ptim, uint tid);

    [PreserveSig]
    int Deactivate();
}

[GeneratedComInterface]
[Guid("6E4E2102-F9CD-433D-B496-303CE03A6507")]
public partial interface ITfTextInputProcessorEx : ITfTextInputProcessor
{
    [PreserveSig]
    int ActivateEx([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfThreadMgr>))] ITfThreadMgr ptim, uint tid, uint dwFlags);
}

[GeneratedComInterface]
[Guid("AA80E801-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfThreadMgr
{
    [PreserveSig] int Activate(out uint ptid);
    [PreserveSig] int Deactivate();
    [PreserveSig] int CreateDocumentMgr(out nint ppdim);
    [PreserveSig] int EnumDocumentMgrs(out nint ppEnum);
    [PreserveSig] int GetFocus([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDocumentMgr>))] out ITfDocumentMgr? ppdimFocus);
    [PreserveSig] int SetFocus([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDocumentMgr>))] ITfDocumentMgr pdimFocus);
    [PreserveSig] int AssociateFocus(nint hwnd, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDocumentMgr>))] ITfDocumentMgr? pdimNew, out nint ppdimPrev);
    [PreserveSig] int IsThreadFocus(out int pfThreadFocus);
    [PreserveSig] int GetFunctionProvider(in Guid clsid, out nint ppFuncProv);
    [PreserveSig] int EnumFunctionProviders(out nint ppEnum);
    [PreserveSig] int GetGlobalCompartment([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfCompartmentMgr>))] out ITfCompartmentMgr ppCompMgr);
}

[GeneratedComInterface]
[Guid("4EA48A35-60AE-446F-8FD6-E6A8D82459F7")]
public partial interface ITfSource
{
    [PreserveSig] int AdviseSink(in Guid riid, nint punk, out uint pdwCookie);
    [PreserveSig] int UnadviseSink(uint dwCookie);
}

[GeneratedComInterface]
[Guid("AA80E80E-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfThreadMgrEventSink
{
    [PreserveSig] int OnInitDocumentMgr([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDocumentMgr>))] ITfDocumentMgr pdim);
    [PreserveSig] int OnUninitDocumentMgr([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDocumentMgr>))] ITfDocumentMgr pdim);
    [PreserveSig] int OnSetFocus([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDocumentMgr>))] ITfDocumentMgr? pdimFocus, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDocumentMgr>))] ITfDocumentMgr? pdimPrevFocus);
    [PreserveSig] int OnPushContext([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic);
    [PreserveSig] int OnPopContext([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic);
}

[GeneratedComInterface]
[Guid("AA80E7F0-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfKeystrokeMgr
{
    [PreserveSig] int AdviseKeyEventSink(uint tid, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfKeyEventSink>))] ITfKeyEventSink pSink, [MarshalAs(UnmanagedType.Bool)] bool fForeground);
    [PreserveSig] int UnadviseKeyEventSink(uint tid);
    [PreserveSig] int GetForeground(out Guid pclsid);
    [PreserveSig] int TestKeyDown(nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int TestKeyUp(nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int KeyDown(nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int KeyUp(nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int GetPreservedKey([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic, nint pprekey, out Guid pguid);
    [PreserveSig] int IsPreservedKey(in Guid rguid, nint pprekey, out int pfRegistered);
    [PreserveSig] int PreserveKey(uint tid, in Guid rguid, nint prekey, nint pchDesc, uint cchDesc);
    [PreserveSig] int UnpreserveKey(in Guid rguid, nint pprekey);
    [PreserveSig] int SetPreservedKeyDescription(in Guid rguid, nint pchDesc, uint cchDesc);
    [PreserveSig] int GetPreservedKeyDescription(in Guid rguid, out nint pbstrDesc);
    [PreserveSig] int SimulatePreservedKey([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic, in Guid rguid, out int pfEaten);
}

[GeneratedComInterface]
[Guid("AA80E7F5-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfKeyEventSink
{
    [PreserveSig] int OnSetFocus([MarshalAs(UnmanagedType.Bool)] bool fForeground);
    [PreserveSig] int OnTestKeyDown([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic, nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int OnTestKeyUp([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic, nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int OnKeyDown([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic, nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int OnKeyUp([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic, nuint wParam, nint lParam, out int pfEaten);
    [PreserveSig] int OnPreservedKey([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic, in Guid rguid, out int pfEaten);
}

[GeneratedComInterface]
[Guid("AA80E7F4-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfDocumentMgr
{
    [PreserveSig] int CreateContext(uint tidOwner, uint dwFlags, nint punk, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] out ITfContext ppic, out uint pecTextStore);
    [PreserveSig] int Push([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] ITfContext pic);
    [PreserveSig] int Pop(uint dwFlags);
    [PreserveSig] int GetTop([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] out ITfContext? ppic);
    [PreserveSig] int GetBase([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] out ITfContext? ppic);
    [PreserveSig] int EnumContexts(out nint ppEnum);
}

[GeneratedComInterface]
[Guid("AA80E7FD-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfContext
{
    [PreserveSig] int RequestEditSession(uint tid, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfEditSession>))] ITfEditSession pes, uint dwFlags, out int phrSession);
    [PreserveSig] int InWriteSession(uint tid, out int pfWriteSession);
    [PreserveSig] int GetSelection(uint ec, uint ulIndex, uint ulCount, out TfSelection pSelection, out uint pcFetched);
    [PreserveSig] int SetSelection(uint ec, uint ulCount, in TfSelection pSelection);
    [PreserveSig] int GetStart(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange ppStart);
    [PreserveSig] int GetEnd(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange ppEnd);
    [PreserveSig] int GetActiveView([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContextView>))] out ITfContextView? ppView);
    [PreserveSig] int EnumViews(out nint ppEnum);
    [PreserveSig] int GetStatus(out ulong pdcs);
    [PreserveSig] int GetProperty(in Guid guidProp, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfProperty>))] out ITfProperty? ppProp);
    [PreserveSig] int GetAppProperty(in Guid guidProp, out nint ppProp);
    [PreserveSig] int TrackProperties(nint prgProp, uint cProp, nint prgAppProp, uint cAppProp, out nint ppProperty);
}

[GeneratedComInterface]
[Guid("AA80E803-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfEditSession
{
    [PreserveSig] int DoEditSession(uint ec);
}

[GeneratedComInterface]
[Guid("D40C8AAE-AC92-4FC7-9A11-0EE0E23AA39B")]
public partial interface ITfContextComposition
{
    [PreserveSig] int StartComposition(uint ecWrite, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pCompositionRange, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfCompositionSink>))] ITfCompositionSink? pSink, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfComposition>))] out ITfComposition? ppComposition);
    [PreserveSig] int EnumCompositions(out nint ppEnum);
    [PreserveSig] int FindComposition(uint ecRead, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pTestRange, out nint ppEnum);
    [PreserveSig] int TakeOwnership(uint ecWrite, nint pCompositionView, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfCompositionSink>))] ITfCompositionSink? pSink, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfComposition>))] out ITfComposition? ppComposition);
}

[GeneratedComInterface]
[Guid("20168D64-5A8F-4A5A-B7BD-CFA29F4D0FD9")]
public partial interface ITfComposition
{
    [PreserveSig] int GetRange([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange? ppRange);
    [PreserveSig] int ShiftStart(uint ecWrite, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pNewStart);
    [PreserveSig] int ShiftEnd(uint ecWrite, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pNewEnd);
    [PreserveSig] int EndComposition(uint ecWrite);
}

[GeneratedComInterface]
[Guid("A781718C-579A-4B15-A280-32B8577ACC5E")]
public partial interface ITfCompositionSink
{
    [PreserveSig] int OnCompositionTerminated(uint ecWrite, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfComposition>))] ITfComposition pComposition);
}

[GeneratedComInterface]
[Guid("55CE16BA-3014-41C1-9CEB-FADE1446AC6C")]
public partial interface ITfInsertAtSelection
{
    [PreserveSig]
    unsafe int InsertTextAtSelection(uint ec, uint dwFlags, char* pchText, int cch, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange? ppRange);

    [PreserveSig]
    int InsertEmbeddedAtSelection(uint ec, uint dwFlags, nint pDataObject, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange? ppRange);
}

[GeneratedComInterface]
[Guid("AA80E7FF-2021-11D2-93E0-0060B067B86E")]
public partial interface ITfRange
{
    [PreserveSig] unsafe int GetText(uint ec, uint dwFlags, char* pchText, uint cchMax, out uint pcch);
    [PreserveSig] unsafe int SetText(uint ec, uint dwFlags, char* pchText, int cch);
    [PreserveSig] int GetFormattedText(uint ec, out nint ppDataObject);
    [PreserveSig] int GetEmbedded(uint ec, in Guid rguidService, in Guid riid, out nint ppunk);
    [PreserveSig] int InsertEmbedded(uint ec, uint dwFlags, nint pDataObject);
    [PreserveSig] int ShiftStart(uint ec, int cchReq, out int pcch, nint pHalt);
    [PreserveSig] int ShiftEnd(uint ec, int cchReq, out int pcch, nint pHalt);
    [PreserveSig] int ShiftStartToRange(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange, int aPos);
    [PreserveSig] int ShiftEndToRange(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange, int aPos);
    [PreserveSig] int ShiftStartRegion(uint ec, int dir, out int pfNoRegion);
    [PreserveSig] int ShiftEndRegion(uint ec, int dir, out int pfNoRegion);
    [PreserveSig] int IsEmpty(uint ec, out int pfEmpty);
    [PreserveSig] int Collapse(uint ec, int aPos);
    [PreserveSig] int IsEqualStart(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pWith, int aPos, out int pfEqual);
    [PreserveSig] int IsEqualEnd(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pWith, int aPos, out int pfEqual);
    [PreserveSig] int CompareStart(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pWith, int aPos, out int plResult);
    [PreserveSig] int CompareEnd(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pWith, int aPos, out int plResult);
    [PreserveSig] int AdjustForInsert(uint ec, uint cchInsert, out int pfInsertOk);
    [PreserveSig] int GetGravity(out int pgStart, out int pgEnd);
    [PreserveSig] int SetGravity(uint ec, int gStart, int gEnd);
    [PreserveSig] int Clone([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange ppClone);
    [PreserveSig] int GetContext([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] out ITfContext ppContext);
}

[GeneratedComInterface]
[Guid("2433BF8E-0F9B-435C-BA2C-180611978C30")]
public partial interface ITfContextView
{
    [PreserveSig] int GetRangeFromPoint(uint ec, in Win32Point ppt, uint dwFlags, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange ppRange);
    [PreserveSig] int GetTextExt(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange, out Win32Rect prc, out int pfClipped);
    [PreserveSig] int GetScreenExt(out Win32Rect prc);
    [PreserveSig] int GetWnd(out nint phwnd);
}

[GeneratedComInterface]
[Guid("7DCF57AC-18AD-438B-824D-979BFFB74B7C")]
public partial interface ITfCompartmentMgr
{
    [PreserveSig] int GetCompartment(in Guid rguid, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfCompartment>))] out ITfCompartment ppcomp);
    [PreserveSig] int ClearCompartment(uint tid, in Guid rguid);
    [PreserveSig] int EnumCompartments(out nint ppEnum);
}

[GeneratedComInterface]
[Guid("BB08F7A9-607A-4384-8623-056892B64371")]
public partial interface ITfCompartment
{
    [PreserveSig] int SetValue(uint tid, in VariantInt32 pvarValue);
    [PreserveSig] int GetValue(out VariantInt32 pvarValue);
}

[GeneratedComInterface]
[Guid("743ABD5F-F26D-48DF-8CC5-238492419B64")]
public partial interface ITfCompartmentEventSink
{
    [PreserveSig] int OnChange(in Guid rguid);
}

[GeneratedComInterface]
[Guid("17D49A3D-F8B8-4B2F-B254-52319DD64C53")]
public partial interface ITfReadOnlyProperty
{
    [PreserveSig] int GetType(out Guid pguid);
    [PreserveSig] int EnumRanges(uint ec, out nint ppEnum, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange? pTargetRange);
    [PreserveSig] int GetValue(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange, out VariantInt32 pvarValue);
    [PreserveSig] int GetContext([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfContext>))] out ITfContext ppContext);
}

[GeneratedComInterface]
[Guid("E2449660-9542-11D2-BF46-00105A2799B5")]
public partial interface ITfProperty : ITfReadOnlyProperty
{
    [PreserveSig] int FindRange(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] out ITfRange ppRange, int aPos);
    [PreserveSig] int SetValueStore(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange, nint pStore);
    [PreserveSig] int SetValue(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange, in VariantInt32 pvarValue);
    [PreserveSig] int Clear(uint ec, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfRange>))] ITfRange pRange);
}

[GeneratedComInterface]
[Guid("70528852-2F26-4AEA-8C96-215150578932")]
public partial interface ITfDisplayAttributeInfo
{
    [PreserveSig] int GetGUID(out Guid pguid);
    [PreserveSig] int GetDescription(out nint pbstrDesc);
    [PreserveSig] int GetAttributeInfo(out TfDisplayAttribute pda);
    [PreserveSig] int SetAttributeInfo(in TfDisplayAttribute pda);
    [PreserveSig] int Reset();
}

[GeneratedComInterface]
[Guid("7CEF04D7-CB75-4E80-A7AB-5F5BC7D332DE")]
public partial interface IEnumTfDisplayAttributeInfo
{
    [PreserveSig] int Clone([MarshalUsing(typeof(StaComInterfaceMarshaller<IEnumTfDisplayAttributeInfo>))] out IEnumTfDisplayAttributeInfo ppEnum);
    [PreserveSig] unsafe int Next(uint ulCount, nint* rgInfo, out uint pcFetched);
    [PreserveSig] int Reset();
    [PreserveSig] int Skip(uint ulCount);
}

[GeneratedComInterface]
[Guid("FEE47777-163C-4769-996A-6E9C50AD8F54")]
public partial interface ITfDisplayAttributeProvider
{
    [PreserveSig] int EnumDisplayAttributeInfo([MarshalUsing(typeof(StaComInterfaceMarshaller<IEnumTfDisplayAttributeInfo>))] out IEnumTfDisplayAttributeInfo ppEnum);
    [PreserveSig] int GetDisplayAttributeInfo(in Guid guid, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfDisplayAttributeInfo>))] out ITfDisplayAttributeInfo? ppInfo);
}

[GeneratedComInterface]
[Guid("C3ACEFB5-F69D-4905-938F-FCADCF4BE830")]
public partial interface ITfCategoryMgr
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

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public unsafe struct TfLangBarItemInfo
{
    public Guid ClsidService;
    public Guid GuidItem;
    public uint DwStyle;
    public uint UlSort;
    public fixed char SzDescription[32];
}

[GeneratedComInterface]
[Guid("57DBE1A0-DE25-11D2-AFDD-00105A2799B5")]
public partial interface ITfLangBarItemSink
{
    [PreserveSig] int OnUpdate(uint dwFlags);
}

[GeneratedComInterface]
[Guid("73540D69-EDEB-4EE9-96C9-23AA30B25916")]
public partial interface ITfLangBarItem
{
    [PreserveSig] int GetInfo(out TfLangBarItemInfo pInfo);
    [PreserveSig] int GetStatus(out uint pdwStatus);
    [PreserveSig] int Show([MarshalAs(UnmanagedType.Bool)] bool fShow);
    [PreserveSig] int GetTooltipString(out nint pbstrToolTip);
}

[GeneratedComInterface]
[Guid("28C7F1D0-DE25-11D2-AFDD-00105A2799B5")]
public partial interface ITfLangBarItemButton : ITfLangBarItem
{
    [PreserveSig] int OnClick(int click, Win32Point pt, in Win32Rect prcArea);
    [PreserveSig] int InitMenu(nint pMenu);
    [PreserveSig] int OnMenuSelect(uint wID);
    [PreserveSig] int GetIcon(out nint phIcon);
    [PreserveSig] int GetText(out nint pbstrText);
}

[GeneratedComInterface]
[Guid("BA468C55-9956-4FB1-A59D-52A7DD7CC6AA")]
public partial interface ITfLangBarItemMgr
{
    [PreserveSig] int EnumItems(out nint ppEnum);
    [PreserveSig] int GetItem(in Guid rguid, [MarshalUsing(typeof(StaComInterfaceMarshaller<ITfLangBarItem>))] out ITfLangBarItem? ppItem);
    [PreserveSig] int AddItem([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfLangBarItem>))] ITfLangBarItem punk);
    [PreserveSig] int RemoveItem([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfLangBarItem>))] ITfLangBarItem punk);
    [PreserveSig] int AdviseItemSink([MarshalUsing(typeof(StaComInterfaceMarshaller<ITfLangBarItemSink>))] ITfLangBarItemSink punk, out uint pdwCookie, in Guid rguidItem);
    [PreserveSig] int UnadviseItemSink(uint dwCookie);
    [PreserveSig] int GetItemFloatingRect(uint dwThreadId, in Guid rguid, out Win32Rect prc);
    [PreserveSig] int GetItemsStatus(uint ulCount, in Guid prgguid, out uint pdwStatus);
    [PreserveSig] int GetItemNum(out uint pdwCount);
    [PreserveSig] int GetItems(uint ulCount, nint ppItem, nint pInfo, nint pdwStatus, out uint pcFetched);
    [PreserveSig] int AdviseItemsSink(uint ulCount, nint ppunk, nint pguidItem, nint pdwCookie);
    [PreserveSig] int UnadviseItemsSink(uint ulCount, nint pdwCookie);
}
