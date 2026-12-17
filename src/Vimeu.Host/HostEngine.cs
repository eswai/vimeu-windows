using System.IO;
using Vimeu.Dict;
using Vimeu.Engine;
using Vimeu.Input;
using Vimeu.UserDict;

namespace Vimeu.Host;

/// <summary>
/// Owns the single process-wide dictionary mapping, user dictionary editor, and settings.
/// </summary>
public sealed class HostEngine : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Lock _initLock = new();
    private readonly string? _explicitDicPath;
    private readonly SettingsStore _settingsStore;
    private DicReader? _dicReader;
    private DictionaryEditor? _editor;
    private PartialCommitBoundaryRules? _boundaryRules;
    private VimeuSettings _settings;
    private string _lastConversionReading = "";
    private long _lastConversionReadingVersion;
    private bool _dictionaryInitialized;
    private bool _disposed;

    public string? DictionaryPath { get; private set; }
    public string UserDirectoryPath { get; }
    public string? LoadError { get; private set; }

    public DictionaryEditor? Editor
    {
        get
        {
            EnsureDictionaryLoaded();
            lock (_lock) return _editor;
        }
    }

    public PartialCommitBoundaryRules? BoundaryRules
    {
        get
        {
            EnsureDictionaryLoaded();
            lock (_lock) return _boundaryRules;
        }
    }

    public VimeuSettings Settings
    {
        get { lock (_lock) return _settings; }
        set
        {
            VimeuSettings normalized = value.Normalized();
            lock (_lock) _settings = normalized;
            try { _settingsStore.Save(normalized); } catch { }
            SettingsChanged?.Invoke(normalized);
        }
    }

    public string LastConversionReading
    {
        get { lock (_lock) return _lastConversionReading; }
    }

    public (string Reading, long Version) GetLastReadingSnapshot()
    {
        lock (_lock) return (_lastConversionReading, _lastConversionReadingVersion);
    }

    public event Action<VimeuSettings>? SettingsChanged;

    public HostEngine(
        string? explicitDicPath = null,
        string? explicitUserDir = null,
        string? explicitSettingsPath = null,
        bool deferDictionaryLoad = false)
    {
        _explicitDicPath = explicitDicPath;
        UserDirectoryPath = explicitUserDir ?? UserDictionaryStore.DefaultDirectory();
        _settingsStore = new SettingsStore(explicitSettingsPath ?? SettingsStore.DefaultFilePath());
        _settings = _settingsStore.Load();

        if (!deferDictionaryLoad)
            EnsureDictionaryLoaded();
    }

    public void EnsureDictionaryLoaded()
    {
        if (Volatile.Read(ref _dictionaryInitialized))
            return;

        lock (_initLock)
        {
            if (_dictionaryInitialized || _disposed)
                return;

            string? resolved = ResolveDictionaryPath(_explicitDicPath);
            if (resolved is null)
            {
                lock (_lock)
                {
                    LoadError = "vimeu.dic が見つかりません。vimeu-dictbuild で辞書を生成してください。";
                    Volatile.Write(ref _dictionaryInitialized, true);
                }
                return;
            }

            DicReader? reader = null;
            try
            {
                reader = new DicReader(resolved);
                var store = new UserDictionaryStore(UserDirectoryPath);
                var editor = new DictionaryEditor(reader, store);
                var rules = new PartialCommitBoundaryRules(editor.Dictionary);

                lock (_lock)
                {
                    if (_disposed)
                    {
                        reader.Dispose();
                        return;
                    }
                    _dicReader = reader;
                    _editor = editor;
                    _boundaryRules = rules;
                    DictionaryPath = resolved;
                    LoadError = null;
                    Volatile.Write(ref _dictionaryInitialized, true);
                }
            }
            catch (Exception ex)
            {
                reader?.Dispose();
                lock (_lock)
                {
                    LoadError = ex.Message;
                    Volatile.Write(ref _dictionaryInitialized, true);
                }
            }
        }
    }

    public void RecordLastReading(string reading)
    {
        if (string.IsNullOrEmpty(reading)) return;
        lock (_lock)
        {
            _lastConversionReading = reading;
            _lastConversionReadingVersion++;
        }
    }

    public List<Candidate> ConvertNow(string reading, int limit, int? previousRightId = null)
    {
        DictionaryEditor? editor = Editor;
        if (editor is null) return [];
        return new Converter(editor.Dictionary).Convert(reading, limit, previousRightId);
    }

    private static string? ResolveDictionaryPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        string exeDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(exeDir, "vimeu.dic"),
            Path.Combine(exeDir, "dict", "vimeu.dic"),
            Path.Combine(Environment.CurrentDirectory, "dict", "vimeu.dic"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vimeu", "vimeu.dic"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Vimeu", "vimeu.dic"),
        ];

        foreach (string p in candidates)
        {
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public void Dispose()
    {
        DicReader? reader;
        lock (_lock)
        {
            _disposed = true;
            reader = _dicReader;
            _dicReader = null;
            _editor = null;
            _boundaryRules = null;
        }
        reader?.Dispose();
    }
}
