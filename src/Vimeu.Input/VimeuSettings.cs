using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vimeu.Input;

public enum PartialCommitMode
{
    Converted,
    Reading,
}

public sealed record PartialCommitSettings
{
    public const int DefaultLength = 40;
    public const int MinLength = 2;
    public const int MaxLength = 1_000;
    public const int DefaultStableLength = 5;
    public const int MinStableLength = 1;
    public const int MaxStableLength = 1_000;

    public bool Enabled { get; init; } = true;
    public int Length { get; init; } = DefaultLength;
    public PartialCommitMode Mode { get; init; } = PartialCommitMode.Converted;
    public bool RequiresStableCandidate { get; init; } = true;
    public int StableLength { get; init; } = DefaultStableLength;

    [JsonIgnore]
    public bool ObservesStability => Enabled && RequiresStableCandidate;

    [JsonIgnore]
    public int RetainedLength => ClampLength(Length) / 2;

    public static int ClampLength(int value) => Math.Clamp(value, MinLength, MaxLength);
    public static int ClampStableLength(int value) => Math.Clamp(value, MinStableLength, MaxStableLength);

    public PartialCommitSettings Normalized() => this with
    {
        Length = ClampLength(Length),
        StableLength = ClampStableLength(StableLength),
    };

    public bool IsNeeded(string reading) => Enabled && TextUnits.GraphemeCount(reading) >= ClampLength(Length);

    public bool Converts(bool liveConversion) => liveConversion || Mode == PartialCommitMode.Converted;
}

public sealed record VimeuSettings
{
    public const int DefaultLiveConversionDelayMs = 0;
    public const int MinLiveConversionDelayMs = 0;
    public const int MaxLiveConversionDelayMs = 60_000;

    public const int DefaultAutoCommitDelayMs = 3_000;
    public const int MinAutoCommitDelayMs = 100;
    public const int MaxAutoCommitDelayMs = 60_000;

    public bool LiveConversion { get; init; } = true;
    public int LiveConversionDelayMilliseconds { get; init; } = DefaultLiveConversionDelayMs;
    public bool AutoCommitEnabled { get; init; } = false;
    public int AutoCommitDelayMilliseconds { get; init; } = DefaultAutoCommitDelayMs;
    public bool ReconvertOnBackspaceAfterCommit { get; init; } = true;
    public PartialCommitSettings PartialCommit { get; init; } = new();

    public static int ClampLiveDelay(int value) =>
        Math.Clamp(value, MinLiveConversionDelayMs, MaxLiveConversionDelayMs);

    public static int ClampAutoCommitDelay(int value) =>
        Math.Clamp(value, MinAutoCommitDelayMs, MaxAutoCommitDelayMs);

    public VimeuSettings Normalized() => this with
    {
        LiveConversionDelayMilliseconds = ClampLiveDelay(LiveConversionDelayMilliseconds),
        AutoCommitDelayMilliseconds = ClampAutoCommitDelay(AutoCommitDelayMilliseconds),
        PartialCommit = (PartialCommit ?? new PartialCommitSettings()).Normalized(),
    };
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string FilePath { get; }

    public SettingsStore(string filePath)
    {
        FilePath = filePath;
    }

    public static string DefaultFilePath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "Vimeu", "settings.json");
    }

    public VimeuSettings Load()
    {
        if (!File.Exists(FilePath)) return new VimeuSettings();
        try
        {
            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            VimeuSettings? parsed = JsonSerializer.Deserialize<VimeuSettings>(json, JsonOptions);
            return (parsed ?? new VimeuSettings()).Normalized();
        }
        catch
        {
            return new VimeuSettings();
        }
    }

    public void Save(VimeuSettings settings)
    {
        VimeuSettings normalized = settings.Normalized();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(normalized, JsonOptions);
        string tmp = $"{FilePath}.tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
