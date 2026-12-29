namespace Lhamiel.Util;

/// <summary>
/// Windows のシステムエラーコード (Win32 ERROR_*) を HResult 形式 (0x8007XXXX) に変換した定数集合。
/// <para>
/// OS ロケール非依存にエラーを分類するため、各ユーティリティ (ArchiveErrorHandler / LockedFileRetryPolicy /
/// MotwPropagator / DiskSpaceChecker 等) はこのクラスの定数を共有して使う。
/// 以前は <c>ArchiveErrorHandler</c> と <c>LockedFileRetryPolicy</c> に重複定義されていたが、
/// 新規エラー追加時の片側更新漏れを防ぐため一元化した (RTK レビュー #B2-002 対応)。
/// </para>
/// <para>
/// 値は <see href="https://learn.microsoft.com/en-us/windows/win32/debug/system-error-codes--0-499-">
/// Win32 System Error Codes</see> を <c>HRESULT_FROM_WIN32</c> 相当 (上位 16bit = 0x8007) で変換したもの。
/// </para>
/// </summary>
internal static class WindowsHResults
{
    internal const int ErrorFileNotFound = unchecked((int)0x80070002);
    internal const int ErrorPathNotFound = unchecked((int)0x80070003);

    internal const int ErrorDiskFull = unchecked((int)0x80070070);
    internal const int ErrorHandleDiskFull = unchecked((int)0x80070027);

    internal const int ErrorSharingViolation = unchecked((int)0x80070020);
    internal const int ErrorLockViolation = unchecked((int)0x80070021);

    internal const int ErrorFileExists = unchecked((int)0x80070050);
    internal const int ErrorAlreadyExists = unchecked((int)0x800700B7);

    internal const int ErrorFilenameExcedRange = unchecked((int)0x800700CE);

    internal const int ErrorCrc = unchecked((int)0x80070017);
    internal const int ErrorInvalidData = unchecked((int)0x8007000D);
    internal const int ErrorBadFormat = unchecked((int)0x8007000B);
    internal const int ErrorFileCorrupt = unchecked((int)0x80070570);
    internal const int ErrorDiskCorrupt = unchecked((int)0x80070571);

    internal const int ErrorDevNotExist = unchecked((int)0x80070037);
    internal const int ErrorNotReady = unchecked((int)0x80070015);
    internal const int ErrorBadNetpath = unchecked((int)0x80070035);
    internal const int ErrorNetworkBusy = unchecked((int)0x80070036);

    /// <summary>
    /// 外部デバイス切断 / ネットワーク不通系のエラーかどうか。
    /// USB SSD のスリープ、リムーバブルメディアの取り外し、NAS タイムアウト等。
    /// これらはアプリ側のリトライで復旧しないため、即時エラー化してユーザーに通知する。
    /// </summary>
    internal static bool IsDeviceDisconnected(int hResult) =>
        hResult is ErrorDevNotExist or ErrorNotReady or ErrorBadNetpath or ErrorNetworkBusy;

    /// <summary>
    /// 破損系エラーかどうか（CRC / 不正データ / 不正フォーマット / ファイル破損 / ディスク破損）。
    /// </summary>
    internal static bool IsCorrupted(int hResult) =>
        hResult is ErrorCrc or ErrorInvalidData or ErrorBadFormat
            or ErrorFileCorrupt or ErrorDiskCorrupt;
}
