using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Lhamiel.Models;
using Lhamiel.Util;

namespace Lhamiel.View;

/// <summary>
/// ファイル競合解決ダイアログ（Windows 風 2ペイン構成）。
/// 左右の列にソースを配置し、各ファイルの取捨選択をユーザーに委ねる。
/// </summary>
public partial class FileConflictDialog : Window
{
    private readonly List<ConflictRowViewModel> _rows;
    private readonly string[] _columnNames;
    private readonly bool _isTwoPane;
    private bool _automationRefreshPending;

    private readonly CancellationTokenSource _iconLoadCts = new();

    public FileConflictDialog() : this([], true) { }

    /// <param name="conflictGroups">競合グループ</param>
    /// <param name="isTwoPane">true: 左右2ペイン（展開時）、false: 縦1列（圧縮時）</param>
    public FileConflictDialog(List<FileConflictGroup> conflictGroups, bool isTwoPane)
    {
        _isTwoPane = isTwoPane;
        InitializeComponent();
        DialogChrome.InitializeDialog(this);

        if (conflictGroups.Count == 0)
        {
            _columnNames = ["", ""];
            _rows = [];
            return;
        }

        var firstGroup = conflictGroups[0];

        if (isTwoPane)
        {
            _columnNames =
            [
                firstGroup.Entries.Count > 0 ? (Path.GetDirectoryName(firstGroup.Entries[0].FullPath) ?? "") : "",
                firstGroup.Entries.Count > 1 ? (Path.GetDirectoryName(firstGroup.Entries[1].FullPath) ?? "") : ""
            ];

            _rows = [];
            foreach (var g in conflictGroups)
            {
                var entries = g.Entries;
                var groupRows = new List<ConflictRowViewModel>();
                for (var i = 0; i < entries.Count; i += 2)
                {
                    var left = new ConflictCellViewModel(entries[i]);
                    var right = i + 1 < entries.Count ? new ConflictCellViewModel(entries[i + 1]) : null;
                    var fileName = i == 0 ? g.ConflictingName : "";
                    groupRows.Add(new ConflictRowViewModel(fileName, g.ConflictingName, left, right) { ShowPath = false });
                }
                foreach (var row in groupRows)
                    row.GroupRows = groupRows;
                _rows.AddRange(groupRows);
            }
        }
        else
        {
            _columnNames = ["", ""];

            _rows = [];
            foreach (var g in conflictGroups)
            {
                var groupRows = new List<ConflictRowViewModel>();
                for (var i = 0; i < g.Entries.Count; i += 2)
                {
                    var left = new ConflictCellViewModel(g.Entries[i]);
                    var right = i + 1 < g.Entries.Count ? new ConflictCellViewModel(g.Entries[i + 1]) : null;
                    var fileName = i == 0 ? g.ConflictingName : "";
                    var row = new ConflictRowViewModel(fileName, g.ConflictingName, left, right)
                    {
                        ShowGroupCheckBox = i == 0,
                        ShowPath = true
                    };
                    groupRows.Add(row);
                    _rows.Add(row);
                }
                foreach (var row in groupRows)
                    row.GroupRows = groupRows;
            }
        }

        var totalConflicts = conflictGroups.Count;
        var headerStr = App.Text("Conflict.Header", totalConflicts);
        Title = headerStr;
        HeaderText.Text = headerStr;

        DescriptionText.Text = isTwoPane
            ? App.Text("Conflict.Description.Extract")
            : App.Text("Conflict.Description.Compress");

        if (isTwoPane)
        {
            var leftName = _columnNames[0];
            var rightName = _columnNames[1];
            ColumnHeaders.Children.Add(CreateColumnCheckBox(leftName, 0, isLeft: true));
            if (!string.IsNullOrEmpty(rightName))
                ColumnHeaders.Children.Add(CreateColumnCheckBox(rightName, 1, isLeft: false));
        }
        else
        {
            ColumnHeaders.IsVisible = false;
        }

        RefreshAutomationNames();
        var application = Avalonia.Application.Current;
        if (application != null)
        {
            application.ResourcesChanged += OnApplicationResourcesChanged;
            Closed += (_, _) => application.ResourcesChanged -= OnApplicationResourcesChanged;
        }
        ConflictList.ItemsSource = _rows;

        OverwriteAllButton.IsVisible = isTwoPane;
        KeepAllButton.IsVisible = !isTwoPane;

        var identicalCount = isTwoPane ? CountIdenticalFiles(conflictGroups) : CountDuplicates(_rows);
        SkipIdenticalCheckBox.Content = App.Text("Conflict.SkipIdentical", identicalCount);
        SkipIdenticalCheckBox.IsCheckedChanged += (_, _) => ApplySkipIdentical(SkipIdenticalCheckBox.IsChecked == true);

        Opened += (_, _) => _ = LoadAllIconsAsync(_iconLoadCts.Token)
            .ContinueWith(
                t => Logger.LogException("FileConflictDialog のアイコン遅延ロードに失敗", t.Exception!),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);

        Closed += (_, _) =>
        {
            try
            {
                if (!_iconLoadCts.IsCancellationRequested)
                    _iconLoadCts.Cancel();
            }
            catch (ObjectDisposedException) { }
            try { _iconLoadCts.Dispose(); }
            catch (ObjectDisposedException) { }
        };
    }

