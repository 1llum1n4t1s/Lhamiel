using System.Runtime.Versioning;
namespace Lhamiel.Util;

internal enum DesktopShortcutKind
{
    Integrated,
    Extract,
    Compress,
}

/// <summary>
/// デスクトップにショートカットを作成するユーティリティクラス。
/// IShellLinkW を P/Invoke で呼び出すため、Native AOT でも動作する。
/// </summary>
[SupportedOSPlatform("windows")]
public static class ShortcutCreator
{
    /// <summary>従来どおり自動判定する統合ショートカットをデスクトップに作成する。</summary>
    /// <param name="appIconVariant">ショートカットに使うアプリアイコンのバリアント。</param>
    /// <returns>作成に成功した場合は true。</returns>
    [SupportedOSPlatform("windows")]
    public static bool CreateDesktopShortcut(string? appIconVariant = null) =>
        CreateDesktopShortcut(DesktopShortcutKind.Integrated, appIconVariant);

    /// <summary>
    /// デスクトップに用途別ショートカットを作成する。
    /// </summary>
    /// <param name="kind">統合／展開／圧縮のショートカット種別。</param>
    /// <param name="appIconVariant">ショートカットに使うアプリアイコンのバリアント。</param>
    /// <returns>作成に成功した場合はtrue、失敗した場合はfalse</returns>
    [SupportedOSPlatform("windows")]
    internal static bool CreateDesktopShortcut(DesktopShortcutKind kind, string? appIconVariant = null)
    {
        try
        {
            var desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (string.IsNullOrEmpty(desktopPath))
            {
                Logger.Log("デスクトップパスの取得に失敗しました");
                return false;
            }

            var exePath = AppPathResolver.ExecutablePath;
            if (string.IsNullOrEmpty(exePath))
            {
                Logger.Log("実行ファイルパスの取得に失敗しました");
                return false;
            }

            var definition = GetDesktopShortcutDefinition(kind);
            var shortcutPath = Path.Combine(desktopPath, definition.FileName);
            return CreateShortcut(
                exePath,
                shortcutPath,
                definition.Description,
                AppIconManager.ResolveIconPath(appIconVariant),
                definition.Arguments);
        }
        catch (Exception ex)
        {
            Logger.LogException("デスクトップショートカットの作成に失敗しました", ex);
            return false;
        }
    }

    /// <summary>
    /// 指定されたパスにショートカットを作成する
    /// </summary>
    /// <param name="targetPath">ショートカットのターゲットパス</param>
    /// <param name="shortcutPath">ショートカットファイルの保存パス</param>
    /// <param name="description">ショートカットの説明</param>
    /// <param name="iconPath">ショートカットに表示するアイコンファイル。null の場合は現在の設定から解決する。</param>
    /// <param name="arguments">リンク先へ固定で渡すコマンドライン引数。</param>
    /// <returns>作成に成功した場合はtrue、失敗した場合はfalse</returns>
    [SupportedOSPlatform("windows")]
    public static bool CreateShortcut(
        string targetPath,
        string shortcutPath,
        string description,
        string? iconPath = null,
        string? arguments = null)
    {
        try
        {
            if (!File.Exists(targetPath))
            {
                Logger.Log($"ターゲットファイルが存在しません: {targetPath}");
                return false;
            }

            var resolvedIconPath = iconPath ?? AppIconManager.ResolveIconPath();
            var ok = ShellLinkNative.CreateShortcut(
                targetPath,
                shortcutPath,
                description ?? "",
                resolvedIconPath,
                global::Lhamiel.Program.AppUserModelId,
                arguments);
            if (ok)
            {
                Logger.Log($"ショートカットを作成しました: {shortcutPath}");
            }
            else
            {
                Logger.Log("ショートカットファイルの作成に失敗しました");
            }
            return ok;
        }
        catch (Exception ex)
        {
            Logger.LogException($"ショートカットの作成に失敗しました: {shortcutPath}", ex);
            return false;
        }
    }

    /// <summary>
    /// Lhamiel の既存ショートカットが見つかった場所だけ、選択中のアイコンへ更新する。
    /// インストールされていない場所へ新しいショートカットは作成しない。
    /// </summary>
    /// <param name="variant">アイコンのバリアント。null の場合は現在の設定から解決する。</param>
    /// <param name="retry">書けなかったときに間隔を空けて試し直すか。最大 0.7 秒待つため、UI の表示や操作を止める経路では false にする。</param>
    /// <returns>ユーザー別の場所に、更新できなかったショートカットが残っていなければ true。</returns>
    [SupportedOSPlatform("windows")]
    internal static bool RefreshKnownApplicationShortcutIcons(string? variant = null, bool retry = true)
        => RefreshKnownApplicationShortcuts(variant, identityOnly: false, retry);

