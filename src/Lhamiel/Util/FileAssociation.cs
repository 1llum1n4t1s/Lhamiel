using Microsoft.Win32;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
namespace Lhamiel.Util;

/// <summary>
/// ファイル関連付け機能を提供するクラス
/// Windows 11対応：ユーザーレベルの設定を使用してファイル拡張子とアプリケーションの関連付けを管理
/// </summary>
[SupportedOSPlatform("windows")]
public class FileAssociation
{
    private const string ClassesRootPath = @"Software\Classes";
    private static readonly string[] SupportedTypes =
        [.. ArchiveFormatConstants.SupportedArchiveFormats.Select(static format => format.Extension)];

    private static string AppPath => AppPathResolver.ExecutablePath;

    /// <summary>
    /// アプリケーションのアイコンファイルパス
    /// アプリケーションと同じディレクトリに配置されたICOファイル
    /// </summary>
    private static readonly string IconPath = Path.Combine(AppContext.BaseDirectory, "app.ico");

    /// <summary>
    /// ファイル関連付けのアイコンファイルパス
    /// ファイルマネージャーで表示されるアイコン
    /// </summary>
    private static readonly string FileIconPath = Path.Combine(AppContext.BaseDirectory, "file.ico");
    private static readonly string FileFolderIconPath = Path.Combine(AppContext.BaseDirectory, "file_folder.ico");
    private static readonly string FileCuteIconPath = Path.Combine(AppContext.BaseDirectory, "file_cute.ico");
    private static readonly string FileIceIconPath = Path.Combine(AppContext.BaseDirectory, "file_ice.ico");
    private static readonly string FileIceCubeIconPath = Path.Combine(AppContext.BaseDirectory, "file_ice_cube.ico");
    private static readonly string FileLeatherIconPath = Path.Combine(AppContext.BaseDirectory, "file_leather.ico");

    /// <summary>
    /// アプリケーション名
    /// レジストリに登録されるアプリケーションの表示名
    /// </summary>
    private static readonly string AppName = "Lhamiel";

    internal static string GetPreferredFileIconFileName(string? variant) =>
        Settings.NormalizeFileIconVariant(variant) switch
        {
            Settings.FileIconVariantFolder => "file_folder.ico",
            Settings.FileIconVariantCute => "file_cute.ico",
            Settings.FileIconVariantIce => "file_ice.ico",
            Settings.FileIconVariantIceCube => "file_ice_cube.ico",
            Settings.FileIconVariantLeather => "file_leather.ico",
            _ => "file.ico"
        };

    internal static string ResolveFileIconPath(string? variant = null)
    {
        variant ??= SettingsManager.Instance.Current.FileIconVariant;
        var selectedPath = Path.Combine(
            AppContext.BaseDirectory,
            GetPreferredFileIconFileName(variant));

        if (File.Exists(selectedPath))
            return selectedPath;

        foreach (var fallbackPath in new[] { FileIconPath, FileFolderIconPath, FileCuteIconPath, FileIceIconPath, FileIceCubeIconPath, FileLeatherIconPath })
        {
            if (File.Exists(fallbackPath))
                return fallbackPath;
        }

        return IconPath;
    }