    /// <summary>
    /// 全セルのアイコンをバックグラウンドで取得する。
    /// </summary>
    private async Task LoadAllIconsAsync(CancellationToken cancellationToken)
    {
        var cells = new List<ConflictCellViewModel>(_rows.Count * 2);
        foreach (var row in _rows)
        {
            if (row.Left != null) cells.Add(row.Left);
            if (row.Right != null) cells.Add(row.Right);
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = ArchiveProgressHelper.IoBoundParallelism,
            CancellationToken = cancellationToken,
        };
        try
        {
            await Parallel.ForEachAsync(cells, options, async (cell, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                await cell.LoadIconAsync();
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// 列ヘッダーのチェックボックスを生成（「現在の場所 フォルダ名(リンク)」形式）
    /// </summary>
    private CheckBox CreateColumnCheckBox(string path, int column, bool isLeft)
    {
        var folderName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(folderName)) folderName = path;

        var prefix = isLeft
            ? App.Text("Conflict.ColumnLeft", "")
            : App.Text("Conflict.ColumnRight", "");

        var prefixBlock = new TextBlock
        {
            Text = prefix,
            FontSize = 12,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };

        var linkBlock = new TextBlock
        {
            Text = folderName,
            FontSize = 12,
            Foreground = Avalonia.Media.Brushes.DodgerBlue,
            TextDecorations = Avalonia.Media.TextDecorations.Underline,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        ToolTip.SetTip(linkBlock, path);
        linkBlock.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (Directory.Exists(path))
                FolderOpener.OpenFolder(path);
        };

        var panel = new Avalonia.Controls.WrapPanel
        {
            Children = { prefixBlock, linkBlock }
        };

        var checkBox = new CheckBox { Content = panel };
        AutomationProperties.SetName(checkBox, App.Text(isLeft ? "Conflict.ColumnLeft" : "Conflict.ColumnRight", path));
        checkBox.IsCheckedChanged += (_, _) => SetAllInColumn(_rows, isLeft, checkBox.IsChecked == true);
        Grid.SetColumn(checkBox, column);
        return checkBox;
    }

    private void OnApplicationResourcesChanged(object? sender, ResourcesChangedEventArgs e)
    {
        if (_automationRefreshPending) return;
        _automationRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _automationRefreshPending = false;
            RefreshAutomationNames();
        });
    }

    private void RefreshAutomationNames()
    {
        foreach (var row in _rows)
        {
            if (row.Left is { } left)
                left.AutomationName = GetCellAutomationName(left, isLeft: true);
            if (row.Right is { } right)
                right.AutomationName = GetCellAutomationName(right, isLeft: false);
        }

        if (_isTwoPane)
        {
            foreach (var checkBox in ColumnHeaders.Children.OfType<CheckBox>())
            {
                var column = Grid.GetColumn(checkBox);
                AutomationProperties.SetName(checkBox,
                    App.Text(column == 0 ? "Conflict.ColumnLeft" : "Conflict.ColumnRight", _columnNames[column]));
            }
        }
    }

    private string GetCellAutomationName(ConflictCellViewModel cell, bool isLeft)
    {
        var location = App.Text(_isTwoPane && !isLeft ? "Conflict.ColumnRight" : "Conflict.ColumnLeft", cell.FullPathDisplay);
        return $"{cell.Entry.RelativePath} — {location}";
    }

    /// <summary>
    /// 列全体を一括チェック/アンチェック
    /// </summary>
    internal static void SetAllInColumn(IEnumerable<ConflictRowViewModel> rows, bool isLeft, bool isChecked)
    {
        foreach (var row in rows.Where(r => r.IsVisible))
        {
            var cell = isLeft ? row.Left : row.Right;
            if (cell != null)
                cell.IsSelected = isChecked;
        }
    }

    private void ContinueButton_Click(object? sender, RoutedEventArgs e) => Close(FileConflictResult.Continue);
    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Close(FileConflictResult.Cancel);

    /// <summary>
    /// 全て上書き: チェックボックスやスキップの状態に関係なく、
    /// 全行の左ペイン（アーカイブ側）を選択して即確定する。
    /// </summary>
    private void OverwriteAllButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!_isTwoPane) return;

