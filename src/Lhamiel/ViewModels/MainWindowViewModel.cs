using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lhamiel.Models;
using Lhamiel.Util;
using Lhamiel.View;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
namespace Lhamiel.ViewModels;

/// <summary>
/// 圧縮レベルの表示用クラス（リソースキーから動的に表示名を取得）
/// </summary>
public record CompressionLevelItem(int Level, string ResourceKey)
{
    public string Name => App.Text(ResourceKey);
}

/// <summary>LZH 圧縮方式の表示用クラス。</summary>
public record LzhCompressionMethodItem(string Method)
{
    public string Name => Method == "LH0" ? $"{App.Text("CompressionLevel.None")} (LH0)" : Method;
}

/// <summary>
/// テーマ選択肢の表示用クラス（リソースキーから動的に表示名を取得）
/// </summary>
public record ThemeItem(string Key, string ResourceKey)
{
    public string DisplayName => App.Text(ResourceKey);
}

/// <summary>
/// ロケール選択肢の表示用クラス（固定表示名）
/// </summary>
public record FileIconOption(string Key, string ResourceKey)
{
    public string DisplayName => App.Text(ResourceKey);
}

public record AppIconOption(string Key, string ResourceKey)
{
    public string DisplayName => App.Text(ResourceKey);
}

public record LocaleItem(string Key, string DisplayName);

