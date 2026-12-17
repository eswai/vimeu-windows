namespace Vimeu.Tsf;

/// <summary>
/// Stable CLSID and Profile GUIDs for Vimeu Windows TSF Text Input Processor,
/// plus standard Windows TSF compartment/category GUIDs.
/// </summary>
public static class VimeuGuids
{
    public const string TextServiceClsidString = "A7B4F291-6D13-4E8A-9C4B-2E5F8A1D3B70";
    public const string ProfileGuidString = "E3C91D48-2F6A-4B7E-8A12-9D4C6E3B5F18";

    public static readonly Guid TextServiceClsid = new(TextServiceClsidString);
    public static readonly Guid ProfileGuid = new(ProfileGuidString);

    public const ushort JapaneseLangId = 0x0411;

    // Standard TSF Categories
    public static readonly Guid CatTipKeyboard = new("34745C63-B2F0-4784-8B67-5E12C8701A31");
    public static readonly Guid CatTipCapSecureMode = new("49D2F9CE-1F5E-11D7-A6D3-00065B84435C");
    public static readonly Guid CatTipCapUilessMode = new("1C090D01-7D71-409C-A0F4-7B8F6B28D8C3");
    public static readonly Guid CatTipCapImmersiveSupport = new("13A016DF-560B-46CD-947A-4C3AF1E0E35D");
    public static readonly Guid CatTipCapSysTraySupport = new("25504FB4-7BAB-4BC1-9C69-CF81890F0EF5");
    public static readonly Guid CatTipCapComless = new("364215D9-75BC-11D7-A6EF-00065B84435C");
    public static readonly Guid CatDisplayAttributeProvider = new("046B8C80-1647-40F7-9B21-B93B81AABC1B");

    // Standard TSF Properties & Display Attribute GUIDs
    public static readonly Guid PropAttribute = new("34B45670-7526-11D2-A147-00105A2799B5");
    public static readonly Guid DisplayAttrInput = new("B2E41A90-3C7F-4D82-8E15-7A9C4B6D2E01");
    public static readonly Guid DisplayAttrConverted = new("C8F52B01-4D80-4E93-9F26-8B0D5C7E3F12");

    // Standard TSF Compartments
    public static readonly Guid CompartmentKeyboardOpenClose = new("58273AAD-01BB-4164-95C6-755BA0B5162D");
    public static readonly Guid CompartmentKeyboardDisabled = new("71A5B253-1951-466B-9FBC-9C8808FA84F2");
    public static readonly Guid CompartmentEmptyContext = new("D7487DBF-804E-41C5-894D-AD96FD4EEA13");
    public static readonly Guid CompartmentKeyboardInputModeConversion = new("CCF05DD8-4A87-11D7-A6E2-00065B84435C");

    // IIDs
    public static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IidIClassFactory = new("00000001-0000-0000-C000-000000000046");
    public static readonly Guid IidITfThreadMgrEventSink = new("AA80E80E-2021-11D2-93E0-0060B067B86E");
    public static readonly Guid IidITfCompartmentEventSink = new("743ABD5F-F26D-48DF-8CC5-238492419B64");
    public static readonly Guid IidITfLangBarItemSink = new("57DBE1A0-DE25-11D2-AFDD-00105A2799B5");

    // Language Bar (Taskbar あ / A indicator)
    public static readonly Guid GuidLbiInputMode = new("2C77A81E-41CC-4178-A3A7-5F8A987568E6");
}
