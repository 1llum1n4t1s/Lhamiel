using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using LzhArchiveErrorKind = Kagayoi.UnLhaRe.ArchiveErrorKind;
using LzhArchiveNativeException = Kagayoi.UnLhaRe.ArchiveNativeException;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveErrorHandler.AnalyzeError"/> と <see cref="ArchiveErrorHandler.AnalyzeLzhCreateError"/> の
/// 分類テスト（純粋関数）。結果は <see cref="Classification"/> に写して全体で比べる。
/// </summary>
public class ArchiveErrorHandlerTests
{
    private const string Archive = @"C:\data\sample.zip";
    private const string Output = @"C:\out";

    /// <summary><see cref="ArchiveErrorInfo"/> のうち分類の結果になる値だけを、値の等価性で比べられる形にしたもの。</summary>
    private sealed record Classification(
        ArchiveErrorType ErrorType,
        string Message,
        string Details,
        string RecommendedAction,
        bool IsRecoverable,
        string? ProblematicFilePath);

    private static Classification Classify(Exception ex)
        => Snapshot(ArchiveErrorHandler.AnalyzeError(ex, Archive, Output));

    private static Classification Snapshot(ArchiveErrorInfo info)
        => new(info.ErrorType, info.Message, info.Details, info.RecommendedAction, info.IsRecoverable, info.ProblematicFilePath);

    /// <summary>期待値を組み立てる。<paramref name="key"/> は ErrorHandler.* の文言キーの接頭辞。</summary>
    private static Classification Expect(
        ArchiveErrorType type, string key, string details, bool recoverable, string problematicFile = Archive)
        => new(type, App.Text($"ErrorHandler.{key}"), details, App.Text($"ErrorHandler.{key}Action"), recoverable, problematicFile);

    /// <summary>
    /// 破損分類の Details。存在しないアーカイブなのでファイル情報の取得は失敗し、
    /// 「アーカイブ」「エラーメッセージ」「ファイル情報の取得失敗」の 3 行になる。
    /// </summary>
    private static string CorruptedDetails(string exceptionMessage)
        => App.Text("ErrorHandler.ArchiveFile", Archive) + Environment.NewLine
           + App.Text("ErrorHandler.ErrorMessage", exceptionMessage) + Environment.NewLine
           + App.Text("ErrorHandler.FileInfoFailed") + Environment.NewLine;

    private static Classification ExpectCorrupted(string exceptionMessage)
        => Expect(ArchiveErrorType.CorruptedFile, "Corrupted", CorruptedDetails(exceptionMessage), recoverable: false);

    private static Classification ExpectEncrypted()
        => Expect(ArchiveErrorType.EncryptedOrWrongPassword, "EncryptedOrWrongPassword",
            App.Text("ErrorHandler.EncryptedOrWrongPasswordDetail", Archive), recoverable: true);

    private static Classification ExpectUnsupported()
        => Expect(ArchiveErrorType.UnsupportedFormat, "UnsupportedFormat",
            App.Text("ErrorHandler.UnsupportedFormatDetail", ".zip"), recoverable: false);

    private static Classification ExpectDiskFull()
        => Expect(ArchiveErrorType.InsufficientDiskSpace, "DiskFull",
            App.Text("ErrorHandler.DiskFullDetail", Output), recoverable: true);

    private static Classification ExpectDeviceDisconnected()
        => Expect(ArchiveErrorType.DeviceDisconnected, "DeviceDisconnected",
            App.Text("ErrorHandler.DeviceDisconnectedDetail", Output), recoverable: true);

    private static Classification ExpectFileInUse()
        => Expect(ArchiveErrorType.FileInUse, "FileInUse",
            App.Text("ErrorHandler.FileInUseDetail", Archive), recoverable: true);

    private static Classification ExpectIoError(string exceptionMessage)
        => Expect(ArchiveErrorType.Unknown, "IOError", exceptionMessage, recoverable: true);

    // === AnalyzeError: 型による分類 ===

    [Fact]
    public void AnalyzeError_FileNotFound()
    {
        var actual = Classify(new FileNotFoundException("missing"));

        Assert.Equal(
            Expect(ArchiveErrorType.FileNotFound, "FileNotFound",
                App.Text("ErrorHandler.FileNotFoundDetail", Archive), recoverable: false),
            actual);
    }

