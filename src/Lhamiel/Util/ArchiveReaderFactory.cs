using Cube;
using Cube.FileSystem.SevenZip;

namespace Lhamiel.Util;

/// <summary>
/// <see cref="ArchiveReader"/> を開く共通の入口。
/// パス版は先頭が MZ のファイルを必ず PE と判定するため、自己展開 EXE は内側の書庫形式を順に試して開く。
/// .tlz と .tz は拡張子から判定されず、署名も圧縮時の設定で変わるため、判定できなければ LZMA・LZW として開く。
/// 書庫を含まない EXE は、内部データ（セクション等）を取り出さず非対応として失敗させる。
/// 呼び出し側が <see cref="NativeArchiveGate"/> を保持していること（ここでは取得しない）。
/// </summary>
internal static class ArchiveReaderFactory
{
    private static readonly Format[] SelfExtractingFormats = [Format.SevenZip, Format.Rar5, Format.Rar, Format.Zip];

    /// <summary>固定のパスワード（無ければ null）で開く。</summary>
    /// <param name="archivePath">アーカイブのパス</param>
    /// <param name="password">パスワード</param>
    /// <param name="format">同じ操作の構造解析で決まった形式。null なら判定する</param>
    public static ArchiveReader Open(string archivePath, string? password, Format? format = null)
    {
        if (GetUndetectedFormat(archivePath) is { } undetected)
            return OpenAs(undetected, archivePath, new FixedPasswordQuery(password), new ArchiveOption());

        if (!IsExecutable(archivePath))
        {
            return password is null
                ? new ArchiveReader(archivePath)
                : new ArchiveReader(archivePath, password, new ArchiveOption());
        }

        return OpenExecutable(archivePath, new FixedPasswordQuery(password), new ArchiveOption(), format);
    }

    /// <summary>パスワードを問い合わせながら開く。</summary>
    public static ArchiveReader Open(string archivePath, IQuery<string> passwordQuery, ArchiveOption option, Format? format = null) =>
        IsExecutable(archivePath)
            ? OpenExecutable(archivePath, passwordQuery, option, format)
            : GetUndetectedFormat(archivePath) is { } undetected
                ? OpenAs(undetected, archivePath, passwordQuery, option)
                : new ArchiveReader(archivePath, passwordQuery, option);

    private static Format? GetUndetectedFormat(string archivePath)
    {
        Format? format = Path.GetExtension(archivePath).ToLowerInvariant() switch
        {
            ".tlz" => Format.Lzma,
            ".tz" => Format.Lzw,
            _ => null,
        };
        return format is not null && FormatFactory.From(archivePath) == Format.Unknown ? format : null;
    }

    private static ArchiveReader OpenAs(Format format, string archivePath, IQuery<string> passwordQuery, ArchiveOption option) =>
        new(format, new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read),
            passwordQuery, option, leaveOpen: false, sourceHint: archivePath);

    private static bool IsExecutable(string archivePath) =>
        string.Equals(
            Path.GetExtension(archivePath),
            ArchiveExtractor.SelfExtractingExecutableExtension,
            StringComparison.OrdinalIgnoreCase);

    private static ArchiveReader OpenExecutable(string archivePath, IQuery<string> passwordQuery, ArchiveOption option, Format? format)
    {
        var query = new RecordingPasswordQuery(passwordQuery);
        IEnumerable<Format> candidates = format is { } resolved ? [resolved] : SelfExtractingFormats;

        foreach (var candidate in candidates)
        {
            var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                return new ArchiveReader(candidate, stream, query, option, leaveOpen: false, sourceHint: archivePath);
            }
            catch (SevenZipException ex) when (query.Requested && ex.InnerException is null
                && ex.Code is SevenZipCode.IsNotArc or SevenZipCode.HeadersError or SevenZipCode.WrongPassword)
            {
                throw new SevenZipException(SevenZipCode.WrongPassword);
            }
            catch (SevenZipException ex) when (ex is { Code: SevenZipCode.IsNotArc, InnerException: null })
            {
            }
        }

        throw new SevenZipException(SevenZipCode.UnsupportedMethod);
    }

    private sealed class FixedPasswordQuery(string? password) : IQuery<string>
    {
        public void Request(QueryMessage<string, string> message)
        {
            message.Value = password ?? string.Empty;
            message.Cancel = false;
        }
    }

    private sealed class RecordingPasswordQuery(IQuery<string> inner) : IQuery<string>
    {
        public bool Requested { get; private set; }

        public void Request(QueryMessage<string, string> message)
        {
            Requested = true;
            inner.Request(message);
        }
    }
}