/// <summary>
/// MainWindow の ViewModel（MVVM）
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    private const int DefaultCompressionLevel = 5;

    private readonly SettingsManager _settingsManager;
    private readonly Func<Task<string?>> _pickExtractionFolder;
    private readonly Func<Task<string?>> _pickCompressionFolder;
    private readonly Action<ProgressWindow> _showProgressWindow;

    // PasswordModeRadioSyncCallback は CodeRabbit #3381138457 を受けて廃止し、
    // MainWindow 側で INotifyPropertyChanged を購読する一般化された方式へ移行した。
    private bool _isLoading;
    private CancellationTokenSource? _autoSaveCts;

    [ObservableProperty]
    private string _selectedTheme = "System";

    [ObservableProperty]
    private string _extractionOutputDirectory = string.Empty;

    [ObservableProperty]
    private string _compressionOutputDirectory = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsZipFormat))]
    [NotifyPropertyChangedFor(nameof(IsSevenZipFormat))]
    [NotifyPropertyChangedFor(nameof(IsTarFormat))]
    [NotifyPropertyChangedFor(nameof(IsLzhFormat))]
    [NotifyPropertyChangedFor(nameof(IsZipOrSevenZipFormat))]
    [NotifyPropertyChangedFor(nameof(IsPasswordUnsupportedFormat))]
    [NotifyPropertyChangedFor(nameof(IsPasswordSubPanelVisible))]
    [NotifyPropertyChangedFor(nameof(IsZipFormatAndPasswordOn))]
    [NotifyPropertyChangedFor(nameof(ShowZipExplorerWarning))]
    [NotifyPropertyChangedFor(nameof(EncryptFileNamesEnabled))]
    private string _selectedCompressionFormat = "ZIP";

    [ObservableProperty]
    private bool _extractionOutputToSameDirectory;

    [ObservableProperty]
    private bool _extractionOutputToDirectory = true;

    [ObservableProperty]
    private bool _compressionOutputToSameDirectory;

    [ObservableProperty]
    private bool _compressionOutputToDirectory = true;

    [ObservableProperty]
    private bool _openExtractionOutputFolder = true;

    [ObservableProperty]
    private bool _createArchiveNameFolder = true;

    [ObservableProperty]
    private bool _openCompressionOutputFolder = true;

    [ObservableProperty]
    private bool _compressMultipleAsOne;

    [ObservableProperty]
    private bool _includeHiddenAndSystemEntries = true;

    [ObservableProperty]
    private bool _respectNestedGitignore;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInvalidSourceIgnoreFileNames))]
    private string _sourceIgnoreFileNamesText = ".gitignore";

    /// <summary>
    /// 圧縮元内で探す除外ルールファイル名が、単純ファイル名の優先リストとして有効かどうか。
    /// 不正入力中は直前の有効な永続値を保持し、UI に検証エラーだけを表示する。
    /// </summary>
    public bool HasInvalidSourceIgnoreFileNames =>
        !TryParseSourceIgnoreFileNamesText(SourceIgnoreFileNamesText, out _);

    // ──────────────────────────────────────────────
    // パスワード保護 (v1.0.181+)
    // ──────────────────────────────────────────────

    /// <summary>
    /// パスワード保護を有効化するかどうか。OFF→ON 遷移時に <see cref="EncryptFileNames"/> を
    /// true にリセットする（decision #4: 「パスワード ON のたび強制 true」）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPasswordSubPanelVisible))]
    [NotifyPropertyChangedFor(nameof(IsZipFormatAndPasswordOn))]
    [NotifyPropertyChangedFor(nameof(ShowZipExplorerWarning))]
    [NotifyPropertyChangedFor(nameof(IsRememberModeActive))]
    private bool _isPasswordProtectionEnabled;

    /// <summary>
    /// 7z アーカイブ内のファイル名（ヘッダ）も暗号化するか。
    /// 永続化しない（decision #4: パスワード ON のたびに毎回 true で初期化）。
    /// ZIP では仕様上不可能なので UI で disabled になる。
    /// </summary>
    [ObservableProperty]
    private bool _encryptFileNames = true;

    /// <summary>
    /// パスワード入力モード（"PromptEachTime" or "Remember"）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRememberModeActive))]
    private string _passwordMode = "PromptEachTime";

    // === 派生プロパティ (XAML compiled binding 用) ===

    public bool IsZipFormat => string.Equals(SelectedCompressionFormat, "ZIP", StringComparison.OrdinalIgnoreCase);
    public bool IsSevenZipFormat => string.Equals(SelectedCompressionFormat, "7z", StringComparison.OrdinalIgnoreCase);
    public bool IsTarFormat => string.Equals(SelectedCompressionFormat, "TAR", StringComparison.OrdinalIgnoreCase);
    public bool IsLzhFormat => string.Equals(SelectedCompressionFormat, "LZH", StringComparison.OrdinalIgnoreCase);
    public bool IsZipOrSevenZipFormat => IsZipFormat || IsSevenZipFormat;
    public bool IsPasswordUnsupportedFormat => !IsZipOrSevenZipFormat;
    public bool IsPasswordSubPanelVisible => IsPasswordProtectionEnabled && IsZipOrSevenZipFormat;
    public bool IsZipFormatAndPasswordOn => IsZipFormat && IsPasswordProtectionEnabled;
    public bool ShowZipExplorerWarning => IsZipFormatAndPasswordOn;
    /// <summary>EncryptFileNames チェックボックスを有効にする条件: format=7z（ZIP では仕様上不可能）。</summary>
    public bool EncryptFileNamesEnabled => IsSevenZipFormat;
    public bool IsRememberModeActive => IsPasswordProtectionEnabled
                                        && string.Equals(PasswordMode, "Remember", StringComparison.Ordinal);

    /// <summary>保存済みパスワード ciphertext があるかどうか（UI に「設定済 / 未設定」を表示するため）。</summary>
    public bool HasSavedPassword =>
        SettingsManager.Instance.Current.EncryptedCompressionPassword is { Length: > 0 };

    /// <summary>「設定済 / 未設定」のローカライズ済み表示テキスト。</summary>
    public string SavedPasswordStatusText => HasSavedPassword
        ? App.Text("Settings.Compression.SavedPasswordStatus.Set")
        : App.Text("Settings.Compression.SavedPasswordStatus.NotSet");

    /// <summary>
    /// VM 外 (ArchiveProcessor の Remember 初回保存等) で
    /// <see cref="Settings.EncryptedCompressionPassword"/> が変化したとき発火する内部 event。
    /// VM コンストラクタで購読し、<see cref="HasSavedPassword"/> /
    /// <see cref="SavedPasswordStatusText"/> の PropertyChanged を再発火して
    /// 設定パネルの「設定済 / 未設定」と「Clear」ボタンの enable 状態を即時更新する
    /// (codex P2 #3382276703)。
    /// </summary>
    internal static event Action? SavedPasswordExternallyChanged;

    /// <summary>VM 外から ciphertext 更新を通知するためのトリガー。</summary>
    internal static void RaiseSavedPasswordExternallyChanged()
        => SavedPasswordExternallyChanged?.Invoke();

    /// <summary>
    /// メイン画面起動時に Velopack 自動更新チェックを走らせるかどうかの UI バインディング。
    /// 「全般」タブのチェックボックスから ON/OFF を切り替える。
    /// </summary>
    [ObservableProperty]
    private bool _check4UpdatesOnStartup = true;

    /// <summary>
    /// ファイルの右クリックメニューに「Lhamielで展開」を表示するかどうか。
    /// </summary>
    [ObservableProperty]
    private bool _addExtractToContextMenu;

    /// <summary>
    /// ファイルとフォルダの右クリックメニューに「Lhamielで圧縮」を表示するかどうか。
    /// </summary>
    [ObservableProperty]
    private bool _addCompressToContextMenu;

    [ObservableProperty]
    private int _selectedDirectoryStructureMode;

    [ObservableProperty]
    private string _selectedLocale = "";

    [ObservableProperty]
    private string _selectedFileIconVariant = Settings.FileIconVariantClassic;

    [ObservableProperty]
    private string _selectedAppIconVariant = Settings.AppIconVariantClassic;

    [ObservableProperty]
    private int _zipCompressionLevel = 5;

    [ObservableProperty]
    private int _sevenZipCompressionLevel = 5;

    [ObservableProperty]
    private string _lzhCompressionMethod = "LH5";

    [ObservableProperty]
    private LzhCompressionMethodItem? _selectedLzhMethod;

    public ObservableCollection<LzhCompressionMethodItem> LzhCompressionMethods { get; } =
        new(Settings.SupportedLzhCompressionMethods.Select(method => new LzhCompressionMethodItem(method)));

    [ObservableProperty]
    private CompressionLevelItem? _selectedZipLevel;

    [ObservableProperty]
    private CompressionLevelItem? _selectedSevenZipLevel;

    [ObservableProperty]
    private string _newExcludedFilePattern = string.Empty;

    [ObservableProperty]
    private string? _selectedExcludedFilePattern;

    /// <summary>
    /// 設定値を 300ms デバウンス後に保存する（ロード中は抑制）。
    /// 連続する UI 操作（スライダー等）のディスク I/O を束ねる。
    /// </summary>
    private void AutoSave()
    {
        if (_isLoading) return;
        _autoSaveCts?.Cancel();
        _autoSaveCts?.Dispose();
        _autoSaveCts = new CancellationTokenSource();
        var token = _autoSaveCts.Token;
        _ = ExecuteAutoSaveAsync(token);
    }

    /// <summary>
    /// 保留中の debounce 付き自動保存をキャンセルして即時保存する。
    /// アプリ終了時に呼び出して設定ロストを防ぐ。
    /// </summary>
    internal void FlushPendingAutoSave()
    {
        _autoSaveCts?.Cancel();
        _autoSaveCts?.Dispose();
        _autoSaveCts = null;
        try
        {
            ApplySettingsToManager();
            _settingsManager.Save();
        }
        catch (Exception ex)
        {
            Logger.LogException("終了時の設定フラッシュに失敗", ex);
        }
    }

    private void ApplySettingsToManager()
    {
        var hasValidSourceIgnoreFileNames = TryParseSourceIgnoreFileNamesText(
            SourceIgnoreFileNamesText,
            out var sourceIgnoreFileNames);

        _settingsManager.Mutate(s =>
        {
            s.Theme = SelectedTheme;
            s.Locale = SelectedLocale;
            s.CompressionFormat = SelectedCompressionFormat ?? "ZIP";
            s.FileIconVariant = Settings.NormalizeFileIconVariant(SelectedFileIconVariant);
            s.AppIconVariant = Settings.NormalizeAppIconVariant(SelectedAppIconVariant);
            s.ExtractionOutputDirectory = ExtractionOutputDirectory;
            s.CompressionOutputDirectory = CompressionOutputDirectory;
            s.ExtractionOutputToSameDirectory = ExtractionOutputToSameDirectory;
            s.CompressionOutputToSameDirectory = CompressionOutputToSameDirectory;
            s.OpenExtractionOutputFolder = OpenExtractionOutputFolder;
            s.CreateArchiveNameFolder = CreateArchiveNameFolder;
            s.OpenCompressionOutputFolder = OpenCompressionOutputFolder;
            s.CompressMultipleAsOne = CompressMultipleAsOne;
            s.IncludeHiddenAndSystemEntries = IncludeHiddenAndSystemEntries;
            s.RespectNestedGitignore = RespectNestedGitignore;
            if (hasValidSourceIgnoreFileNames)
                s.SourceIgnoreFileNames = sourceIgnoreFileNames;
            s.Check4UpdatesOnStartup = Check4UpdatesOnStartup;
            // 登録の適用中は、未適用の UI 値ではなく適用済みの値を保存する（終了時のフラッシュと登録状態を一致させる）。
            s.AddExtractToContextMenu = _contextMenuApplying ? _appliedExtractToContextMenu : AddExtractToContextMenu;
            s.AddCompressToContextMenu = _contextMenuApplying ? _appliedCompressToContextMenu : AddCompressToContextMenu;
            s.DirectoryStructureMode = (DirectoryStructureMode)SelectedDirectoryStructureMode;
            s.ZipCompressionLevel = ZipCompressionLevel;
            s.SevenZipCompressionLevel = SevenZipCompressionLevel;
            s.LzhCompressionMethod = LzhCompressionMethod;
            // パスワード保護: 永続化するのは ON/OFF と Mode のみ。
            // EncryptFileNames は実行時のみの選択値（パスワード ON のたびに true 強制リセット、
            // decision #4）で、永続化は [JsonIgnore] が防ぐが、in-memory の Settings には同期する
            // (codex P2 #3385301556)。シェル/IPC 圧縮 (App.ProcessCommandLineFiles) は
            // FlushPendingAutoSave → CreateSnapshot (MemberwiseClone) で本メソッドの結果を
            // そのまま見るため、ここで同期しないと UI でチェックを外しても snapshot が
            // 古い値 (デフォルト true) を引きずり he=on で圧縮される。
            // EncryptedCompressionPassword は ArchiveProcessor 側で MutateAndSave 経由で更新する。
            //
            // codex P2 #3384524013: TAR 選択中は false で永続化する (ドロップ経路の Snapshot 押し下げ
            // と同じ coerce を永続層にも適用)。永続層に「TAR + 保護 ON」という矛盾状態を残すと、
            // シェル/CLI 圧縮 (App.axaml.cs) が永続設定をそのまま使い、
            // TryResolveCompressionPasswordAsync の TAR fail-loud guard に当たって
            // アーカイブ作成前に必ず失敗する。VM 側の値は保持されるので、セッション内で
            // ZIP/7z に戻せば次の AutoSave で true が復活する (TAR 選択のままアプリを
            // 再起動した場合のみ保護 OFF からの再有効化が必要になる、許容トレードオフ)。
            s.IsPasswordProtectionEnabled = IsPasswordProtectionEnabled
                && IsZipOrSevenZipFormat;
            s.PasswordMode = PasswordMode;
            s.EncryptFileNames = EncryptFileNames;
            // 除外パターンは .lhaignore ファイルが真の源なので、settings.json には書き出さない。
        });
    }

    private async Task ExecuteAutoSaveAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(300, token).ConfigureAwait(false);
            // VM の設定は UI スレッドでまとめて読み、待機中に取り消された保存は実行しない。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                ApplySettingsToManager();
            }, DispatcherPriority.Default, token).GetTask().ConfigureAwait(false);
            // ディスク保存は背景で続け、設定変更や終了時フラッシュによる取消を再確認する。
            token.ThrowIfCancellationRequested();
            _settingsManager.Save();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogException("設定の自動保存に失敗", ex);
        }
    }

    partial void OnSelectedThemeChanged(string value)
    {
        App.SetTheme(value);
        AutoSave();
    }

    partial void OnSelectedLocaleChanged(string value)
    {
        App.SetLocale(value);

        // ロケール変更後、App.Text() で動的に表示名を取得するドロップダウンを再描画
        OnPropertyChanged(nameof(ThemeOptions));
        OnPropertyChanged(nameof(FileIconOptions));
        OnPropertyChanged(nameof(AppIconOptions));
        RefreshCompressionLevels();
        // 保存済みパスワード状態ラベル ("設定済み" / "未設定 (次回...)") も App.Text() ベースなので
        // ロケール変更で再評価が必要 (CodeRabbit outside-diff、MainWindowViewModel.cs:292-300)。
        OnPropertyChanged(nameof(SavedPasswordStatusText));

        AutoSave();
    }

    partial void OnSelectedCompressionFormatChanged(string value) => AutoSave();

    /// <summary>
    /// 直近に関連付けへ適用済みのアイコンバリアント (正規化済み)。
    /// 関連付けタブの ComboBox は <c>SelectedValue</c> + <c>SelectedValueBinding</c> で、
    /// 初期化 (起動時 or タブ初表示時) に <c>SelectedFileIconVariant</c> を
    /// 「現在値 → null/空 → 現在値」と書き戻すことがあり、そのたびに
    /// <c>OnSelectedFileIconVariantChanged</c> が発火する。実際にバリアントが
    /// 変わったときだけ関連付けアイコンを再適用するため、適用済みの値を保持して照合する
    /// (これをしないと起動/タブ表示のたびに全関連付けを再登録 + SHChangeNotify する回帰になる)。
    /// </summary>
    private string? _appliedFileIconVariant;

    /// <summary>
    /// ComboBox の初期化時に生じる一時的な空値・同値の書き戻しで、
    /// ウィンドウとショートカットのアイコンを不要に再適用しないためのガード。
    /// </summary>
    private string? _appliedAppIconVariant;

    partial void OnSelectedFileIconVariantChanged(string value)
    {
        OnPropertyChanged(nameof(FileIconPreview));
        AutoSave();
        if (_isLoading)
            return;

        // 空値 (ComboBox 初期化中の一時的な書き戻し) と同値は無視し、
        // 実際にアイコンバリアントが変わったときだけ関連付けを再適用する。
        var normalized = Settings.NormalizeFileIconVariant(value);
        if (string.IsNullOrEmpty(value) || string.Equals(normalized, _appliedFileIconVariant, StringComparison.Ordinal))
            return;

        // 適用できなかったときは適用済みの値を進めず、選び直しで再適用できるようにする。
        var previousApplied = _appliedFileIconVariant;
        _appliedFileIconVariant = normalized;
        if (!ApplyAssociationSettings(refreshAssociatedIcons: true))
            _appliedFileIconVariant = previousApplied;
    }

    partial void OnSelectedAppIconVariantChanged(string value)
    {
        OnPropertyChanged(nameof(AppIconPreview));
        AutoSave();
        if (_isLoading)
            return;

        var normalized = Settings.NormalizeAppIconVariant(value);
        if (string.IsNullOrEmpty(value) || string.Equals(normalized, _appliedAppIconVariant, StringComparison.Ordinal))
            return;

        _appliedAppIconVariant = normalized;
        AppIconManager.ApplyToOpenWindows(normalized);
        // 開いているウィンドウのアイコンはメモリ上の表示だけなので適用する。ショートカット（外部ファイル）は、
        // 設定を読めていないセッションでは書き換えない。
        if (RefuseExternalChangeWhenSettingsUnreadable())
            return;
        ShortcutCreator.RefreshKnownApplicationShortcutIcons(normalized);
    }

    /// <summary>
    /// このセッションが settings.json を読めず既定値で動いているとき、外部状態（右クリックメニュー・関連付け・
    /// ショートカット）を変える操作を適用前に拒否し、理由を通知する。拒否したら true。
    /// </summary>
    private bool RefuseExternalChangeWhenSettingsUnreadable()
    {
        if (!_settingsManager.StartedWithUnreadableSettings)
            return false;

        Logger.Log("settings.json を読めていないため、外部状態を変更する操作を拒否しました", LogLevel.Warning);
        _ = MessageService.ShowError(App.Text("Error.SettingsUnreadableExternalChange"));
        return true;
    }

    partial void OnExtractionOutputDirectoryChanged(string value) => AutoSave();

    partial void OnCompressionOutputDirectoryChanged(string value) => AutoSave();

    partial void OnOpenExtractionOutputFolderChanged(bool value) => AutoSave();

    partial void OnCreateArchiveNameFolderChanged(bool value) => AutoSave();

    partial void OnOpenCompressionOutputFolderChanged(bool value) => AutoSave();

    partial void OnCompressMultipleAsOneChanged(bool value) => AutoSave();

    partial void OnIncludeHiddenAndSystemEntriesChanged(bool value) => AutoSave();
    partial void OnRespectNestedGitignoreChanged(bool value) => AutoSave();
    partial void OnSourceIgnoreFileNamesTextChanged(string value)
    {
        if (!HasInvalidSourceIgnoreFileNames)
            AutoSave();
    }

    private static bool TryParseSourceIgnoreFileNamesText(string text, out string[] fileNames) =>
        Settings.TryNormalizeSourceIgnoreFileNames(text.Split('\n'), out fileNames);

    // ──────────────────────────────────────────────
    // パスワード保護のハンドラ + コマンド
    // ──────────────────────────────────────────────

    private bool _suppressPasswordModeWipe;

    /// <summary>
    /// IsPasswordProtectionEnabled の値変化ハンドラ。
    /// false → true 遷移で EncryptFileNames を true に強制リセット（decision #4）。
    /// </summary>
    partial void OnIsPasswordProtectionEnabledChanged(bool value)
    {
        if (value)
        {
            // パスワード ON にしたら毎回ファイル名暗号化も ON（decision #4）。
            EncryptFileNames = true;
        }
        AutoSave();
    }

    partial void OnEncryptFileNamesChanged(bool value)
    {
        // 永続化しないので AutoSave は呼ばない（実行時のみの選択値）。
        // 派生 UI への通知は [ObservableProperty] が自動発行する。
        // in-memory の Settings への同期は、ドロップ経路は snapshot 直前の Mutate、
        // シェル/IPC 経路は FlushPendingAutoSave → ApplySettingsToManager が担う
        // (codex P2 #3385301556)。どちらも圧縮開始時に必ず通るため、ここでの即時同期は不要。
    }

    partial void OnPasswordModeChanged(string value)
    {
        // 抑制フラグ ON（UI ロールバック中）は無視
        if (_suppressPasswordModeWipe)
        {
            AutoSave();
            return;
        }

        // Remember → PromptEachTime 遷移 + 保存済みパスワードあり: ConfirmDialog で確認
        if (string.Equals(value, "PromptEachTime", StringComparison.Ordinal)
            && SettingsManager.Instance.Current.EncryptedCompressionPassword is { Length: > 0 })
        {
            _ = HandlePromptEachTimeTransitionAsync();
            return;
        }

        AutoSave();
    }

    private async Task HandlePromptEachTimeTransitionAsync()
    {
        var owner = GetMainWindowSafe();
        if (owner is null)
        {
            // MainWindow が無い経路（起動直後の race など）は安全側に倒して AutoSave のみ。
            AutoSave();
            return;
        }
        bool confirmed;
        try
        {
            confirmed = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var dialog = new ConfirmDialog(
                    App.Text("Confirm.WipeSavedPassword.Message"),
                    App.Text("Confirm.WipeSavedPassword.Title"));
                return await dialog.ShowDialog<bool>(owner);
            });
        }
        catch (Exception ex)
        {
            // 確認を経ないままモードだけが PromptEachTime で保存されないよう、画面を Remember へ戻す。
            RevertPasswordModeToRemember();
            Logger.LogException("保存済みパスワード削除の確認ダイアログでエラーが発生", ex);
            return;
        }

        if (confirmed)
        {
            // 1 トランザクションで mode + ciphertext を更新（中間状態を作らない、critique security #3）
            try
            {
                SettingsManager.Instance.MutateAndSave(s =>
                {
                    s.PasswordMode = "PromptEachTime";
                    s.EncryptedCompressionPassword = null;
                });
            }
            catch (Exception ex)
            {
                // 保存中止・失敗時のメモリは SettingsManager が変更前へ戻し済み。UI だけを Remember へ戻す。
                RevertPasswordModeToRemember();
                Logger.LogException("保存済みパスワードの削除に失敗", ex);
                _ = MessageService.ShowError(App.Text("Error.SaveSettingsFailed", ex.Message));
            }
            OnPropertyChanged(nameof(HasSavedPassword));
            OnPropertyChanged(nameof(SavedPasswordStatusText));
        }
        else
        {
            // RadioButton を Remember に戻す（_suppressPasswordModeWipe で再帰防止）
            // PasswordMode セッターは ObservableProperty が PropertyChanged を発火するので、
            // MainWindow 側で購読している InitPasswordModeRadioButtons が UI 上の radio も Remember に戻す
            // (CodeRabbit #3381138457: PropertyChanged 購読方式に統一)。
            RevertPasswordModeToRemember();
        }
    }

    /// <summary>パスワードモードを Remember へ戻す（<c>_suppressPasswordModeWipe</c> で確認処理の再帰を防ぐ）。</summary>
    private void RevertPasswordModeToRemember()
    {
        _suppressPasswordModeWipe = true;
        try { PasswordMode = "Remember"; }
        finally { _suppressPasswordModeWipe = false; }
    }

    /// <summary>保存済みパスワードを削除する（確認ダイアログあり）。</summary>
    [RelayCommand]
    private async Task ClearSavedPasswordAsync()
    {
        if (!HasSavedPassword) return;
        var owner = GetMainWindowSafe();
        if (owner is null) return;
        var confirmed = await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new ConfirmDialog(
                App.Text("Confirm.ClearSavedPassword.Message"),
                App.Text("Confirm.ClearSavedPassword.Title"));
            return await dialog.ShowDialog<bool>(owner);
        });
        if (!confirmed) return;

        try
        {
            SettingsManager.Instance.MutateAndSave(s => s.EncryptedCompressionPassword = null);
        }
        catch (Exception ex)
        {
            // 保存失敗時のメモリは SettingsManager が変更前へ戻し済み（表示と実体は一致している）。
            Logger.LogException("保存済みパスワードの削除に失敗", ex);
            _ = MessageService.ShowError(App.Text("Error.SaveSettingsFailed", ex.Message));
        }
        OnPropertyChanged(nameof(HasSavedPassword));
        OnPropertyChanged(nameof(SavedPasswordStatusText));
    }

    /// <summary>保存済みパスワードを変更する（PasswordDialog で新規入力）。</summary>
    [RelayCommand]
    private async Task ChangeSavedPasswordAsync()
    {
        var owner = GetMainWindowSafe();
        // codex P2 #3384761806: ZIP 選択中は圧縮時 (TryResolveCompressionPasswordAsync) と
        // 同じ ASCII 制約を入力時に検証する。バイパスすると「設定済」表示なのに ZIP 圧縮の
        // たびに一時パスワードを要求される使えない保存値ができる。7z 選択中は非 ASCII も
        // 有効なので制限しない (後で ZIP に切り替えた場合は圧縮時の再プロンプトで救済される)。
        var isZip = string.Equals(SelectedCompressionFormat, "ZIP", StringComparison.OrdinalIgnoreCase);
        var newPassword = await ArchiveProcessor.PromptCompressionPasswordAsync(
            App.Text("Settings.Compression.ChangeSavedPassword"), isZip, owner, CancellationToken.None);

        if (newPassword is null) return;

        try
        {
            // 平文を扱う try スコープでログ redaction を掛ける (CodeRabbit #3381138482)。
            // Protect 内部やこの try の catch で平文混入経路があってもマスクされる。
            using var _ = Logger.RegisterRedactionToken(newPassword);
            var ciphertext = CompressionPasswordSession.Protect(newPassword);
            // 保存失敗時のメモリは SettingsManager が変更前へ戻す。
            SettingsManager.Instance.MutateAndSave(s => s.EncryptedCompressionPassword = ciphertext);
            OnPropertyChanged(nameof(HasSavedPassword));
            OnPropertyChanged(nameof(SavedPasswordStatusText));
        }
        catch (Exception ex)
        {
            Logger.LogException("圧縮パスワードの保存に失敗", ex);
            _ = MessageService.ShowError(App.Text("Error.SaveSettingsFailed", ex.Message));
        }
    }

    /// <summary>アクティブな MainWindow を取得する（取れない場合は null）。</summary>
    private static Window? GetMainWindowSafe()
    {
        try
        {
            return (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        }
        catch { return null; }
    }

    partial void OnCheck4UpdatesOnStartupChanged(bool value) => AutoSave();

    partial void OnAddExtractToContextMenuChanged(bool value)
    {
        ApplyContextMenuChange(() => AddExtractToContextMenu = !value);
    }

    partial void OnAddCompressToContextMenuChanged(bool value)
    {
        ApplyContextMenuChange(() => AddCompressToContextMenu = !value);
    }

    /// <summary>右クリックメニューの設定変更を適用し、失敗時は <paramref name="rollback"/> で UI と永続設定を変更前へ戻す。</summary>
    private void ApplyContextMenuChange(Action rollback)
    {
        if (_isLoading)
            return;

        // 設定を読めていないセッションでは、既定値を根拠に登録を変えない（適用前に拒否して UI を戻す）。
        if (RefuseExternalChangeWhenSettingsUnreadable())
        {
            RunWithoutSideEffects(rollback);
            return;
        }

        // 登録中の切替は、実行中の適用ループが完了後に最新の UI 値を再確認して直列に処理する。
        if (_contextMenuApplying)
            return;

        _contextMenuApplying = true;
        _ = ApplyContextMenuChangesAsync();
    }

    /// <summary>UI 値の変更通知による保存・適用を起こさずに <paramref name="action"/> を実行する。</summary>
    private void RunWithoutSideEffects(Action action)
    {
        var wasLoading = _isLoading;
        _isLoading = true;
        try
        {
            action();
        }
        finally
        {
            _isLoading = wasLoading;
        }
    }

    /// <summary>
    /// 右クリックメニューの登録（MSIX 登録の同期待ちを含む）を背景スレッドで行い、UI スレッドを塞がない。
    /// 実行中は 1 件ずつ直列に処理し、完了ごとに UI の最新値と適用済みの値を比べて続きを適用する。
    /// 設定の保存は適用成功後に UI スレッドで行い、失敗時の巻き戻しと通知も UI スレッドで行う。
    /// </summary>
    private async Task ApplyContextMenuChangesAsync()
    {
        try
        {
            // UI の最新値が適用済みの値と違う間、1 件ずつ適用する。
            while (AddExtractToContextMenu != _appliedExtractToContextMenu
                   || AddCompressToContextMenu != _appliedCompressToContextMenu)
            {
                var extract = AddExtractToContextMenu;
                var compress = AddCompressToContextMenu;
                var work = StartContextMenuRegistration(extract, compress);
                _contextMenuRegistrationWork = (work, extract, compress);
                var succeeded = await work.ConfigureAwait(true);
                _contextMenuRegistrationWork = null;

                // 終了処理が結果を反映済み（または待ちきれず放棄）なので、二重の適用・保存・通知をしない。
                if (_exiting)
                    return;

                if (succeeded)
                {
                    _appliedExtractToContextMenu = extract;
                    _appliedCompressToContextMenu = compress;
                    AutoSave();
                    continue;
                }

                // 適用に失敗した場合は、UI と永続設定を実際の適用済みの状態へ戻す。
                RevertContextMenuToApplied();
                _ = MessageService.ShowError(App.Text("Error.ApplyAssociation"));
            }
        }
        finally
        {
            _contextMenuApplying = false;
        }
    }

    private void RevertContextMenuToApplied() => RunWithoutSideEffects(() =>
    {
        AddExtractToContextMenu = _appliedExtractToContextMenu;
        AddCompressToContextMenu = _appliedCompressToContextMenu;
    });

    /// <summary>
    /// ThreadPool（MTA）で登録を開始する。ネイティブ側も自前の MTA スレッドで MSIX 登録を待つため、前提は変わらない。
    /// 返す Task は UI スレッドへ戻る継続を持たないので、終了処理が UI スレッドから待ってもデッドロックしない。
    /// </summary>
    private static Task<bool> StartContextMenuRegistration(bool extract, bool compress) => Task.Run(() =>
    {
        try
        {
            return ShellContextMenu.SetEnabled(extract, compress);
        }
        catch (Exception ex)
        {
            Logger.LogException("右クリックメニューの適用で予期しないエラーが発生", ex);
            return false;
        }
    });

    /// <summary>進行中の登録（背景 Task と、その対象値）。登録中でなければ null。</summary>
    private (Task<bool> Task, bool Extract, bool Compress)? _contextMenuRegistrationWork;

    private volatile bool _exiting;

    /// <summary>
    /// 終了時の設定フラッシュの前に呼ぶ。進行中の右クリックメニュー登録を待ち、成功ならその値を適用済みとして反映する。
    /// 待ちは上限付き: 登録は MSIX の配置を伴い数秒かかり得るが、終了を無期限に止めないため 10 秒で打ち切り、
    /// 打ち切った場合は適用済みの旧値が保存される（次回の更新時か、利用者の再切替で設定へ合わせ直される）。
    /// </summary>
    internal void CompleteContextMenuRegistrationBeforeExit()
    {
        _exiting = true;
        if (_contextMenuRegistrationWork is not { } work)
            return;

        try
        {
            if (!work.Task.Wait(TimeSpan.FromSeconds(10)))
            {
                Logger.Log("右クリックメニューの登録が終了時に完了しなかったため、適用済みの設定を保存します", LogLevel.Warning);
                return;
            }

            if (work.Task.Result)
            {
                _appliedExtractToContextMenu = work.Extract;
                _appliedCompressToContextMenu = work.Compress;
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("終了時の右クリックメニュー登録の待機に失敗", ex);
        }
    }

    /// <summary>右クリックメニューの登録を実際に適用済みの値（読み込み時または直近の成功時点）。</summary>
    private bool _appliedExtractToContextMenu;
    private bool _appliedCompressToContextMenu;
    private bool _contextMenuApplying;

    partial void OnSelectedDirectoryStructureModeChanged(int value) => AutoSave();

    partial void OnZipCompressionLevelChanged(int value)
    {
        SelectedZipLevel = CompressionLevels.FirstOrDefault(l => l.Level == value) ?? CompressionLevels.FirstOrDefault(l => l.Level == DefaultCompressionLevel);
        AutoSave();
    }

    partial void OnSevenZipCompressionLevelChanged(int value)
    {
        SelectedSevenZipLevel = CompressionLevels.FirstOrDefault(l => l.Level == value) ?? CompressionLevels.FirstOrDefault(l => l.Level == DefaultCompressionLevel);
        AutoSave();
    }

    partial void OnLzhCompressionMethodChanged(string value)
    {
        SelectedLzhMethod = LzhCompressionMethods.FirstOrDefault(m => m.Method == value)
            ?? LzhCompressionMethods.First(m => m.Method == "LH5");
        AutoSave();
    }

    partial void OnSelectedLzhMethodChanged(LzhCompressionMethodItem? value)
    {
        if (value != null) LzhCompressionMethod = value.Method;
    }

    partial void OnSelectedZipLevelChanged(CompressionLevelItem? value)
    {
        if (value != null) ZipCompressionLevel = value.Level;
    }

    partial void OnSelectedSevenZipLevelChanged(CompressionLevelItem? value)
    {
        if (value != null) SevenZipCompressionLevel = value.Level;
    }

    /// <summary>
    /// 圧縮レベルの選択肢
    /// </summary>
    public ObservableCollection<CompressionLevelItem> CompressionLevels { get; } =
    [
        new CompressionLevelItem(0, "CompressionLevel.None"),
        new CompressionLevelItem(1, "CompressionLevel.Fastest"),
        new CompressionLevelItem(3, "CompressionLevel.Fast"),
        new CompressionLevelItem(5, "CompressionLevel.Normal"),
        new CompressionLevelItem(7, "CompressionLevel.Maximum"),
        new CompressionLevelItem(9, "CompressionLevel.Ultra")
    ];

    /// <summary>
    /// 圧縮レベルのコレクションをリフレッシュ（ロケール変更時に表示名を更新）。
    /// CompressionLevelItem は record なので Name プロパティ自体は値が変わらず（App.Text が動的に解決）、
    /// ロケール切替時はバインドされた ComboBox に「アイテム自体が変わった」と伝えるだけでよい。
    /// Clear + Add で 7 回の CollectionChanged を発火する代わりに、各アイテムを同位置で Replace して
    /// CollectionChanged 発火数を削減する。
    /// </summary>
    private void RefreshCompressionLevels()
    {
        var savedZipLevel = ZipCompressionLevel;
        var savedSevenZipLevel = SevenZipCompressionLevel;
        var savedLzhMethod = LzhCompressionMethod;

        // 呼び出し元（LoadFromSettings 中のロケール設定など）が読み込み中なら、その状態を壊さず元へ戻す。
        var wasLoading = _isLoading;
        _isLoading = true;
        try
        {
            for (var i = 0; i < CompressionLevels.Count; i++)
            {
                var old = CompressionLevels[i];
                CompressionLevels[i] = new CompressionLevelItem(old.Level, old.ResourceKey);
            }

            for (var i = 0; i < LzhCompressionMethods.Count; i++)
                LzhCompressionMethods[i] = new LzhCompressionMethodItem(LzhCompressionMethods[i].Method);

            // 選択状態を復元
            SelectedZipLevel = CompressionLevels.FirstOrDefault(l => l.Level == savedZipLevel);
            SelectedSevenZipLevel = CompressionLevels.FirstOrDefault(l => l.Level == savedSevenZipLevel);
            SelectedLzhMethod = LzhCompressionMethods.FirstOrDefault(m => m.Method == savedLzhMethod);
        }
        finally
        {
            _isLoading = wasLoading;
        }
    }

    /// <summary>
    /// ファイル関連付けの一覧（拡張子・表示名・関連付け状態）
    /// </summary>
    public ObservableCollection<FileAssociationItem> Associations { get; } = CreateAssociationItems();

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _sevenZipVersionText = string.Empty;

    [ObservableProperty]
    private string _copyrightText = string.Empty;

    [ObservableProperty]
    private string _licenseText = string.Empty;

    /// <summary>
    /// 更新チェック中かどうか（ボタン無効化バインド用）
    /// </summary>
    [ObservableProperty]
    private bool _isCheckingUpdate;

    /// <summary>
    /// スキップ中の更新タグ（"v1.0.166" 等）。空文字列はスキップなしを示す。
    /// バージョンタブの「スキップを取り消す」UI バインド用。Settings.IgnoreUpdateTag のミラー。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIgnoredUpdateTag))]
    [NotifyPropertyChangedFor(nameof(IgnoredUpdateTagDisplay))]
    private string _ignoredUpdateTag = string.Empty;

    /// <summary>「スキップ取り消し」UI 表示の可否（バインド用 derived プロパティ）。</summary>
    public bool HasIgnoredUpdateTag => !string.IsNullOrEmpty(IgnoredUpdateTag);

    /// <summary>「現在 vX.Y.Z をスキップ中」の表示文字列（ローカライズフォーマット適用済み）。</summary>
    public string IgnoredUpdateTagDisplay =>
        string.IsNullOrEmpty(IgnoredUpdateTag)
            ? string.Empty
            : App.Text("Settings.Version.SkippedVersion", IgnoredUpdateTag);

    /// <summary>
    /// テーマの選択肢（キー: 設定値、値: 表示名）
    /// </summary>
    private static readonly ThemeItem[] _themeOptions =
    [
        new("System", "Settings.Theme.System"),
        new("Dark", "Settings.Theme.Dark"),
        new("Light", "Settings.Theme.Light")
    ];
    public ThemeItem[] ThemeOptions => _themeOptions;

    private static readonly FileIconOption[] _fileIconOptions =
    [
        new(Settings.FileIconVariantClassic, "Settings.Association.IconClassic"),
        new(Settings.FileIconVariantFolder, "Settings.Association.IconFolder"),
        new(Settings.FileIconVariantCute, "Settings.Association.IconCute"),
        new(Settings.FileIconVariantIce, "Settings.Association.IconIce"),
        new(Settings.FileIconVariantIceCube, "Settings.Association.IconIceCube"),
        new(Settings.FileIconVariantLeather, "Settings.Association.IconLeather")
    ];
    public FileIconOption[] FileIconOptions => _fileIconOptions;

    private static readonly AppIconOption[] _appIconOptions =
    [
        new(Settings.AppIconVariantClassic, "Settings.AppIcon.Classic"),
        new(Settings.AppIconVariantCrystal, "Settings.AppIcon.Crystal"),
        new(Settings.AppIconVariantLegacy, "Settings.AppIcon.Legacy"),
        new(Settings.AppIconVariantPrism, "Settings.AppIcon.Prism")
    ];
    public AppIconOption[] AppIconOptions => _appIconOptions;

    private static readonly Dictionary<string, Avalonia.Media.Imaging.Bitmap?> _appIconPreviewCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 選択中のアプリアイコン。全般設定とバージョン画面の両方で使用する。
    /// </summary>
    public Avalonia.Media.Imaging.Bitmap? AppIconPreview
    {
        get
        {
            var variant = Settings.NormalizeAppIconVariant(SelectedAppIconVariant);
            if (_appIconPreviewCache.TryGetValue(variant, out var cached))
                return cached;

            Avalonia.Media.Imaging.Bitmap? bitmap = null;
            try
            {
                using var stream = Avalonia.Platform.AssetLoader.Open(
                    new Uri(AppIconManager.GetPreviewResourceUri(variant)));
                bitmap = new Avalonia.Media.Imaging.Bitmap(stream);
            }
            catch (Exception ex)
            {
                Logger.LogException("アプリアイコンのプレビュー読み込みに失敗しました", ex);
            }

            _appIconPreviewCache[variant] = bitmap;
            return bitmap;
        }
    }

    /// <summary>
    /// バリアント → プレビュー Bitmap のキャッシュ。
    /// 候補は 4 種で固定のためアプリ存続期間中保持し、選択切替のたびの
    /// LoadImage P/Invoke + ピクセル変換を 1 回限りにする。
    /// </summary>
    private static readonly Dictionary<string, Avalonia.Media.Imaging.Bitmap?> _fileIconPreviewCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 選択中のアイコンバリアントのプレビュー画像。
    /// 関連付け設定のドロップダウン右側に表示する。読み込み失敗時は null（Image は空表示）。
    /// </summary>
    public Avalonia.Media.Imaging.Bitmap? FileIconPreview
    {
        get
        {
            var variant = Settings.NormalizeFileIconVariant(SelectedFileIconVariant);
            if (_fileIconPreviewCache.TryGetValue(variant, out var cached))
                return cached;

            // 表示は 80px 論理サイズだが、高 DPI (150%/200%) でぼやけないよう 128px で取得する
            var bitmap = FileIconHelper.LoadIconFile(FileAssociation.ResolveFileIconPath(variant), size: 128);
            _fileIconPreviewCache[variant] = bitmap;
            return bitmap;
        }
    }

    /// <summary>
    /// ロケールの選択肢（キー: ロケールコード、表示名: ネイティブ言語名）
    /// </summary>
    public static readonly LocaleItem[] LocaleOptions = App.SupportedLocales
        .Select(l => new LocaleItem(l, App.LocaleDisplayNames.GetValueOrDefault(l, l)))
        .ToArray();

    /// <summary>
    /// 圧縮形式の選択肢（ComboBox ItemsSource）
    /// </summary>
    public ObservableCollection<string> CompressionFormats { get; } = new(Settings.SupportedCompressionFormats);

    /// <summary>
    /// 圧縮時に除外するファイル・フォルダ名の一覧
    /// </summary>
    public ObservableCollection<string> CompressionExcludedFilePatterns { get; } = [];

    // .lhaignore ファイルを外部エディタで編集した場合に UI に反映するための監視。
    // VM はアプリ全体で 1 インスタンスのため Dispose せず leak させる前提。
    private FileSystemWatcher? _lhaignoreWatcher;
    private System.Threading.Timer? _lhaignoreReloadDebounce;

    /// <summary>
    /// コンストラクタ
    /// </summary>
    /// <summary>
    /// アクティブな MainWindowViewModel インスタンス (シングルウィンドウアプリなので 1 つ)。
    /// ArchiveProcessor / App が「パスワード保存直前」「CLI/IPC 圧縮開始前」に
    /// <see cref="FlushPendingAutoSave"/> を呼んで 300ms デバウンス中の設定変更を確定させる
    /// (codex P2 #3384706123 / #3384706125)。UI スレッドからのみ参照すること。
    /// テストは VM を構築しないため null のまま (null 条件演算子で安全にスキップされる)。
    /// </summary>
    internal static MainWindowViewModel? Current { get; private set; }

    public MainWindowViewModel(
        Func<Task<string?>> pickExtractionFolder,
        Func<Task<string?>> pickCompressionFolder,
        Action<ProgressWindow> showProgressWindow)
    {
        Current = this;
        _settingsManager = SettingsManager.Instance;
        _pickExtractionFolder = pickExtractionFolder;
        _pickCompressionFolder = pickCompressionFolder;
        _showProgressWindow = showProgressWindow;
        _isLoading = true;
        LoadFromSettings();
        _appliedExtractToContextMenu = AddExtractToContextMenu;
        _appliedCompressToContextMenu = AddCompressToContextMenu;
        LoadAssociationStatus();
        SubscribeAssociationChanges();
        LoadVersionInfo();
        InitializeLhaignoreWatcher();

        // 更新チェックの進行状態を購読してアップデート確認ボタンの IsEnabled を駆動する。
        // 起動時自動チェックも反映されるため、auto check 中はボタンが押せない（並走実行を未然に防止）。
        // ※ MainWindowViewModel はアプリ全体で 1 インスタンスなので unsubscribe しなくてもリークしない。
        App.UpdateCheckStateChanged += OnAppUpdateCheckStateChanged;
        IsCheckingUpdate = App.IsUpdateCheckInProgress;

        // ArchiveProcessor (Remember 初回保存) で SettingsManager の
        // EncryptedCompressionPassword が外部更新されたとき、設定パネルの
        // 「設定済 / 未設定」と Clear ボタン enable 状態を即時更新する
        // (codex P2 #3382276703)。UI スレッドに必ず post する。
        // round 7 adversarial: 再構築シナリオでの duplicate handler 蓄積を防ぐため
        // -= してから += で idempotent に subscribe する。
        SavedPasswordExternallyChanged -= OnSavedPasswordExternallyChanged;
        SavedPasswordExternallyChanged += OnSavedPasswordExternallyChanged;

        // 初期選択状態を設定
        OnZipCompressionLevelChanged(ZipCompressionLevel);
        OnSevenZipCompressionLevelChanged(SevenZipCompressionLevel);
        OnLzhCompressionMethodChanged(LzhCompressionMethod);
        _isLoading = false;
    }

    /// <summary>
    /// .lhaignore ファイルが外部エディタで編集された場合に UI を再ロードするための watcher を起動する。
    /// テキストエディタは保存時に複数 Change イベントを発火しがちなので 250ms デバウンスする。
    /// </summary>
    private void InitializeLhaignoreWatcher()
    {
        try
        {
            var dir = Path.GetDirectoryName(LhaignoreFile.FilePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;

            _lhaignoreWatcher = new FileSystemWatcher(dir, Path.GetFileName(LhaignoreFile.FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                // EnableRaisingEvents は debounce タイマー生成とハンドラ登録の後で true にする
                // (先に有効化すると、登録前の変更イベント取りこぼしや未生成タイマー参照が起き得る)。
                // RTK レビュー #C2-004 対応: 既定 8KB だと %LocalAppData%\Lhamiel 直下の他ファイル
                // (settings.json AutoSave / Lhamiel_yyyyMMdd.log ローテーション / dumps/) の
                // 書込みイベントでバッファ溢れて InternalBufferOverflowException → .lhaignore 変更を
                // silent に取りこぼす経路がある。64KB に拡大して non-paged pool 消費は許容範囲に収める。
                InternalBufferSize = 64 * 1024,
            };
            // 変更イベントの debounce 先。ハンドラ (Changed/Error) が参照するため先に生成しておく。
            _lhaignoreReloadDebounce = new System.Threading.Timer(_ =>
            {
                Dispatcher.UIThread.Post(ReloadExcludedFilePatternsFromFile);
            }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _lhaignoreWatcher.Changed += OnLhaignoreChanged;
            _lhaignoreWatcher.Created += OnLhaignoreChanged;
            _lhaignoreWatcher.Renamed += OnLhaignoreChanged;
            // バッファ overflow など Watcher 内部エラーをサイレントに握り潰さずログに残す。
            // CodeRabbit 指摘対応 (#3305116091): InternalBufferOverflowException 等で
            // イベント取りこぼしが発生すると CompressionExcludedFilePatterns が stale になるため、
            // 再読み込み debounce を発火して resync を予約する（ログ出力のみだと UI が古いまま残る）。
            _lhaignoreWatcher.Error += (_, e) =>
            {
                try { Logger.LogException(".lhaignore 監視で内部エラー発生 (Watcher を再初期化推奨)", e.GetException()); }
                catch { /* Logger 未初期化のケース */ }
                // イベント取りこぼし時の再同期を debounce 経由でスケジュール
                try { _lhaignoreReloadDebounce?.Change(250, System.Threading.Timeout.Infinite); }
                catch { /* timer disposed */ }
            };
            // タイマーとハンドラが揃ってからイベント通知を開始する。
            _lhaignoreWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Logger.Log($".lhaignore 監視の初期化に失敗: {ex.Message}", LogLevel.Warning);
        }
    }

    private void OnLhaignoreChanged(object sender, FileSystemEventArgs e)
    {
        // 250ms デバウンス（エディタが保存中に複数イベントを撃つので）
        _lhaignoreReloadDebounce?.Change(250, System.Threading.Timeout.Infinite);
    }

    /// <summary>App._isCheckingUpdate 遷移を UI スレッドに marshal して IsCheckingUpdate に反映する。</summary>
    private void OnAppUpdateCheckStateChanged(bool inProgress)
    {
        Dispatcher.UIThread.Post(() => IsCheckingUpdate = inProgress);
    }

    /// <summary>
    /// VM 外で <see cref="Settings.EncryptedCompressionPassword"/> が変化したとき UI に反映する。
    /// 設定パネルの「設定済 / 未設定」表示と「Clear」ボタンの enable 状態を即時更新する
    /// (codex P2 #3382276703)。<see cref="HasSavedPassword"/> /
    /// <see cref="SavedPasswordStatusText"/> はどちらも <see cref="SettingsManager"/> を直読み
    /// する派生値なので、PropertyChanged を発火するだけで OK。
    /// </summary>
    /// <remarks>
    /// round 7 adversarial: Avalonia 未初期化のテスト環境 (Dispatcher.UIThread が
    /// null の状況) で <see cref="Dispatcher.UIThread"/> 参照が throw する可能性がある
    /// ので try-catch で防御する。プロダクション経路では起こらない。
    /// </remarks>
    private void OnSavedPasswordExternallyChanged()
    {
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                OnPropertyChanged(nameof(HasSavedPassword));
                OnPropertyChanged(nameof(SavedPasswordStatusText));
            });
        }
        catch
        {
            // Avalonia 未初期化 (テスト環境等) では UI 更新を諦める。
        }
    }

    /// <summary>
    /// 設定から View に読み込む
    /// </summary>
    public void LoadFromSettings()
    {
        var s = _settingsManager.Current;
        SelectedTheme = ThemeOptions.Any(t => t.Key == s.Theme) ? s.Theme : "System";
        ExtractionOutputDirectory = s.ExtractionOutputDirectory;
        CompressionOutputDirectory = s.CompressionOutputDirectory;
        var format = s.CompressionFormat;
        SelectedCompressionFormat = (!string.IsNullOrEmpty(format)
            ? Settings.SupportedCompressionFormats.FirstOrDefault(f => f.Equals(format, StringComparison.OrdinalIgnoreCase))
            : null) ?? "ZIP";
        SelectedFileIconVariant = Settings.NormalizeFileIconVariant(s.FileIconVariant);
        // 起動時の ComboBox 書き戻しで OnSelectedFileIconVariantChanged が誤発火しても
        // 関連付けを再適用しないよう、読み込んだバリアントを「適用済み」として記録する。
        _appliedFileIconVariant = Settings.NormalizeFileIconVariant(s.FileIconVariant);
        SelectedAppIconVariant = Settings.NormalizeAppIconVariant(s.AppIconVariant);
        _appliedAppIconVariant = Settings.NormalizeAppIconVariant(s.AppIconVariant);
        ExtractionOutputToSameDirectory = s.ExtractionOutputToSameDirectory;
        ExtractionOutputToDirectory = !s.ExtractionOutputToSameDirectory;
        CompressionOutputToSameDirectory = s.CompressionOutputToSameDirectory;
        CompressionOutputToDirectory = !s.CompressionOutputToSameDirectory;
        OpenExtractionOutputFolder = s.OpenExtractionOutputFolder;
        CreateArchiveNameFolder = s.CreateArchiveNameFolder;
        OpenCompressionOutputFolder = s.OpenCompressionOutputFolder;
        CompressMultipleAsOne = s.CompressMultipleAsOne;
        IncludeHiddenAndSystemEntries = s.IncludeHiddenAndSystemEntries;
        RespectNestedGitignore = s.RespectNestedGitignore;
        SourceIgnoreFileNamesText = string.Join(Environment.NewLine, s.SourceIgnoreFileNames);
        Check4UpdatesOnStartup = s.Check4UpdatesOnStartup;
        AddExtractToContextMenu = s.AddExtractToContextMenu;
        AddCompressToContextMenu = s.AddCompressToContextMenu;
        IgnoredUpdateTag = s.IgnoreUpdateTag ?? string.Empty;
        SelectedDirectoryStructureMode = (int)s.DirectoryStructureMode;
        SelectedLocale = string.IsNullOrEmpty(s.Locale) ? App.DetectDefaultLocale() : s.Locale;
        ZipCompressionLevel = s.ZipCompressionLevel;
        SevenZipCompressionLevel = s.SevenZipCompressionLevel;
        LzhCompressionMethod = s.LzhCompressionMethod;
        // パスワード保護: 永続値から復元。EncryptFileNames は毎回 true で初期化（decision #4）。
        IsPasswordProtectionEnabled = s.IsPasswordProtectionEnabled;
        PasswordMode = string.Equals(s.PasswordMode, "Remember", StringComparison.Ordinal)
            ? "Remember" : "PromptEachTime";
        EncryptFileNames = true;
        // 派生プロパティ通知（HasSavedPassword は SettingsManager 直読みのため AutoSave に反応しない手動 OnPropertyChanged）
        OnPropertyChanged(nameof(HasSavedPassword));
        OnPropertyChanged(nameof(SavedPasswordStatusText));
        // 除外パターンは settings.json ではなく .lhaignore から読み込む。
        ReloadExcludedFilePatternsFromFile();
    }

    partial void OnExtractionOutputToSameDirectoryChanged(bool value)
    {
        if (value) ExtractionOutputToDirectory = false;
        AutoSave();
    }

    partial void OnExtractionOutputToDirectoryChanged(bool value)
    {
        if (value) ExtractionOutputToSameDirectory = false;
        AutoSave();
    }

    partial void OnCompressionOutputToSameDirectoryChanged(bool value)
    {
        if (value) CompressionOutputToDirectory = false;
        AutoSave();
    }

    partial void OnCompressionOutputToDirectoryChanged(bool value)
    {
        if (value) CompressionOutputToSameDirectory = false;
        AutoSave();
    }

    [RelayCommand]
    private async Task BrowseExtractionAsync()
    {
        var path = await _pickExtractionFolder();
        if (!string.IsNullOrEmpty(path))
            ExtractionOutputDirectory = path;
    }

    [RelayCommand]
    private async Task BrowseCompressionAsync()
    {
        var path = await _pickCompressionFolder();
        if (!string.IsNullOrEmpty(path))
            CompressionOutputDirectory = path;
    }

    [RelayCommand]
    private void AddExcludedPattern()
    {
        var pattern = NewExcludedFilePattern.Trim();
        if (pattern.Length == 0)
            return;

        LhaignoreFile.AppendPattern(pattern);
        ReloadExcludedFilePatternsFromFile();
        SelectedExcludedFilePattern = CompressionExcludedFilePatterns
            .FirstOrDefault(p => string.Equals(p, pattern, StringComparison.OrdinalIgnoreCase));
        NewExcludedFilePattern = string.Empty;
    }

    [RelayCommand]
    private void RemoveExcludedPattern()
    {
        if (SelectedExcludedFilePattern is null)
            return;

        LhaignoreFile.RemovePattern(SelectedExcludedFilePattern);
        ReloadExcludedFilePatternsFromFile();
        SelectedExcludedFilePattern = null;
    }

    [RelayCommand]
    private void ResetExcludedPatterns()
    {
        LhaignoreFile.ResetToDefaults();
        ReloadExcludedFilePatternsFromFile();
    }


    /// <summary>
    /// .lhaignore ファイルを既定のテキストエディタで開く。
    /// 関連付けが無い場合は notepad.exe にフォールバックする。
    /// 編集後の変更は <see cref="_lhaignoreWatcher"/> がピックアップして UI を更新する。
    /// </summary>
    [RelayCommand]
    private async Task OpenExcludedPatternsFile()
    {
        try
        {
            // 開いた瞬間にファイルが存在することを保証する（初回起動でユーザーが先に押した場合の保険）
            LhaignoreFile.EnsureExists();
            var path = LhaignoreFile.FilePath;

            // Issue #54 対策: Process.Start(UseShellExecute=true) を UI スレッドから直接呼ぶと、
            // ShellExecuteEx の内部処理 (シェル拡張初期化・関連付け解決等) が UI スレッドを
            // blocking して操作不能に見える経路がある。Task.Run で別スレッドへ逃がす。
            await Task.Run(() =>
            {
                try
                {
                    using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch
                {
                    // .lhaignore に関連付けが無い環境では notepad で開く
                    // ⚠️ セキュリティ: "notepad.exe" 単独だと PATH 環境変数経由で悪意あるバイナリを掴むリスクがある
                    // (例: %LocalAppData%\Microsoft\WindowsApps はユーザー書込可で PATH に入っている)
                    // System32 のフルパス + ArgumentList で防御深度を確保する。
                    var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    var notepadPath = Path.Combine(systemDir, "notepad.exe");
                    var fallbackInfo = new ProcessStartInfo
                    {
                        FileName = notepadPath,
                        UseShellExecute = false,
                    };
                    fallbackInfo.ArgumentList.Add(path);
                    using var _ = Process.Start(fallbackInfo);
                }
            });
        }
        catch (Exception ex)
        {
            Logger.Log($".lhaignore のオープンに失敗: {ex.Message}", LogLevel.Warning);
        }
    }

    /// <summary>
    /// .lhaignore からパターンを読み直して ObservableCollection を更新する。
    /// </summary>
    /// <summary>
    /// .lhaignore からパターンを読み直して ObservableCollection を更新する。
    /// FileSystemWatcher 経由で UI スレッドから呼ばれるため、読込失敗で UI 例外にならないよう
    /// 一旦テンポラリに読んでから差し替える（失敗時は現在のリストを温存してログに残す）。
    /// </summary>
    internal void ReloadExcludedFilePatternsFromFile()
    {
        List<string> latest;
        try
        {
            latest = LhaignoreFile.ReadPatterns();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { Logger.Log($".lhaignore の再読込に失敗: {ex.Message}", LogLevel.Warning); }
            catch { /* Logger 未初期化のケース */ }
            return;
        }

        // Clear でバインド先の選択が外れるため、先に退避し、再読込後も残っていれば選択を維持する。
        var previousSelection = SelectedExcludedFilePattern;
        CompressionExcludedFilePatterns.Clear();
        foreach (var pattern in latest)
            CompressionExcludedFilePatterns.Add(pattern);
        SelectedExcludedFilePattern = RetainSelection(previousSelection, latest);
    }

    /// <summary>再読込後のリストに <paramref name="previous"/> が残っていればそれを、無ければ null を返す。</summary>
    internal static string? RetainSelection(string? previous, IReadOnlyCollection<string> latest)
        => previous is not null && latest.Contains(previous) ? previous : null;


    [RelayCommand]
    private void CreateIntegratedShortcut() => CreateShortcut(DesktopShortcutKind.Integrated);

    [RelayCommand]
    private void CreateExtractionShortcut() => CreateShortcut(DesktopShortcutKind.Extract);

    [RelayCommand]
    private void CreateCompressionShortcut() => CreateShortcut(DesktopShortcutKind.Compress);

    private void CreateShortcut(DesktopShortcutKind kind)
    {
        // アイコンの種類が既定値になり、利用者の選択と食い違うショートカットを作らない。
        if (RefuseExternalChangeWhenSettingsUnreadable())
            return;

        try
        {
            if (ShortcutCreator.CreateDesktopShortcut(kind, SelectedAppIconVariant))
                _ = MessageService.ShowSuccess(App.Text("Shortcut.Created"));
            else
                _ = MessageService.ShowError(App.Text("Shortcut.Failed"));
        }
        catch (Exception ex)
        {
            _ = MessageService.ShowException(App.Text("Shortcut.Error"), ex);
        }
    }

    [RelayCommand]
    private void SelectAllAssociations()
    {
        try
        {
            SetAllAssociations(true);
        }
        catch (Exception ex)
        {
            _ = MessageService.ShowException(App.Text("Error.SelectAll"), ex);
        }
    }

    [RelayCommand]
    private void DeselectAllAssociations()
    {
        try
        {
            SetAllAssociations(false);
        }
        catch (Exception ex)
        {
            _ = MessageService.ShowException(App.Text("Error.DeselectAll"), ex);
        }
    }

    /// <summary>
    /// ドロップされたパスを処理する（View から呼ぶ）
    /// </summary>
    public async Task ProcessDroppedPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        ProgressWindow? progressWindow = null;
        try
        {
            var validPaths = paths.Where(path => Directory.Exists(path) || File.Exists(path)).ToArray();
            if (validPaths.Length == 0) return;
            var isExtraction = ArchiveExtractor.AreAllSupportedArchives(validPaths);

            // 受付時に全 UI 設定を確定する。worker の起動待ちや別のドロップで
            // format / output / password / EncryptFileNames が差し替わらないようにする。
            FlushPendingAutoSave();
            var settings = _settingsManager.CreateSnapshot();
            if (!isExtraction)
            {
                await CompressionWorkerLauncher.RunAsync(validPaths, settings.CompressionFormat, settings, processAsBatch: true);
                return;
            }

            if (validPaths.Length == 1)
            {
                await CompressionWorkerLauncher.RunExtractionAsync(validPaths, settings);
                return;
            }

            // 複数書庫は独立 worker に分け、全体のキャンセルだけを共有する。
            progressWindow = new ProgressWindow(App.Text("Progress.Extracting"), settings.AppIconVariant)
            {
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            progressWindow.SetOperationTarget(validPaths, cancelAll: true);
            _showProgressWindow(progressWindow);
            await Task.Yield();
            var progress = new Progress<int>(completed =>
                progressWindow.UpdateProgress(completed * 100 / validPaths.Length));
            await CompressionWorkerLauncher.RunExtractionAsync(
                validPaths, settings, progressWindow.GetCancellationToken(), progress);
            progressWindow.CloseSafe();
        }
        catch (OperationCanceledException)
        {
            Logger.Log("処理がキャンセルされました");
            progressWindow?.SetCompleted(App.Text("Progress.Cancelled"));
            progressWindow?.CloseSafe();
        }
        catch (Exception ex)
        {
            Logger.LogException("ファイルの処理に失敗しました", ex);
            await MessageService.ShowAfterClosingAsync(
                progressWindow is null ? null : () => progressWindow.CloseSafeAsync(),
                () => MessageService.ShowException(App.Text("Error.ProcessFiles"), ex));
        }
    }

    /// <summary>
    /// ファイル関連付けの初期一覧を共通アーカイブ形式カタログから作成する。
    /// </summary>
    private static ObservableCollection<FileAssociationItem> CreateAssociationItems()
    {
        var list = new ObservableCollection<FileAssociationItem>();
        foreach (var (ext, desc) in ArchiveFormatConstants.SupportedArchiveFormats)
            list.Add(new FileAssociationItem { Extension = ext, Description = desc });
        return list;
    }

    private void LoadAssociationStatus()
    {
        try
        {
            var status = FileAssociation.GetCurrentAssociationStatus();
            foreach (var item in Associations)
                item.IsAssociated = status.GetValueOrDefault(item.Extension, false);
            Logger.Log("関連付け設定の読み込みが完了しました");
        }
        catch (Exception ex)
        {
            Logger.LogException("関連付け設定の読み込みでエラーが発生", ex);
            // 読めなかっただけで実際の関連付けは不明なので、表示だけを未選択にし、適用（解除）は起動しない。
            // 表示は実状態ではないため、次の操作では適用せず先に読み直す。
            _associationDisplayUnverified = true;
            _suppressAssociationApply = true;
            try
            {
                foreach (var item in Associations)
                    item.IsAssociated = false;
            }
            finally
            {
                _suppressAssociationApply = false;
            }
        }
    }

    private void SetAllAssociations(bool isChecked)
    {
        _suppressAssociationApply = true;
        foreach (var item in Associations)
            item.IsAssociated = isChecked;
        _suppressAssociationApply = false;
        ApplyAssociationSettings();
    }

    private bool _suppressAssociationApply;

    /// <summary>関連付けの表示が実際の登録状態から読み込めていない間は true。この間は適用せず、先に読み直す。</summary>
    private bool _associationDisplayUnverified;

    /// <summary>適用を拒否したあと、チェックボックスを実際の関連付け状態へ戻す（戻す操作自体は適用を起動しない）。</summary>
    private bool RestoreAssociationDisplayFromSystem()
    {
        _suppressAssociationApply = true;
        try
        {
            var status = FileAssociation.GetCurrentAssociationStatus();
            foreach (var item in Associations)
                item.IsAssociated = status.GetValueOrDefault(item.Extension, false);
            _associationDisplayUnverified = false;
            return true;
        }
        catch (Exception ex)
        {
            // 表示が実状態と一致している保証が無いので、次の適用の前に読み直させる。
            _associationDisplayUnverified = true;
            Logger.LogException("関連付けの表示を戻せませんでした", ex);
            return false;
        }
        finally
        {
            _suppressAssociationApply = false;
        }
    }

    /// <summary>
    /// 各関連付け項目の変更を購読し、チェックボックス操作時に即座に適用する
    /// </summary>
    private void SubscribeAssociationChanges()
    {
        foreach (var item in Associations)
        {
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(FileAssociationItem.IsAssociated) && !_isLoading && !_suppressAssociationApply)
                    ApplyAssociationSettings();
            };
        }
    }

    /// <summary>
    /// 表示（<see cref="FileAssociationItem.IsAssociated"/>）と実際の登録状態の差を、渡された操作で適用する。
    /// 1 件でも失敗したら true を返す（呼び出し側が表示を実状態へ戻して通知する）。
    /// </summary>
    internal static bool SyncAssociations(
        IEnumerable<FileAssociationItem> items,
        IReadOnlyDictionary<string, bool> currentStatus,
        bool refreshAssociatedIcons,
        Func<string, bool> associate,
        Func<string, bool> disassociate)
    {
        var anyFailed = false;
        foreach (var item in items)
        {
            var isCurrentlyAssociated = currentStatus.GetValueOrDefault(item.Extension, false);
            if (item.IsAssociated && (!isCurrentlyAssociated || refreshAssociatedIcons))
                anyFailed |= !RunAssociationOperation(associate, item.Extension, "設定");
            else if (!item.IsAssociated && isCurrentlyAssociated)
                anyFailed |= !RunAssociationOperation(disassociate, item.Extension, "解除");
        }

        return anyFailed;
    }

    private static bool RunAssociationOperation(Func<string, bool> operation, string extension, string label)
    {
        var succeeded = operation(extension);
        Logger.Log(
            $"関連付け{label}{(succeeded ? "成功" : "失敗")}: {extension}",
            succeeded ? LogLevel.Info : LogLevel.Warning);
        return succeeded;
    }

    /// <summary>関連付けを適用する。すべて適用できたら true、拒否・読み直しのみ・失敗なら false。</summary>
    private bool ApplyAssociationSettings(bool refreshAssociatedIcons = false)
    {
        // 設定を読めていないセッションでは、関連付けを書き換えず、画面の表示を実際の登録状態へ戻す。
        if (RefuseExternalChangeWhenSettingsUnreadable())
        {
            RestoreAssociationDisplayFromSystem();
            return false;
        }

        // 表示が実状態から読めていない間は、差分で既存の関連付けを解除しないよう、適用せず読み直しだけ行い、
        // 操作が適用されなかったことを 1 回通知する。
        if (_associationDisplayUnverified)
        {
            RestoreAssociationDisplayFromSystem();
            _ = MessageService.ShowError(App.Text("Error.ApplyAssociation"));
            return false;
        }

        try
        {
            Logger.Log("関連付け設定の適用を開始");
            var currentStatus = FileAssociation.GetCurrentAssociationStatus();
            var iconVariant = SelectedFileIconVariant;
            var anyFailed = SyncAssociations(
                Associations,
                currentStatus,
                refreshAssociatedIcons,
                extension => FileAssociation.AssociateFileType(extension, iconVariant),
                FileAssociation.DisassociateFileType);
            FileAssociation.NotifyExplorer();
            Logger.Log("関連付け設定の適用が完了しました");

            // 失敗した項目があれば、表示を実際の登録状態へ戻し、1 回だけ通知する。
            if (anyFailed)
            {
                RestoreAssociationDisplayFromSystem();
                _ = MessageService.ShowError(App.Text("Error.ApplyAssociation"));
            }

            return !anyFailed;
        }
        catch (Exception ex)
        {
            // 途中まで適用した可能性があるため、表示を実状態へ戻す（読めなければ未検証として次回に読み直す）。
            RestoreAssociationDisplayFromSystem();
            _ = MessageService.ShowException(App.Text("Error.ApplyAssociation"), ex);
            return false;
        }
    }

    private void LoadVersionInfo()
    {
        try
        {
            var assembly = typeof(MainWindowViewModel).Assembly;
            var rawVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";
            // ビルドメタデータ（'+' 以降）を除去して表示用バージョンを取得
            VersionText = rawVersion.Contains('+') ? rawVersion.Split('+')[0] : rawVersion;
            CopyrightText = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "Copyright © 2025-2026 ゆろち";

            // 7z.dll（7-Zip本家）のバージョンを取得
            var dllPath = Path.Combine(AppContext.BaseDirectory, "7z.dll");
            if (File.Exists(dllPath))
            {
                var fileVersion = FileVersionInfo.GetVersionInfo(dllPath);
                SevenZipVersionText = fileVersion.FileVersion ?? App.Text("Info.Unknown");
            }
            else
            {
                SevenZipVersionText = App.Text("Info.Unknown");
            }
            // LICENSEファイルを埋め込みリソースから読み込み
            using var stream = assembly.GetManifestResourceStream("Lhamiel.LICENSE");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                LicenseText = reader.ReadToEnd().TrimEnd();
                using var iconStream = assembly.GetManifestResourceStream("Lhamiel.FluentSystemIcons.LICENSE");
                if (iconStream is not null)
                {
                    using var iconReader = new StreamReader(iconStream);
                    LicenseText += "\n\nMicrosoft Fluent UI System Icons\n" + iconReader.ReadToEnd().Trim();
                }
            }
            else
            {
                LicenseText = App.Text("Info.LicenseLoadFailed");
            }
            Logger.Log($"バージョン情報を読み込みました: Version {VersionText}");
        }
        catch (Exception ex)
        {
            Logger.LogException("バージョン情報の読み込みでエラーが発生", ex);
            VersionText = App.Text("Info.Unknown");
            CopyrightText = "Copyright © 2024";
        }
    }

    /// <summary>
    /// 最新バージョンの確認コマンド。
    /// VelopackUpdateDialog.Avalonia の手動チェック経路を <see cref="App.Check4Update(bool)"/> 経由で起動する。
    /// 結果表示 (UpToDate / Available / Error / Checking) はダイアログ側で完結するため、
    /// ViewModel 側でテキスト更新は不要。<see cref="IsCheckingUpdate"/> は App.UpdateCheckStateChanged
    /// イベントで駆動されるため、起動時自動チェック中もボタンが無効化される（並走実行を未然に防止）。
    /// </summary>
    [RelayCommand]
    private Task CheckForUpdateAsync()
    {
        try
        {
            App.Check4Update(manually: true);
        }
        catch (Exception ex)
        {
            Logger.LogException("更新チェックコマンドでエラーが発生", ex);
            _ = MessageService.ShowError(App.Text("Update.Error"));
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 「このバージョンをスキップ」で保存された <see cref="Settings.IgnoreUpdateTag"/> を取り消すコマンド。
    /// バージョンタブの「取り消し」ボタンから呼ばれる。誤クリックの復旧導線。
    /// </summary>
    [RelayCommand]
    private void ClearIgnoredUpdateTag()
    {
        if (string.IsNullOrEmpty(IgnoredUpdateTag)) return;
        try
        {
            // 失敗時はメモリが変更前へ戻り、UI の表示（IgnoredUpdateTag）も変えない。
            _settingsManager.MutateAndSave(s => s.IgnoreUpdateTag = "");
            IgnoredUpdateTag = "";
            Logger.Log("IgnoreUpdateTag をユーザー操作によりクリアしました", LogLevel.Warning);
        }
        catch (Exception ex)
        {
            Logger.LogException("IgnoreUpdateTag のクリアに失敗", ex);
            _ = MessageService.ShowError(App.Text("Error.SaveSettingsFailed", ex.Message));
        }
    }

    /// <summary>
    /// Kagayoi Supportのお問い合わせフォームを開くコマンド
    /// </summary>
    [RelayCommand]
    private async Task OpenSupportAsync()
    {
        var window = await MessageService.GetActiveWindowAsync();
        if (window == null)
        {
            Logger.Log("お問い合わせ: 所有ウィンドウを特定できませんでした", LogLevel.Warning);
            return;
        }

        try
        {
            var dialog = new View.SupportDialog(SelectedLocale);
            await dialog.ShowDialog(window);
        }
        catch (Exception ex)
        {
            Logger.LogException("お問い合わせフォームを開けませんでした", ex);
        }
    }
}