    [Fact]
    public void AnalyzeError_UnauthorizedAccess()
    {
        var actual = Classify(new UnauthorizedAccessException("denied"));

        Assert.Equal(
            Expect(ArchiveErrorType.AccessDenied, "AccessDenied",
                App.Text("ErrorHandler.AccessDeniedDetail", Archive), recoverable: true),
            actual);
    }

    [Fact]
    public void AnalyzeError_EncryptionException_IsEncryptedNotGenericIoError()
    {
        // EncryptionException は IOException を継承しているため、IOException ケースより先に
        // マッチしなければ本来の案内（「パスワードが必要」）ではなく「I/O エラー」になってしまう。
        var actual = Classify(new EncryptionException());

        Assert.Equal(ExpectEncrypted(), actual);
    }

    [Fact]
    public void AnalyzeError_KeepsTheOriginalException()
    {
        var ex = new EncryptionException();

        var info = ArchiveErrorHandler.AnalyzeError(ex, Archive, Output);

        Assert.Same(ex, info.OriginalException);
    }

    [Fact]
    public void AnalyzeError_NotSupported()
    {
        var actual = Classify(new NotSupportedException("nope"));

        Assert.Equal(ExpectUnsupported(), actual);
    }

    [Fact]
    public void AnalyzeError_AnUnlistedExceptionType_IsUnexpected()
    {
        var actual = Classify(new ArgumentOutOfRangeException(null, "index"));

        Assert.Equal(
            Expect(ArchiveErrorType.Unknown, "Unexpected", new ArgumentOutOfRangeException(null, "index").Message, recoverable: true),
            actual);
    }

    [Fact]
    public void AnalyzeError_OperationCanceled_IsNotMisclassifiedAsEncrypted()
    {
        // パスワード入力キャンセル経路は ArchiveExtractor で OperationCanceledException に
        // 変換され、上位 ArchiveProcessor の when (ex is not OperationCanceledException) で
        // AnalyzeError 経路から除外される。万一直接渡された場合も「パスワードが違います」
        // と誤分類されないことが重要。現状は default 分岐の「想定外」になる。
        var actual = Classify(new OperationCanceledException("user cancelled"));

        Assert.Equal(
            Expect(ArchiveErrorType.Unknown, "Unexpected", "user cancelled", recoverable: true),
            actual);
    }

    // === AnalyzeError: IOException（HResult → メッセージの順） ===

    [Theory]
    [InlineData(WindowsHResults.ErrorDiskFull, TestDisplayName = "ERROR_DISK_FULL")]
    [InlineData(WindowsHResults.ErrorHandleDiskFull, TestDisplayName = "ERROR_HANDLE_DISK_FULL")]
    public void AnalyzeError_IOException_DiskFullHResult(int hResult)
    {
        var actual = Classify(new IOException("write failed", hResult));

        Assert.Equal(ExpectDiskFull(), actual);
    }

    [Theory]
    [InlineData(WindowsHResults.ErrorSharingViolation, TestDisplayName = "ERROR_SHARING_VIOLATION")]
    [InlineData(WindowsHResults.ErrorLockViolation, TestDisplayName = "ERROR_LOCK_VIOLATION")]
    public void AnalyzeError_IOException_FileInUseHResult(int hResult)
    {
        var actual = Classify(new IOException("in use", hResult));

        Assert.Equal(ExpectFileInUse(), actual);
    }

    [Fact]
    public void AnalyzeError_IOException_DeviceDisconnectedHResult()
    {
        var actual = Classify(new IOException("gone", WindowsHResults.ErrorNotReady));

        Assert.Equal(ExpectDeviceDisconnected(), actual);
    }

    [Theory]
    [InlineData("The device is not ready.", TestDisplayName = "English: device is not ready")]
    [InlineData("The network name cannot be found.", TestDisplayName = "English: the network name")]
    [InlineData("デバイスの準備ができていません。", TestDisplayName = "Japanese: device not ready")]
    public void AnalyzeError_IOException_DeviceDisconnectedMessage(string message)
    {
        var actual = Classify(new IOException(message));

        Assert.Equal(ExpectDeviceDisconnected(), actual);
    }

    [Fact]
    public void AnalyzeError_IOException_Other_IsRecoverableIoError()
    {
        var actual = Classify(new IOException("something else"));

        Assert.Equal(ExpectIoError("something else"), actual);
    }

    // === AnalyzeError: InvalidOperationException（破損の判定: HResult → キーワード） ===