        foreach (var row in _rows)
        {
            row.IsVisible = true;
            if (row.GroupRows != null) ConflictRowViewModel.MoveHeader(row.GroupRows);
            if (row.Left != null) row.Left.IsSelected = true;
            if (row.Right != null) row.Right.IsSelected = false;
        }
        Close(FileConflictResult.Continue);
    }

    /// <summary>
    /// すべて残す（圧縮用）: チェックボックスやスキップの状態に関係なく、全ファイルを選択して即確定する。
    /// 同じ名前になる2件目以降には番号が付く。
    /// </summary>
    private void KeepAllButton_Click(object? sender, RoutedEventArgs e)
    {
        KeepAll(_rows);
        Close(FileConflictResult.Continue);
    }

    internal static void KeepAll(IReadOnlyList<ConflictRowViewModel> rows)
    {
        SkipDuplicates(rows, skip: false);
        foreach (var cell in rows.SelectMany(r => r.Cells))
            cell.IsSelected = true;
    }

    /// <summary>
    /// ユーザーが選択したファイルのリストを返す（relativePath は元の競合名）。
    /// 複数選択の番号付けは呼び出し側が <see cref="ConflictNameResolver"/> で行う。
    /// </summary>
    public List<(string fullPath, string relativePath)> GetSelectedFiles() => SelectFiles(_rows);

    internal static List<(string fullPath, string relativePath)> SelectFiles(IEnumerable<ConflictRowViewModel> rows)
    {
        var result = new List<(string fullPath, string relativePath)>();
        foreach (var row in rows)
        {
            if (row.Left is { IsSelected: true } left) result.Add((left.Entry.FullPath, row.GroupName));
            if (row.Right is { IsSelected: true } right) result.Add((right.Entry.FullPath, row.GroupName));
        }

        return result;
    }

    /// <summary>
    /// 2つのエントリが同一ファイルかどうかを判定する。
    /// サイズが等しく、更新日時が秒単位で一致すれば同一とみなす。
    /// </summary>
    private static bool AreEntriesIdentical(FileConflictEntry a, FileConflictEntry b)
    {
        if (a.FileSize != b.FileSize)
            return false;

        var aDate = new DateTime(a.LastModified.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond);
        var bDate = new DateTime(b.LastModified.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond);
        return aDate == bDate;
    }

    /// <summary>
    /// 日付とサイズが同一のファイルをリストから除外（非表示化）
    /// </summary>
    private void ApplySkipIdentical(bool skip)
    {
        if (_isTwoPane)
            SkipIdenticalRows(_rows, skip);
        else
            SkipDuplicates(_rows, skip);

        var displayCount = _rows.Count(r => r.IsVisible && r.HasFileName);
        var headerStr = App.Text("Conflict.Header", displayCount);
        HeaderText.Text = headerStr;
        Title = headerStr;
    }

    internal static void SkipIdenticalRows(IReadOnlyList<ConflictRowViewModel> rows, bool skip)
    {
        foreach (var row in rows)
        {
            if (row.Left == null || row.Right == null)
                continue;

            if (AreEntriesIdentical(row.Left.Entry, row.Right.Entry))
            {
                row.IsVisible = !skip;
                if (skip)
                {
                    row.Left.IsSelected = false;
                    row.Right.IsSelected = false;
                }
            }
        }

        foreach (var group in rows.Select(r => r.GroupRows).OfType<List<ConflictRowViewModel>>().Distinct())
            ConflictRowViewModel.MoveHeader(group);
    }

    /// <summary>
    /// 圧縮用。グループ内で先に出たファイルと同じものを対象から外し、先頭の1件を選択して残す。
    /// 残りが1件だけになったグループは選ぶものが無いので隠す。
    /// </summary>
    internal static void SkipDuplicates(IReadOnlyList<ConflictRowViewModel> rows, bool skip)
    {
        foreach (var group in rows.Select(r => r.GroupRows).OfType<List<ConflictRowViewModel>>().Distinct())
        {
            var cells = group.SelectMany(r => r.Cells).ToList();
            foreach (var cell in cells)
                cell.IsSkipped = false;
            if (skip)
            {
                foreach (var (first, duplicate) in FindDuplicates(cells))
                {
                    duplicate.IsSkipped = true;
                    duplicate.IsSelected = false;
                    first.IsSelected = true;
                }
            }

            var hasChoice = cells.Count(c => !c.IsSkipped) > 1;
            foreach (var row in group)
                row.IsVisible = !skip || (hasChoice && row.Cells.Any(c => !c.IsSkipped));
            ConflictRowViewModel.MoveHeader(group);
        }
    }

    private static int CountDuplicates(IEnumerable<ConflictRowViewModel> rows)
        => rows.Select(r => r.GroupRows).OfType<List<ConflictRowViewModel>>().Distinct()
            .Sum(group => FindDuplicates([.. group.SelectMany(r => r.Cells)]).Count);

    /// <summary>先に出たものと同じファイルの組を返す。フォルダーは中身を比べられないので同じとみなさない。</summary>
    private static List<(ConflictCellViewModel First, ConflictCellViewModel Duplicate)> FindDuplicates(
        List<ConflictCellViewModel> cells)
    {
        var result = new List<(ConflictCellViewModel, ConflictCellViewModel)>();
        var kept = new List<ConflictCellViewModel>();
        foreach (var cell in cells)
        {
            var first = kept.Find(k => AreEntriesIdentical(k.Entry, cell.Entry));
            if (first is null || Directory.Exists(cell.Entry.FullPath) || Directory.Exists(first.Entry.FullPath))
                kept.Add(cell);
            else
                result.Add((first, cell));
        }
        return result;
    }

    private static int CountIdenticalFiles(List<FileConflictGroup> groups)
    {
        var count = 0;
        foreach (var g in groups)
        {
            if (g.Entries.Count >= 2 && AreEntriesIdentical(g.Entries[0], g.Entries[1]))
                count++;
        }
        return count;
    }

    /// <summary>
    /// バックグラウンドスレッドから競合ダイアログを表示する。
    /// </summary>
    /// <param name="groups">表示する衝突グループのリスト</param>
    /// <param name="parentWindow">親ウィンドウ。null の場合はダイアログを表示せず全件選択で返す</param>
    /// <param name="isTwoPane">true: 左右2ペイン（展開時）、false: 縦1列（圧縮時）</param>
    /// <param name="cancellationToken">処理の取消。進捗窓を閉じた後に、閉じた窓を親にして開かないようにする。</param>
    /// <exception cref="OperationCanceledException">開く前に取り消されていたとき。</exception>
    public static async Task<(FileConflictResult result, List<(string fullPath, string relativePath)> selectedFiles)>
        ShowFromBackgroundAsync(List<FileConflictGroup> groups, Window? parentWindow, bool isTwoPane = true, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parentWindow == null)
        {
            var allFiles = groups.SelectMany(g => g.Entries.Select(e => (e.FullPath, e.RelativePath))).ToList();
            return (FileConflictResult.Continue, allFiles);
        }

        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new FileConflictDialog(groups, isTwoPane);
            var result = await dialog.ShowDialog<FileConflictResult?>(parentWindow) ?? FileConflictResult.Cancel;
            var selectedFiles = result == FileConflictResult.Continue
                ? dialog.GetSelectedFiles()
                : [];
            return (result, selectedFiles);
        });
    }
}