    internal static void RefreshKnownApplicationShortcutIdentity()
        => RefreshKnownApplicationShortcuts(null, identityOnly: true, retry: false);

    private static bool RefreshKnownApplicationShortcuts(string? variant, bool identityOnly, bool retry)
    {
        try
        {
            var iconPath = AppIconManager.ResolveIconPath(variant);
            if (!identityOnly && !File.Exists(iconPath))
            {
                Logger.Log("アイコンファイルが見つからないため、ショートカットのアイコンを更新できません", LogLevel.Warning);
                return false;
            }

            var shortcutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var commonShortcutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddKnownShortcuts(shortcutPaths, Environment.SpecialFolder.Desktop);
            AddKnownShortcuts(commonShortcutPaths, Environment.SpecialFolder.CommonDesktopDirectory);
            AddKnownShortcuts(shortcutPaths, Environment.SpecialFolder.Programs);
            AddKnownShortcuts(commonShortcutPaths, Environment.SpecialFolder.CommonPrograms);
            AddProductFolderShortcut(shortcutPaths, Environment.SpecialFolder.Programs);
            AddProductFolderShortcut(commonShortcutPaths, Environment.SpecialFolder.CommonPrograms);

            var applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(applicationData))
            {
                shortcutPaths.Add(Path.Combine(
                    applicationData,
                    "Microsoft",
                    "Internet Explorer",
                    "Quick Launch",
                    "User Pinned",
                    "TaskBar",
                    "Lhamiel.lnk"));
            }

            var updated = false;
            var completed = true;
            if (identityOnly)
            {
                foreach (var shortcutPath in shortcutPaths.Concat(commonShortcutPaths).Where(File.Exists))
                    updated |= MigrateShortcutIdentity(shortcutPath, AppPathResolver.ExecutablePath, Program.AppUserModelId);
            }
            else
            {
                var executablePath = AppPathResolver.ExecutablePath;
                var appId = Program.AppUserModelId;
                AddMatchingShortcuts(shortcutPaths,
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop), recurse: false, executablePath);
                AddMatchingShortcuts(shortcutPaths,
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs), recurse: true, executablePath);
                if (!string.IsNullOrEmpty(applicationData))
                    AddMatchingShortcuts(shortcutPaths,
                        Path.Combine(applicationData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned"),
                        recurse: true, executablePath);
                completed = RefreshShortcutIcons(
                    shortcutPaths, iconPath, executablePath, appId,
                    retry ? IconUpdateRetryDelaysMs : [], ref updated);
                _ = RefreshShortcutIcons(commonShortcutPaths, iconPath, executablePath, appId, [], ref updated);
            }

