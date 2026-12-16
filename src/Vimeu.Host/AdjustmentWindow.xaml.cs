using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vimeu.Engine;
using Vimeu.Input;
using Vimeu.UserDict;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ComboBox = System.Windows.Controls.ComboBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBox = System.Windows.Controls.TextBox;

namespace Vimeu.Host;

public partial class AdjustmentWindow : Window
{
    private static readonly TimeSpan ReadingRefreshDebounceInterval = TimeSpan.FromMilliseconds(1000);

    // Theme brushes for ViewModels (kept in sync with Themes/AdjustmentTheme.xaml)
    private static readonly Brush SurfaceBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x15, 0x1C, 0x27)));
    private static readonly Brush SurfaceActiveBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x29, 0x3D)));
    private static readonly Brush BorderDefaultBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x23, 0x2F, 0x42)));
    private static readonly Brush BorderAccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2E, 0x7E, 0xA6)));
    private static readonly Brush BorderAmberBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x59, 0xEA, 0xB3, 0x08)));
    private static readonly Brush BorderRedBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x59, 0xF8, 0x71, 0x71)));
    private static readonly Brush BorderGreenBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x59, 0x34, 0xD3, 0x99)));

    private static readonly Brush DotCyanBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)));
    private static readonly Brush DotAmberBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEA, 0xB3, 0x08)));
    private static readonly Brush DotRedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)));
    private static readonly Brush DotMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)));

    private static readonly Brush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)));
    private static readonly Brush TextAmberBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFD, 0xE0, 0x47)));
    private static readonly Brush TextGreenBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6E, 0xE7, 0xB7)));
    private static readonly Brush TextRedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5)));

    private static readonly Brush BadgeGreenBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x24, 0x34, 0xD3, 0x99)));
    private static readonly Brush BadgeRedBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x24, 0xF8, 0x71, 0x71)));

    private readonly HostEngine _engine;
    private readonly bool _hideOnClose;
    private readonly DispatcherTimer _readingRefreshTimer;
    private bool _allowClose;
    private bool _isRefreshing;
    private bool _suppressReadingDebounce;
    private long _appliedReadingVersion;
    private List<Candidate> _candidates = [];
    private List<WordRowVm> _allWordRows = [];
    private List<WordRowVm> _wordRows = [];
    private int _lastClickedCandidateIndex = -1;
    private int _highlightScrollStep;

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    public AdjustmentWindow(HostEngine engine, bool hideOnClose = true)
    {
        _engine = engine;
        _hideOnClose = hideOnClose;
        _readingRefreshTimer = new DispatcherTimer
        {
            Interval = ReadingRefreshDebounceInterval,
        };
        _readingRefreshTimer.Tick += OnReadingRefreshTimerTick;
        InitializeComponent();
        Loaded += (_, _) => RefreshAll();
        StateChanged += OnWindowStateChanged;
        LoadSettingsIntoUi(_engine.Settings);
        RefreshAll();
    }

    public void AllowClose() => _allowClose = true;

    public void SelectTab(string tabName)
    {
        switch (tabName.ToLowerInvariant())
        {
            case "words": TabWords.IsChecked = true; break;
            case "collocations": TabCollocations.IsChecked = true; break;
            case "connections": TabConnections.IsChecked = true; break;
            case "settings": TabSettings.IsChecked = true; break;
        }
    }

    public void OpenWithReading(string? reading)
    {
        (string lastReading, long version) = _engine.GetLastReadingSnapshot();
        _appliedReadingVersion = version;

        string seed = !string.IsNullOrEmpty(reading) ? reading : lastReading;
        if (!string.IsNullOrEmpty(seed) && ReadingBox.Text != seed)
        {
            SetReadingTextImmediate(seed);
        }
        else
        {
            RefreshAll();
        }

        LoadSettingsIntoUi(_engine.Settings);
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        SyncReadingFromLastInput();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        _appliedReadingVersion = _engine.GetLastReadingSnapshot().Version;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowFrameBorder.CornerRadius = new CornerRadius(0);
            WindowFrameBorder.Margin = new Thickness(7);
        }
        else
        {
            WindowFrameBorder.CornerRadius = new CornerRadius(12);
            WindowFrameBorder.Margin = new Thickness(0);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // Let a focused word-cost TextBox revert its own edit first.
            if (Keyboard.FocusedElement is TextBox box && box.Tag is WordRowVm)
                return;

            e.Handled = true;
            Close();
        }
        else if ((e.Key == Key.Up || e.Key == Key.Down) &&
                 TabSettings.IsChecked != true &&
                 Keyboard.FocusedElement is not ComboBox &&
                 Keyboard.FocusedElement is not ComboBoxItem &&
                 Keyboard.FocusedElement is not TextBox)
        {
            if (_candidates.Count == 0) return;
            int next = CandidatesList.SelectedIndex + (e.Key == Key.Down ? 1 : -1);
            next = Math.Clamp(next, 0, _candidates.Count - 1);
            if (next != CandidatesList.SelectedIndex)
            {
                CandidatesList.SelectedIndex = next;
                CandidatesList.ScrollIntoView(CandidatesList.SelectedItem);
            }
            e.Handled = true;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshAll();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void SyncReadingFromLastInput()
    {
        (string lastReading, long version) = _engine.GetLastReadingSnapshot();
        if (version == _appliedReadingVersion) return;
        _appliedReadingVersion = version;

        if (!string.IsNullOrEmpty(lastReading) && ReadingBox.Text != lastReading)
        {
            SetReadingTextImmediate(lastReading);
        }
    }

    private void SetReadingTextImmediate(string text)
    {
        _readingRefreshTimer.Stop();
        _suppressReadingDebounce = true;
        try
        {
            ReadingBox.Text = text;
            ReadingBox.CaretIndex = ReadingBox.Text.Length;
        }
        finally
        {
            _suppressReadingDebounce = false;
        }
        RefreshAll();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _readingRefreshTimer.Stop();
        if (_hideOnClose && !_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void OnPaneChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool isSettings = TabSettings.IsChecked == true;
        ConversionHeader.Visibility = isSettings ? Visibility.Collapsed : Visibility.Visible;
        WordsPane.Visibility = TabWords.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CollocationsPane.Visibility = TabCollocations.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ConnectionsPane.Visibility = TabConnections.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPane.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWordFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyWordFilter();
    }

    private void OnReadingTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _suppressReadingDebounce) return;
        _readingRefreshTimer.Stop();
        _readingRefreshTimer.Start();
    }

    private void OnReadingBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _readingRefreshTimer.Stop();
            RefreshAll();
        }
    }

    private void OnReadingRefreshTimerTick(object? sender, EventArgs e)
    {
        _readingRefreshTimer.Stop();
        RefreshAll();
    }

    private void RefreshAll()
    {
        if (!IsLoaded) return;
        _readingRefreshTimer.Stop();

        bool wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            LiveBadge.Visibility = _engine.Settings.LiveConversion ? Visibility.Visible : Visibility.Collapsed;

            DictionaryEditor? editor = _engine.Editor;
            string? err = _engine.LoadError ?? editor?.LastError;
            if (!string.IsNullOrEmpty(err))
            {
                ErrorBanner.Text = err;
                ErrorBannerContainer.Visibility = Visibility.Visible;
            }
            else
            {
                ErrorBannerContainer.Visibility = Visibility.Collapsed;
            }

            string reading = ReadingBox.Text.Trim();
            _candidates = editor is not null && reading.Length > 0
                ? new Converter(editor.Dictionary).Convert(reading, limit: NBest.MaxExpansions)
                : [];

            int maxCost = 1;
            foreach (Candidate c in _candidates)
            {
                int barSum = Math.Max(0, c.WordCost) + Math.Max(0, c.ConnectionCost);
                if (barSum > maxCost) maxCost = barSum;
            }

            var candVms = new List<CandidateRowVm>(_candidates.Count);
            for (int i = 0; i < _candidates.Count; i++)
            {
                Candidate c = _candidates[i];
                double wWidth = Math.Clamp((double)Math.Max(0, c.WordCost) / maxCost * 180.0, 0, 180);
                double cWidth = Math.Clamp((double)Math.Max(0, c.ConnectionCost) / maxCost * 180.0, 0, 180);
                string segText = string.Join(" | ", c.Segments.Select(static s => s.Surface));
                string summary = $"{c.Cost} ({c.WordCost}+{c.ConnectionCost}{(c.CollocationCost != 0 ? c.CollocationCost.ToString(CultureInfo.InvariantCulture) : "")})";
                string tooltip = c.CollocationCost != 0
                    ? $"合計 {c.Cost} = 単語 {c.WordCost} + 接続 {c.ConnectionCost} + 共起 {c.CollocationCost}"
                    : $"合計 {c.Cost} = 単語 {c.WordCost} + 接続 {c.ConnectionCost}";
                candVms.Add(new CandidateRowVm($"{i + 1}.", segText, wWidth, cWidth, summary, tooltip));
            }
            CandidatesList.ItemsSource = candVms;
            CandidatesCountText.Text = $"{candVms.Count} 件";
            if (candVms.Count > 0 && CandidatesList.SelectedIndex < 0)
                CandidatesList.SelectedIndex = 0;

            RefreshSubPanes();
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }
    }

    private void RefreshSubPanes()
    {
        DictionaryEditor? editor = _engine.Editor;
        if (editor is null) return;

        bool wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            string reading = ReadingBox.Text.Trim();
            Candidate? selected = CandidatesList.SelectedIndex >= 0 && CandidatesList.SelectedIndex < _candidates.Count
                ? _candidates[CandidatesList.SelectedIndex]
                : null;

            // 1. Words pane
            var highlightedKeys = new HashSet<WordKey>();
            if (selected is not null)
            {
                foreach (Segment seg in selected.Segments)
                    highlightedKeys.Add(new WordKey(seg.Reading, seg.Surface));
            }

            List<WordKnob> knobs = editor.WordKnobs(_candidates, reading);
            _allWordRows = knobs.Select(k =>
            {
                bool inCandidate = highlightedKeys.Contains(new WordKey(k.Reading, k.Surface));
                bool hasDifferentBase = k.BaseCost is int bc && bc != k.Cost;
                bool isEdited = k.UserOverride || k.Deleted || k.BaseCost is null;

                Brush dotBrush = k.Deleted
                    ? DotRedBrush
                    : (inCandidate ? DotCyanBrush : (isEdited ? DotAmberBrush : DotMutedBrush));

                Brush cardBg = inCandidate && !k.Deleted ? SurfaceActiveBrush : SurfaceBrush;
                Brush cardBorder = k.Deleted
                    ? BorderRedBrush
                    : (inCandidate ? BorderAccentBrush : (isEdited ? BorderAmberBrush : BorderDefaultBrush));

                return new WordRowVm(
                    k,
                    DisplaySurface: k.Surface,
                    DisambiguatingReading: k.Reading,
                    PosSummary: k.PosNames.Count > 0 ? string.Join(" / ", k.PosNames.Distinct().Take(2)) : "ユーザー追加（名詞,サ変接続）",
                    CostText: k.Cost.ToString(CultureInfo.InvariantCulture),
                    BaseCostDisplay: hasDifferentBase ? $"(元:{k.BaseCost})" : "",
                    BaseCostVisibility: hasDifferentBase ? Visibility.Visible : Visibility.Collapsed,
                    StrikeThrough: k.Deleted ? TextDecorations.Strikethrough : null,
                    DeleteToggleLabel: k.Deleted ? "復活" : "削除",
                    CanReset: isEdited,
                    InSelectedCandidate: inCandidate,
                    IsEdited: isEdited,
                    StatusDotBrush: dotBrush,
                    CardBackground: cardBg,
                    CardBorderBrush: cardBorder,
                    CardOpacity: k.Deleted ? 0.62 : 1.0,
                    CostForeground: hasDifferentBase ? TextAmberBrush : TextPrimaryBrush,
                    CostBorderBrush: hasDifferentBase ? BorderAmberBrush : BorderDefaultBrush);
            }).ToList();

            FilterWordsAll.Content = $"すべて ({_allWordRows.Count})";
            ApplyWordFilter();

            // 2. Collocations pane
            List<string> choices = selected is not null ? editor.CollocationChoices([selected]) : [];
            CollocationLeftBox.ItemsSource = choices;
            CollocationRightBox.ItemsSource = choices;
            if (choices.Count >= 2)
            {
                if (CollocationLeftBox.SelectedIndex < 0) CollocationLeftBox.SelectedIndex = 0;
                if (CollocationRightBox.SelectedIndex < 0) CollocationRightBox.SelectedIndex = 1;
            }

            var matchedKeys = new HashSet<CollocationKey>();
            foreach (Candidate c in _candidates)
            {
                foreach (CollocationKey mk in c.Collocations)
                    matchedKeys.Add(mk);
            }

            CollocationsList.ItemsSource = editor.Collocations.Select(e =>
            {
                bool isPos = e.Polarity == CollocationPolarity.Positive;
                bool isActive = isPos && matchedKeys.Contains(e.Key);
                return new CollocationRowVm(
                    e,
                    e.Polarity.ToTitle(),
                    isPos ? $"{e.Left} → {e.Right}" : $"{e.Left} × {e.Right}",
                    isActive ? Visibility.Visible : Visibility.Collapsed,
                    isPos ? BadgeGreenBgBrush : BadgeRedBgBrush,
                    isPos ? TextGreenBrush : TextRedBrush,
                    isPos ? BorderGreenBrush : BorderRedBrush);
            }).ToList();

            // 3. Connections pane
            if (selected is not null)
            {
                List<ConnectionKnob> connKnobs = editor.ConnectionKnobs(selected);
                ConnectionsList.ItemsSource = connKnobs.Select(ck =>
                {
                    bool isEdited = ck.UserOverride || ck.Disabled;
                    bool hasDiff = ck.BaseCost != ck.Cost;
                    return new ConnectionRowVm(
                        ck,
                        TransitionTitle: $"{ck.Left ?? "BOS"} → {ck.Right ?? "EOS"}",
                        PosTransition: $"{ck.LeftPos} → {ck.RightPos}",
                        CostDisplay: hasDiff ? $"{ck.Cost} (元:{ck.BaseCost})" : $"{ck.Cost}",
                        DisableToggleLabel: ck.Disabled ? "復活" : "使わない",
                        CanReset: isEdited,
                        StatusDotBrush: ck.Disabled ? DotRedBrush : (isEdited ? DotAmberBrush : DotMutedBrush),
                        CardBorderBrush: ck.Disabled ? BorderRedBrush : (isEdited ? BorderAmberBrush : BorderDefaultBrush),
                        CardOpacity: ck.Disabled ? 0.62 : 1.0,
                        CostForeground: hasDiff ? TextAmberBrush : TextPrimaryBrush);
                }).ToList();
            }
            else
            {
                ConnectionsList.ItemsSource = null;
            }

            int editedConnCount = editor.ConnectionEdits.Count;
            int editedWordCount = _allWordRows.Count(r => r.IsEdited);
            int totalEdits = editedWordCount + editor.Collocations.Count + editedConnCount;

            ConnectionFooter.Text = $"接続コストの編集は同じ品詞の組を通るすべての文に効きます（編集済み: {editedConnCount} 件）。大域的な影響は vimeu-eval --user で確認できます。";
            HeaderSubtitle.Text = $"{_candidates.Count} candidates · {totalEdits} user edits · vimeu.dic";
            FooterStatusText.Text = $"{_candidates.Count} candidates · {totalEdits} edited";
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }
    }

    private void ApplyWordFilter()
    {
        IEnumerable<WordRowVm> filtered = _allWordRows;
        if (FilterWordsSelected.IsChecked == true)
            filtered = _allWordRows.Where(static r => r.InSelectedCandidate);
        else if (FilterWordsEdited.IsChecked == true)
            filtered = _allWordRows.Where(static r => r.IsEdited);

        _wordRows = filtered.ToList();
        WordsList.ItemsSource = _wordRows;
    }

    private void OnCandidateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshSubPanes();
    }

    private void OnCandidateRowClicked(object sender, MouseButtonEventArgs e)
    {
        int idx = CandidatesList.SelectedIndex;
        if (idx < 0 || idx >= _candidates.Count) return;

        Candidate cand = _candidates[idx];
        if (cand.Segments.Count == 0) return;

        if (idx == _lastClickedCandidateIndex)
            _highlightScrollStep = (_highlightScrollStep + 1) % cand.Segments.Count;
        else
        {
            _lastClickedCandidateIndex = idx;
            _highlightScrollStep = 0;
        }

        Segment targetSeg = cand.Segments[_highlightScrollStep];
        WordRowVm? row = _wordRows.FirstOrDefault(r =>
            r.Knob.Reading == targetSeg.Reading && r.Knob.Surface == targetSeg.Surface);
        if (row is not null)
        {
            WordsList.ScrollIntoView(row);
        }
    }

    // ── Word Actions ────────────────────────────────────────────────────────

    private void OnAddWordClick(object sender, RoutedEventArgs e)
    {
        DictionaryEditor? editor = _engine.Editor;
        if (editor is null) return;
        string r = AddWordReadingBox.Text.Trim();
        string s = AddWordSurfaceBox.Text.Trim();
        if (!editor.CanIndexReading(r))
        {
            ErrorBanner.Text = "読みは辞書のかな文字（1〜16文字）で入力してください。";
            ErrorBannerContainer.Visibility = Visibility.Visible;
            return;
        }
        if (!int.TryParse(AddWordCostBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int cost))
            cost = 1000;

        editor.SetWordCost(r, s, cost);
        AddWordSurfaceBox.Clear();
        RefreshAll();
    }

    private void OnWordCostGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box)
            box.SelectAll();
    }

    private void OnWordCostMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox { IsKeyboardFocusWithin: false } box)
        {
            e.Handled = true;
            box.Focus();
        }
    }

    private void OnWordCostKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.Tag is not WordRowVm row) return;

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitWordCost(box, row);
            WordsList.Focus();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            RevertWordCostBox(box);
            box.SelectAll();
        }
    }

    private void OnWordCostLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing) return;
        if (sender is not TextBox box || box.Tag is not WordRowVm row) return;
        CommitWordCost(box, row);
    }

    private void CommitWordCost(TextBox box, WordRowVm row)
    {
        if (_engine.Editor is not DictionaryEditor ed) return;

        string raw = box.Text.Trim();
        if (raw == row.CostText) return;

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            RevertWordCostBox(box);
            return;
        }

        int clamped = UserDictConstants.ClampCost(parsed);
        if (clamped == row.Knob.Cost)
        {
            RevertWordCostBox(box);
            return;
        }

        ed.SetWordCost(row.Knob.Reading, row.Knob.Surface, clamped);
        RefreshAll();
    }

    private static void RevertWordCostBox(TextBox box)
    {
        BindingOperations.GetBindingExpression(box, TextBox.TextProperty)?.UpdateTarget();
    }

    private void OnBoostWordClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WordRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            ed.BoostWord(row.Knob.Reading, row.Knob.Surface, steps: 1);
            RefreshAll();
        }
    }

    private void OnWeakenWordClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WordRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            ed.BoostWord(row.Knob.Reading, row.Knob.Surface, steps: -1);
            RefreshAll();
        }
    }

    private void OnToggleDeleteWordClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WordRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            if (row.Knob.Deleted)
                ed.ReviveWord(row.Knob.Reading, row.Knob.Surface);
            else
                ed.DeleteWord(row.Knob.Reading, row.Knob.Surface);
            RefreshAll();
        }
    }

    private void OnResetWordClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WordRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            ed.ResetWord(row.Knob.Reading, row.Knob.Surface);
            RefreshAll();
        }
    }

    // ── Collocation Actions ─────────────────────────────────────────────────

    private void OnAddCollocationClick(object sender, RoutedEventArgs e)
    {
        if (_engine.Editor is not DictionaryEditor ed) return;
        if (CollocationLeftBox.SelectedItem is not string left ||
            CollocationRightBox.SelectedItem is not string right)
            return;

        CollocationPolarity polarity = CollocationPolarityBox.SelectedIndex == 1
            ? CollocationPolarity.Negative
            : CollocationPolarity.Positive;

        ed.AddCollocation(left, right, polarity);
        RefreshAll();
    }

    private void OnRemoveCollocationClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CollocationRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            ed.RemoveCollocation(row.Edit.Left, row.Edit.Right);
            RefreshAll();
        }
    }

    // ── Connection Actions ──────────────────────────────────────────────────

    private void OnBoostConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConnectionRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            ed.BoostConnection(row.Knob.Rid, row.Knob.Lid, steps: 1);
            RefreshAll();
        }
    }

    private void OnWeakenConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConnectionRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            ed.BoostConnection(row.Knob.Rid, row.Knob.Lid, steps: -1);
            RefreshAll();
        }
    }

    private void OnToggleDisableConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConnectionRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            if (row.Knob.Disabled)
                ed.ReviveConnection(row.Knob.Rid, row.Knob.Lid);
            else
                ed.DisableConnection(row.Knob.Rid, row.Knob.Lid);
            RefreshAll();
        }
    }

    private void OnResetConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConnectionRowVm row } && _engine.Editor is DictionaryEditor ed)
        {
            ed.ResetConnection(row.Knob.Rid, row.Knob.Lid);
            RefreshAll();
        }
    }

    // ── Settings Actions ────────────────────────────────────────────────────

    private void LoadSettingsIntoUi(VimeuSettings s)
    {
        ChkLiveConversion.IsChecked = s.LiveConversion;
        TxtLiveDelay.Text = s.LiveConversionDelayMilliseconds.ToString(CultureInfo.InvariantCulture);
        ChkAutoCommit.IsChecked = s.AutoCommitEnabled;
        TxtAutoCommitDelay.Text = s.AutoCommitDelayMilliseconds.ToString(CultureInfo.InvariantCulture);
        ChkPartialCommit.IsChecked = s.PartialCommit.Enabled;
        TxtPartialLength.Text = s.PartialCommit.Length.ToString(CultureInfo.InvariantCulture);
        CmbPartialMode.SelectedIndex = s.PartialCommit.Mode == PartialCommitMode.Reading ? 1 : 0;
        ChkPartialStable.IsChecked = s.PartialCommit.RequiresStableCandidate;
        TxtPartialStableLength.Text = s.PartialCommit.StableLength.ToString(CultureInfo.InvariantCulture);
        ChkReconvertBackspace.IsChecked = s.ReconvertOnBackspaceAfterCommit;
        LiveBadge.Visibility = s.LiveConversion ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        if (!TryParseInRange(TxtLiveDelay.Text, VimeuSettings.MinLiveConversionDelayMs, VimeuSettings.MaxLiveConversionDelayMs, out int liveDelay) ||
            !TryParseInRange(TxtAutoCommitDelay.Text, VimeuSettings.MinAutoCommitDelayMs, VimeuSettings.MaxAutoCommitDelayMs, out int autoDelay) ||
            !TryParseInRange(TxtPartialLength.Text, PartialCommitSettings.MinLength, PartialCommitSettings.MaxLength, out int partialLen) ||
            !TryParseInRange(TxtPartialStableLength.Text, PartialCommitSettings.MinStableLength, PartialCommitSettings.MaxStableLength, out int stableLen))
        {
            SettingsStatus.Foreground = TextRedBrush;
            SettingsStatus.Text = "数値の範囲が不正です。";
            return;
        }

        var updated = new VimeuSettings
        {
            LiveConversion = ChkLiveConversion.IsChecked == true,
            LiveConversionDelayMilliseconds = liveDelay,
            AutoCommitEnabled = ChkAutoCommit.IsChecked == true,
            AutoCommitDelayMilliseconds = autoDelay,
            ReconvertOnBackspaceAfterCommit = ChkReconvertBackspace.IsChecked == true,
            PartialCommit = new PartialCommitSettings
            {
                Enabled = ChkPartialCommit.IsChecked == true,
                Length = partialLen,
                Mode = CmbPartialMode.SelectedIndex == 1 ? PartialCommitMode.Reading : PartialCommitMode.Converted,
                RequiresStableCandidate = ChkPartialStable.IsChecked == true,
                StableLength = stableLen,
            },
        };

        _engine.Settings = updated;
        LiveBadge.Visibility = updated.LiveConversion ? Visibility.Visible : Visibility.Collapsed;
        SettingsStatus.Foreground = TextGreenBrush;
        SettingsStatus.Text = "✓ 保存しました";
    }

    private static bool TryParseInRange(string text, int min, int max, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
        value >= min && value <= max;

    private sealed record CandidateRowVm(
        string RankText,
        string SegmentedText,
        double WordBarWidth,
        double ConnBarWidth,
        string CostSummary,
        string Tooltip);

    private sealed record WordRowVm(
        WordKnob Knob,
        string DisplaySurface,
        string DisambiguatingReading,
        string PosSummary,
        string CostText,
        string BaseCostDisplay,
        Visibility BaseCostVisibility,
        TextDecorationCollection? StrikeThrough,
        string DeleteToggleLabel,
        bool CanReset,
        bool InSelectedCandidate,
        bool IsEdited,
        Brush StatusDotBrush,
        Brush CardBackground,
        Brush CardBorderBrush,
        double CardOpacity,
        Brush CostForeground,
        Brush CostBorderBrush);

    private sealed record CollocationRowVm(
        CollocationEdit Edit,
        string PolarityTitle,
        string PairText,
        Visibility ActiveVisibility,
        Brush PolarityBadgeBg,
        Brush PolarityBadgeFg,
        Brush PolarityBadgeBorder);

    private sealed record ConnectionRowVm(
        ConnectionKnob Knob,
        string TransitionTitle,
        string PosTransition,
        string CostDisplay,
        string DisableToggleLabel,
        bool CanReset,
        Brush StatusDotBrush,
        Brush CardBorderBrush,
        double CardOpacity,
        Brush CostForeground);
}