    /// <summary>
    /// エクスプローラーに変更を通知する（安全な方法）
    /// </summary>
    /// <summary>
    /// エクスプローラーに関連付け変更を一括通知する。
    /// 複数の拡張子を変更した後に一度だけ呼び出すこと。
    /// </summary>
    public static void NotifyExplorer()
    {
        try
        {
            NativeMethods.SHChangeNotify(NativeMethods.SHCNE_ASSOCCHANGED, NativeMethods.SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Logger.LogException("エクスプローラー通知でエラーが発生しました", ex);
        }
    }

    /// <summary>
    /// ファイル関連付けを設定する
    /// Windows 11対応：ユーザーレベルの設定を使用
    /// </summary>
    /// <param name="extension">関連付けるファイル拡張子（例: .zip）</param>
    /// <param name="fileIconVariant">登録するアイコンのバリアント名。null なら現在の設定値を使う</param>
    /// <returns>設定が成功した場合はtrue、そうでなければfalse</returns>
    [SupportedOSPlatform("windows")]
    public static bool AssociateFileType(string extension, string? fileIconVariant = null)
    {
        try
        {
            Logger.Log($"[関連付け設定] 開始: {extension}", LogLevel.Debug);

            if (!extension.StartsWith('.'))
            {
                extension = "." + extension;
            }

            var userKeyPath = $"Software\\Classes\\{extension}";
            Logger.Log($"[関連付け設定] レジストリキー作成: {userKeyPath}", LogLevel.Debug);
            using var userKey = Registry.CurrentUser.CreateSubKey(userKeyPath);
            var appId = $"Lhamiel{extension}";
            userKey?.SetValue("", appId);
            Logger.Log($"[関連付け設定] アプリケーション識別子: {appId}", LogLevel.Debug);

            var appKeyPath = $"Software\\Classes\\{appId}";
            using var appKey = Registry.CurrentUser.CreateSubKey(appKeyPath);
            appKey?.SetValue("FriendlyTypeName", $"{AppName} {extension.ToUpperInvariant()} ファイル");

            var shellKeyPath = $"Software\\Classes\\{appId}\\shell\\open\\command";
            using var shellKey = Registry.CurrentUser.CreateSubKey(shellKeyPath);
            var command = $"\"{AppPath}\" \"%1\"";
            shellKey?.SetValue("", command);
            Logger.Log($"[関連付け設定] シェルコマンド: {command}", LogLevel.Debug);

            var fileIconToUse = ResolveFileIconPath(fileIconVariant);
            if (File.Exists(fileIconToUse))
            {
                var iconKeyPath = $"Software\\Classes\\{appId}\\DefaultIcon";
                using var iconKey = Registry.CurrentUser.CreateSubKey(iconKeyPath);
                iconKey?.SetValue("", fileIconToUse);
                Logger.Log($"[関連付け設定] アイコン: {fileIconToUse}", LogLevel.Debug);
            }

            var typeKeyPath = $"Software\\Classes\\{appId}";
            using var typeKey = Registry.CurrentUser.CreateSubKey(typeKeyPath);
            typeKey?.SetValue("", $"{AppName} {extension.ToUpperInvariant()} ファイル");

            Logger.Log($"[関連付け設定] 完了: {extension}", LogLevel.Debug);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException($"[関連付け設定] エラー: {extension}", ex);
            return false;
        }
    }

    /// <summary>
    /// ファイル関連付けを解除する
    /// Windows 11対応：ユーザーレベルの設定を削除
    /// </summary>
    /// <param name="extension">解除するファイル拡張子（例: .zip）</param>
    /// <returns>解除が成功した場合はtrue、そうでなければfalse</returns>
    [SupportedOSPlatform("windows")]
    public static bool DisassociateFileType(string extension)
    {
        try
        {
            Logger.Log($"[関連付け解除] 開始: {extension}", LogLevel.Debug);
            DisassociateFileType(Registry.CurrentUser, ClassesRootPath, extension);

            Logger.Log($"[関連付け解除] 完了: {extension}", LogLevel.Debug);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException($"[関連付け解除] エラー: {extension}", ex);
            return false;
        }
    }

    /// <summary>
    /// Lhamiel がサポートする全拡張子の関連付けを解除する。
    /// アンインストール時に使用し、エクスプローラーへの変更通知は最後に一度だけ行う。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool DisassociateAllFileTypes()
    {
        try
        {
            Logger.Log("[関連付け一括解除] 開始", LogLevel.Debug);
            try
            {
                DisassociateFileTypes(Registry.CurrentUser, ClassesRootPath, SupportedTypes);
            }
            finally
            {
                NotifyExplorer();
            }
            Logger.Log("[関連付け一括解除] 完了", LogLevel.Debug);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException("[関連付け一括解除] エラー", ex);
            return false;
        }
    }

    internal static void DisassociateFileTypes(
        RegistryKey root,
        string classesRootPath,
        IEnumerable<string> extensions)
    {
        RunAllSteps(extensions.Select<string, Action>(
            extension => () => DisassociateFileType(root, classesRootPath, extension)));
    }

    /// <summary>解除処理は1件の失敗で残りをやめず、すべて試した後に失敗（複数なら <see cref="AggregateException"/>）を投げる。</summary>
    internal static void RunAllSteps(IEnumerable<Action> steps)
    {
        List<Exception> failures = [];
        foreach (var step in steps)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        if (failures.Count == 1)
            ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1)
            throw new AggregateException(failures);
    }

    internal static void DisassociateFileType(
        RegistryKey root,
        string classesRootPath,
        string extension)
    {
        if (!extension.StartsWith('.'))
            extension = "." + extension;

        var appId = $"Lhamiel{extension}";
        var extensionKeyPath = $@"{classesRootPath}\{extension}";

        RunAllSteps(
        [
            () =>
            {
                using var extensionKey = root.OpenSubKey(extensionKeyPath, writable: true);
                if (extensionKey is not null &&
                    string.Equals(extensionKey.GetValue("") as string, appId, StringComparison.OrdinalIgnoreCase))
                    extensionKey.DeleteValue("", throwOnMissingValue: false);
            },
            () => root.DeleteSubKeyTree($@"{classesRootPath}\{appId}", throwOnMissingSubKey: false),
        ]);
    }

    /// <summary>
    /// ファイル関連付けの状態を確認する
    /// Windows 11対応：ユーザーレベルの設定をチェック
    /// </summary>
    /// <param name="extension">チェックするファイル拡張子（例: .zip）</param>
    /// <returns>関連付けられている場合はtrue、そうでなければfalse</returns>
    [SupportedOSPlatform("windows")]
    public static bool IsFileTypeAssociated(string extension)
    {
        try
        {
            if (!extension.StartsWith('.'))
            {
                extension = "." + extension;
            }

            var userKeyPath = $"Software\\Classes\\{extension}";
            using var userKey = Registry.CurrentUser.OpenSubKey(userKeyPath);
            if (userKey != null)
            {
                var appId = userKey.GetValue("") as string;
                if (!string.IsNullOrEmpty(appId) && appId.StartsWith("Lhamiel", StringComparison.Ordinal))
                {
                    var shellKeyPath = $"Software\\Classes\\{appId}\\shell\\open\\command";
                    using var shellKey = Registry.CurrentUser.OpenSubKey(shellKeyPath);
                    if (shellKey != null)
                    {
                        var command = shellKey.GetValue("") as string;
                        var isAssociated = command?.Contains(AppPath) == true;
                        return isAssociated;
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            Logger.LogException($"ファイル関連付け状態の確認に失敗しました: {extension}", ex);
            return false;
        }
    }

    /// <summary>
    /// 現在の関連付け状態を取得する
    /// </summary>
    /// <returns>拡張子と関連付け状態の辞書</returns>
    [SupportedOSPlatform("windows")]
    public static Dictionary<string, bool> GetCurrentAssociationStatus()
    {
        var status = new Dictionary<string, bool>();

        foreach (var type in SupportedTypes)
        {
            status[type] = IsFileTypeAssociated(type);
        }

        return status;
    }

}