            if (updated)
                FileAssociation.NotifyExplorer();
            return completed;
        }
        catch (Exception ex)
        {
            Logger.LogException("既存ショートカットのアイコン更新に失敗しました", ex);
            return false;
        }
    }

    /// <summary>
    /// 更新の直後は Explorer やウイルス対策ソフトがショートカットを開いていて書けないことがあるため、
    /// 失敗したものだけ間隔を空けて試し直すときの待ち時間。
    /// </summary>
    private static readonly int[] IconUpdateRetryDelaysMs = [100, 200, 400];

    /// <summary>
    /// 対象の実行ファイルを指すショートカットのアイコンを更新する。失敗したものだけを <paramref name="retryDelaysMs"/> の回数まで試し直す。
    /// </summary>
    /// <returns>更新できなかったショートカットが残っていなければ true。</returns>
    internal static bool RefreshShortcutIcons(
        IEnumerable<string> shortcutPaths,
        string iconPath,
        string executablePath,
        string appId,
        IReadOnlyList<int> retryDelaysMs,
        ref bool updated,
        Action<int>? wait = null)
    {
        var remaining = shortcutPaths.ToList();
        for (var attempt = 0; ; attempt++)
        {
            var failed = new List<string>();
            foreach (var shortcutPath in remaining)
            {
                if (!TryRefreshShortcutIcon(shortcutPath, iconPath, executablePath, appId, ref updated))
                    failed.Add(shortcutPath);
            }

            if (failed.Count == 0)
                return true;
            if (attempt >= retryDelaysMs.Count)
            {
                foreach (var shortcutPath in failed)
                    Logger.Log($"ショートカットのアイコン更新に失敗しました: {shortcutPath}", LogLevel.Warning);
                return false;
            }

            remaining = failed;
            (wait ?? Thread.Sleep)(retryDelaysMs[attempt]);
        }
    }

    /// <returns>更新した、または更新の必要がなければ true。読み書きに失敗したら false。</returns>
    private static bool TryRefreshShortcutIcon(
        string shortcutPath, string iconPath, string executablePath, string appId, ref bool updated)
    {
        if (!File.Exists(shortcutPath))
            return true;
        if (!ShellLinkNative.TryGetTargetAndIcon(shortcutPath, out var target, out var currentIcon))
            return false;
        if (!IsSameExecutable(target, executablePath))
            return true;
        if (string.Equals(currentIcon, iconPath, StringComparison.OrdinalIgnoreCase)
            && ShellLinkNative.GetAppUserModelId(shortcutPath) == appId)
            return true;
        if (!ShellLinkNative.UpdateIconLocation(shortcutPath, iconPath, appId))
            return false;

        Logger.Log($"ショートカットのアイコンを更新しました: {shortcutPath}");
        updated = true;
        return true;
    }

    internal static (string FileName, string Description, string? Arguments) GetDesktopShortcutDefinition(
        DesktopShortcutKind kind)
    {
        return kind switch
        {
            DesktopShortcutKind.Integrated => ("Lhamiel.lnk", "Lhamiel - 圧縮・展開ツール", null),
            DesktopShortcutKind.Extract => ("Lhamiel展開.lnk", "Lhamiel - 展開", "--extract"),
            DesktopShortcutKind.Compress => ("Lhamiel圧縮.lnk", "Lhamiel - 圧縮", "--compress"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    /// <summary>現在の実行ファイルを指すリンクだけを移行し、既に同じ ID なら書き込まない。</summary>
    internal static bool MigrateShortcutIdentity(string shortcutPath, string executablePath, string appId)
    {
        if (!ShortcutTargetsExecutable(shortcutPath, executablePath)
            || ShellLinkNative.GetAppUserModelId(shortcutPath) == appId)
            return false;
        return ShellLinkNative.UpdateExistingShortcutAppUserModelId(shortcutPath, appId);
    }

    private static bool ShortcutTargetsExecutable(string shortcutPath, string executablePath)
        => IsSameExecutable(ShellLinkNative.GetTargetPath(shortcutPath), executablePath);

    private static bool IsSameExecutable(string? target, string executablePath)
    {
        if (string.IsNullOrEmpty(target))
            return false;

        var expanded = Environment.ExpandEnvironmentVariables(target);
        return Path.IsPathFullyQualified(expanded)
            && Path.GetFullPath(expanded).Equals(
                Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// フォルダー内の、対象の実行ファイルを指すショートカットを加える。
    /// 読めないものは Lhamiel の名前で始まるときだけ加え、無関係な壊れたリンクを更新の失敗に数えない。
    /// </summary>
    internal static void AddMatchingShortcuts(
        HashSet<string> shortcutPaths, string directory, bool recurse, string executablePath)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recurse,
            MaxRecursionDepth = 8,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        foreach (var path in Directory.EnumerateFiles(directory, "*.lnk", options))
        {
            var matches = ShellLinkNative.TryGetTargetAndIcon(path, out var target, out _)
                ? IsSameExecutable(target, executablePath)
                : Path.GetFileName(path).StartsWith("Lhamiel", StringComparison.OrdinalIgnoreCase);
            if (matches)
                shortcutPaths.Add(path);
        }
    }

    private static void AddProductFolderShortcut(HashSet<string> shortcutPaths, Environment.SpecialFolder folder)
    {
        var directory = Environment.GetFolderPath(folder);
        if (!string.IsNullOrEmpty(directory))
            shortcutPaths.Add(Path.Combine(directory, "Lhamiel", "Lhamiel.lnk"));
    }

    private static void AddKnownShortcuts(HashSet<string> shortcutPaths, Environment.SpecialFolder folder)
    {
        var directory = Environment.GetFolderPath(folder);
        if (string.IsNullOrEmpty(directory))
            return;

        foreach (var kind in Enum.GetValues<DesktopShortcutKind>())
            shortcutPaths.Add(Path.Combine(directory, GetDesktopShortcutDefinition(kind).FileName));
    }

}
