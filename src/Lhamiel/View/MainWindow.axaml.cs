using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Lhamiel.Util;
using Lhamiel.ViewModels;
namespace Lhamiel.View;

/// <summary>
/// MainWindow.xaml の相互作用ロジック（View のみ。ビジネスロジックは MainWindowViewModel）
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>閉じた後は true。閉じた窓は再表示できないため、呼び出し側は作り直す。</summary>
    internal bool IsClosed { get; private set; }

    /// <summary>
    /// MainWindow のコンストラクタ
    /// </summary>
    public MainWindow() : this(null)
    {
    }

    /// <summary>
    /// <paramref name="existingViewModel"/> があれば使い回す（ViewModel はアプリ全体で 1 つ）。
    /// </summary>
    internal MainWindow(MainWindowViewModel? existingViewModel)
    {
        try
        {
            InitializeComponent();
            InitDebugTapArea();
            Util.AcrylicFallbackHelper.Attach(this);
            Util.AppIconManager.Apply(this);
            var pickExtractionFolder = () => PickFolderAsync(App.Text("Settings.Output.BrowseExtraction"));
            var pickCompressionFolder = () => PickFolderAsync(App.Text("Settings.Output.BrowseCompression"));
            void ShowProgressWindow(ProgressWindow w)
            {
                w.Show();
                w.Activate();
            }
            var viewModel = existingViewModel
                ?? new MainWindowViewModel(pickExtractionFolder, pickCompressionFolder, ShowProgressWindow);
            existingViewModel?.AttachFolderPickers(pickExtractionFolder, pickCompressionFolder);
            DataContext = viewModel;
            InitDirModeRadioButtons(viewModel.SelectedDirectoryStructureMode);
            InitPasswordModeRadioButtons(viewModel.PasswordMode);
            void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(MainWindowViewModel.PasswordMode))
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(
                        () => InitPasswordModeRadioButtons(viewModel.PasswordMode));
                }
            }

            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            Closed += (_, _) =>
            {
                IsClosed = true;
                viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            };
        }
        catch (Exception ex)
        {
            _ = MessageService.ShowException(App.Text("Error.InitApp"), ex);
            throw;
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var topLevel = GetTopLevel(this);
        if (topLevel == null) return null;
        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        return folders.Count > 0 && folders[0].TryGetLocalPath() is { } path ? path : null;
    }

    /// <summary>
    /// ドラッグオーバー時：オーバーレイを表示
    /// </summary>
    private void DropZone_DragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            DropOverlay.IsVisible = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    /// <summary>
    /// ドラッグリーブ時：オーバーレイを非表示
    /// </summary>
    private void DropZone_DragLeave(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
    }

    /// <summary>
    /// ドロップ時：オーバーレイを非表示にしてパスを ViewModel に渡す
    /// </summary>
    private async void DropZone_Drop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;

        if (!e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.TryGetFiles() is not { } files)
            return;
        var filePaths = new List<string>();
        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { } path)
                filePaths.Add(path);
        }
        if (filePaths.Count > 0 && DataContext is MainWindowViewModel vm)
        {
            await vm.ProcessDroppedPathsAsync(filePaths);
        }
    }

    /// <summary>
    /// ディレクトリ構造モードのラジオボタンの初期状態をセット
    /// </summary>
    private void InitDirModeRadioButtons(int mode)
    {
        var radio = mode switch
        {
            0 => DirModeIncludeRoot,
            1 => DirModeExcludeRoot,
            2 => DirModeFlat,
            _ => DirModeIncludeRoot
        };
        radio.IsChecked = true;
    }

    /// <summary>
    /// ディレクトリ構造モードのラジオボタン変更時
    /// </summary>
    private void DirModeRadio_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, Tag: string tag } && DataContext is MainWindowViewModel vm)
        {
            if (int.TryParse(tag, out var mode))
                vm.SelectedDirectoryStructureMode = mode;
        }
    }

    /// <summary>
    /// パスワード入力モードのラジオボタンの初期状態をセット (Remember or PromptEachTime)。
    /// </summary>
    private void InitPasswordModeRadioButtons(string mode)
    {
        var radio = string.Equals(mode, "Remember", System.StringComparison.Ordinal)
            ? RememberPasswordRadio : PromptEachTimeRadio;
        radio.IsChecked = true;
    }

    /// <summary>
    /// パスワード入力モードのラジオボタン変更時。VM の PasswordMode を Tag 文字列で更新する。
    /// </summary>
    private void PasswordModeRadio_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, Tag: string tag } && DataContext is MainWindowViewModel vm)
        {
            if (tag is "PromptEachTime" or "Remember")
                vm.PasswordMode = tag;
        }
    }

    /// <summary>
    /// デバッグ用: 右下隅のトリプルクリックで CRDebugger を起動するエリアを初期化する。
    /// DEBUG ビルドでのみ有効。
    /// </summary>
    private void InitDebugTapArea()
    {
#if DEBUG
        var tapArea = DebugTapArea;
        tapArea.IsVisible = true;

        var clickCount = 0;
        var lastClickTime = DateTime.MinValue;
        const int tripleClickThresholdMs = 500;

        tapArea.PointerPressed += (_, e) =>
        {
            var now = DateTime.Now;
            if ((now - lastClickTime).TotalMilliseconds > tripleClickThresholdMs)
                clickCount = 0;

            clickCount++;
            lastClickTime = now;

            if (clickCount >= 3)
            {
                clickCount = 0;
                Util.DebugHelper.Toggle();
            }
        };
#endif
    }
}