/// <summary>
/// 1行 = 1つの競合ファイル名。左右にセルを持つ。
/// </summary>
public class ConflictRowViewModel : ObservableObject
{
    /// <summary>
    /// 表示用ファイル名（グループの見出し行のみ設定、他の行は空）
    /// </summary>
    public string FileName { get; private set; }

    /// <summary>
    /// リネーム用のグループ名（常にファイル名を保持）
    /// </summary>
    public string GroupName { get; }

    public ConflictCellViewModel? Left { get; }
    public ConflictCellViewModel? Right { get; }
    internal IEnumerable<ConflictCellViewModel> Cells => new[] { Left, Right }.OfType<ConflictCellViewModel>();
    public bool HasLeft => Left != null;
    public bool HasRight => Right != null;
    public bool HasFileName => !string.IsNullOrEmpty(FileName);

    /// <summary>
    /// 圧縮時（縦並び）のみパス名を表示する
    /// </summary>
    public bool ShowPath { get; set; }

    /// <summary>
    /// 縦1列モードで、グループヘッダーにチェックボックスを表示するか
    /// </summary>
    public bool ShowGroupCheckBox { get; set; }

    /// <summary>
    /// 2ペインモードで、グループヘッダーにテキストラベルを表示するか
    /// </summary>
    public bool ShowGroupLabel => HasFileName && !ShowGroupCheckBox;