    [Theory]
    [InlineData("File is corrupted", TestDisplayName = "English: corrupt")]
    [InlineData("Data is damaged", TestDisplayName = "English: damaged")]
    [InlineData("Invalid archive format", TestDisplayName = "English: invalid")]
    [InlineData("CRC mismatch", TestDisplayName = "English: crc")]
    [InlineData("Checksum error", TestDisplayName = "English: checksum")]
    [InlineData("ファイルが破損しています", TestDisplayName = "Japanese: 破損")]
    [InlineData("アーカイブが壊れています", TestDisplayName = "Japanese: 壊れ")]
    [InlineData("無効なデータ形式です", TestDisplayName = "Japanese: 無効")]
    [InlineData("チェックサムが一致しません", TestDisplayName = "Japanese: チェックサム")]
    public void AnalyzeError_InvalidOperation_CorruptionKeyword(string message)
    {
        // 日本語は、日本語 OS で CLR が例外メッセージを翻訳したケースのフォールバック。
        var actual = Classify(new InvalidOperationException(message));

        Assert.Equal(ExpectCorrupted(message), actual);
    }

    [Fact]
    public void AnalyzeError_InvalidOperation_CorruptionHResultWithoutKeyword()
    {
        // メッセージに破損キーワードが無くても HResult で破損判定できる。
        var ex = new InvalidOperationException("Unknown error occurred.") { HResult = WindowsHResults.ErrorCrc };

        var actual = Classify(ex);

        Assert.Equal(ExpectCorrupted("Unknown error occurred."), actual);
    }

    [Fact]
    public void AnalyzeError_InvalidOperation_NeitherHResultNorKeyword()
    {
        var ex = new InvalidOperationException("Something went wrong.") { HResult = unchecked((int)0x80004005) }; // E_FAIL

        var actual = Classify(ex);

        Assert.Equal(
            Expect(ArchiveErrorType.Unknown, "InvalidOperation", "Something went wrong.", recoverable: true),
            actual);
    }

    // === AnalyzeError: SevenZipException（Code → 内部例外の順に細分類） ===

    [Fact]
    public void AnalyzeError_SevenZip_WrongPassword()
    {
        var actual = Classify(new SevenZipException(SevenZipCode.WrongPassword));

        Assert.Equal(ExpectEncrypted(), actual);
    }

    [Fact]
    public void AnalyzeError_SevenZip_UnsupportedMethod()
    {
        var actual = Classify(new SevenZipException(SevenZipCode.UnsupportedMethod));

        Assert.Equal(ExpectUnsupported(), actual);
    }

    [Theory]
    [InlineData(SevenZipCode.DataError)]
    [InlineData(SevenZipCode.CrcError)]
    [InlineData(SevenZipCode.IsNotArc)]
    [InlineData(SevenZipCode.HeadersError)]
    public void AnalyzeError_SevenZip_OtherCodesAreCorrupted(SevenZipCode code)
    {
        var ex = new SevenZipException(code);

        var actual = Classify(ex);

        Assert.Equal(ExpectCorrupted(ex.Message), actual);
    }

    [Fact]
    public void AnalyzeError_SevenZip_WrappedDiskFull_WinsOverCode()
    {
        var ex = new SevenZipException(SevenZipCode.DataError, new IOException("full", WindowsHResults.ErrorDiskFull));

        var actual = Classify(ex);

        Assert.Equal(ExpectDiskFull(), actual);
    }

    [Fact]
    public void AnalyzeError_SevenZip_WrappedDeviceDisconnected_WinsOverCode()
    {
        var ex = new SevenZipException(SevenZipCode.DataError, new IOException("gone", WindowsHResults.ErrorNotReady));

        var actual = Classify(ex);

        Assert.Equal(ExpectDeviceDisconnected(), actual);
    }

    [Fact]
    public void AnalyzeError_SevenZip_WrappedFileInUse_WinsOverCode()
    {
        var ex = new SevenZipException(SevenZipCode.DataError, new IOException("busy", WindowsHResults.ErrorSharingViolation));

        var actual = Classify(ex);

        Assert.Equal(ExpectFileInUse(), actual);
    }

    [Fact]
    public void AnalyzeError_SevenZip_WrappedUnclassifiedIo_FallsBackToCode()
    {
        var ex = new SevenZipException(SevenZipCode.WrongPassword, new IOException("other"));

        var actual = Classify(ex);

        Assert.Equal(ExpectEncrypted(), actual);
    }

    [Fact]
    public void AnalyzeError_SevenZip_WrappedSevenZip_IsNotUnwrapped()
    {
        // 自前の例外型 (SevenZip / Encryption) の内部例外は救済対象から除外する。
        var inner = new SevenZipException(SevenZipCode.WrongPassword) { HResult = WindowsHResults.ErrorDiskFull };
        var ex = new SevenZipException(SevenZipCode.UnsupportedMethod, inner);

        var actual = Classify(ex);

        Assert.Equal(ExpectUnsupported(), actual);
    }

    // === AnalyzeError: UnLhaRe（Kind による分類。LZH 系は cccc 基準以下のため既存の例のみ） ===

    [Theory]
    [InlineData(LzhArchiveErrorKind.Format)]
    [InlineData(LzhArchiveErrorKind.InvalidPath)]
    [InlineData(LzhArchiveErrorKind.Exists)]
    public void AnalyzeError_UnLhaReArchiveFailure_ReturnsCorruptedFileType(LzhArchiveErrorKind kind)
    {
        var ex = new LzhArchiveNativeException(-1, kind, "native archive failure");

        var info = ArchiveErrorHandler.AnalyzeError(ex, @"C:\broken.lzh", Output);

        Assert.Equal((ArchiveErrorType.CorruptedFile, false), (info.ErrorType, info.IsRecoverable));
    }

    [Fact]
    public void AnalyzeError_UnLhaReLimit_ReturnsResourceLimitType()
    {
        var ex = new LzhArchiveNativeException(-1, LzhArchiveErrorKind.Limit, "entry limit exceeded");

        var info = ArchiveErrorHandler.AnalyzeError(ex, @"C:\large.lzh", Output);

        Assert.Equal(
            new Classification(
                ArchiveErrorType.ResourceLimitExceeded,
                App.Text("ErrorHandler.ResourceLimit"),
                "entry limit exceeded",
                App.Text("ErrorHandler.ResourceLimitAction"),
                false,
                @"C:\large.lzh"),
            Snapshot(info));
    }

    [Fact]
    public void AnalyzeError_UnLhaReIo_IsIoErrorNotDiskFull()
    {
        var ex = new LzhArchiveNativeException(-1, LzhArchiveErrorKind.Io, "source disappeared");

        var info = ArchiveErrorHandler.AnalyzeError(ex, @"C:\input.lzh", Output);

        Assert.Equal(
            new Classification(
                ArchiveErrorType.Unknown,
                App.Text("ErrorHandler.IOError"),
                "source disappeared",
                App.Text("ErrorHandler.IOErrorAction"),
                true,
                @"C:\input.lzh"),
            Snapshot(info));
    }

    // === AnalyzeLzhCreateError ===

    [Theory]
    [InlineData(LzhArchiveErrorKind.Format)]
    [InlineData(LzhArchiveErrorKind.InvalidPath)]
    [InlineData(LzhArchiveErrorKind.Exists)]
    public void AnalyzeLzhCreateError_InputOrOutputFailure_IsNotReportedAsCorruptedArchive(LzhArchiveErrorKind kind)
    {
        var ex = new LzhArchiveNativeException(-1, kind, "create failed");

        var info = ArchiveErrorHandler.AnalyzeLzhCreateError(ex, @"C:\output.lzh");

        Assert.Equal(
            new Classification(
                ArchiveErrorType.Unknown,
                App.Text("ErrorHandler.InvalidOperation"),
                "create failed",
                App.Text("ErrorHandler.InvalidOperationAction"),
                false,
                @"C:\output.lzh"),
            Snapshot(info));
    }

    [Fact]
    public void AnalyzeLzhCreateError_UnLhaReLimit_UsesLocalizedClassification()
    {
        var ex = new LzhArchiveNativeException(-1, LzhArchiveErrorKind.Limit, "entry limit exceeded");

        var info = ArchiveErrorHandler.AnalyzeLzhCreateError(ex, @"C:\output.lzh");

        Assert.Equal(
            new Classification(
                ArchiveErrorType.ResourceLimitExceeded,
                App.Text("ErrorHandler.ResourceLimit"),
                "entry limit exceeded",
                App.Text("ErrorHandler.ResourceLimitAction"),
                false,
                @"C:\output.lzh"),
            Snapshot(info));
    }
}