    /// <summary>
    /// 同グループの全行への参照（グループ一括制御用）
    /// </summary>
    public List<ConflictRowViewModel>? GroupRows { get; set; }

    private bool _isGroupSelected;
    public bool IsGroupSelected
    {
        get => _isGroupSelected;
        set
        {
            if (!SetProperty(ref _isGroupSelected, value)) return;
            if (GroupRows == null) return;
            foreach (var row in GroupRows.Where(r => r.IsVisible))
            {
                foreach (var cell in row.Cells.Where(c => !c.IsSkipped))
                    cell.IsSelected = value;
            }
        }
    }

    /// <summary>
    /// 見出しと一括チェックを、グループ内で最初に表示されている行へ移す（チェック状態は引き継ぐ）。
    /// </summary>
    internal static void MoveHeader(List<ConflictRowViewModel> group)
    {
        var current = group.FirstOrDefault(r => r.HasFileName);
        var next = group.FirstOrDefault(r => r.IsVisible);
        if (current == null || next == null || current == next) return;

        next.FileName = current.FileName;
        next.ShowGroupCheckBox = current.ShowGroupCheckBox;
        next._isGroupSelected = current._isGroupSelected;
        current.FileName = "";
        current.ShowGroupCheckBox = false;
        foreach (var row in new[] { current, next })
        {
            row.OnPropertyChanged(nameof(FileName));
            row.OnPropertyChanged(nameof(HasFileName));
            row.OnPropertyChanged(nameof(ShowGroupCheckBox));
            row.OnPropertyChanged(nameof(ShowGroupLabel));
            row.OnPropertyChanged(nameof(IsGroupSelected));
        }
    }

    private bool _isVisible = true;
    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public ConflictRowViewModel(string fileName, string groupName, ConflictCellViewModel? left, ConflictCellViewModel? right)
    {
        FileName = fileName;
        GroupName = groupName;
        Left = left;
        Right = right;
    }
}

/// <summary>
/// 左右いずれかのセル（1つのファイルバージョン）。
/// </summary>
public partial class ConflictCellViewModel : ObservableObject
{
    public FileConflictEntry Entry { get; }

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>同じファイルが先にあるため対象から外したか（圧縮のみ）。</summary>
    [ObservableProperty]
    private bool _isSkipped;

    [ObservableProperty]
    private string _automationName = "";

    public string FileSizeDisplay => Entry.FileSizeDisplay;
    public string LastModifiedDisplay => Entry.LastModified.ToString("yyyy/MM/dd HH:mm");
    public string ParentFolderName => Entry.ShortenedPath;
    public string FullPathDisplay => Path.GetDirectoryName(Entry.FullPath) ?? Entry.FullPath;

    /// <summary>
    /// OS から取得したファイルアイコン。
    /// SHGetFileInfo を UI スレッドで一括同期取得すると、衝突件数 N に比例してダイアログ表示が
    /// ブロックされる（500 件で 500ms〜2.5s）。初期値 null とし、<see cref="LoadIconAsync"/> で
    /// バックグラウンドロード完了後にバインディング通知する。
    /// </summary>
    [ObservableProperty]
    private Bitmap? _icon;

    public ConflictCellViewModel(FileConflictEntry entry)
    {
        Entry = entry;
    }

    /// <summary>
    /// バックグラウンドスレッドでアイコンを取得し、<see cref="Icon"/> プロパティに反映する。
    /// </summary>
    /// <remarks>
    /// Avalonia の binding インフラは <see cref="System.ComponentModel.INotifyPropertyChanged"/>
    /// 由来の通知を受けるとき内部で UI スレッドにマーシャリングするため、
    /// バックグラウンドからの直接代入で問題ない。
    /// <see cref="FileIconHelper"/> 側は内部でスレッドセーフキャッシュを持つ。
    /// </remarks>
    public async Task LoadIconAsync()
    {
        if (Icon != null) return;
        var entry = Entry;
        Icon = await Task.Run(() =>
        {
            try
            {
                var isRealFile = (File.Exists(entry.FullPath) || Directory.Exists(entry.FullPath))
                    && !ArchiveExtractor.IsSupportedArchiveType(entry.FullPath);
                return isRealFile
                    ? FileIconHelper.GetThumbnailOrIcon(entry.FullPath)
                    : FileIconHelper.GetFileIcon(Path.GetFileName(entry.RelativePath));
            }
            catch
            {
                return null;
            }
        });
    }
}
