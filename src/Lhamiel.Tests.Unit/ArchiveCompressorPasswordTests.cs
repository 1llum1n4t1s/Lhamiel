using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveCompressor.CompressFilesAsync"/> のパスワード保護経路（CreateArchiveWriter、cognitive 19）に対する統合テスト。
/// 実 7z.dll (1llum1n4t1s.Sevenzip) を経由し、成果物のバイト列・ヘッダの暗号化・例外を確かめる。
/// 判定: 残す（暗号化方式とヘッダ暗号化が 7z.dll に実際に届くことは、ネイティブ DLL を通した実アーカイブでしか証明できない）。
/// <see cref="NativeArchiveGate"/> で直列化されているため <c>[Collection("Sequential")]</c> を付与。
/// </summary>
[Collection("Sequential")]
public class ArchiveCompressorPasswordTests : IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("ArchiveCompressorPasswordTests");

    public void Dispose() => _temp.Dispose();

    private string CreateSourceFile()
    {
        var path = Path.Combine(_temp.Path, "secret.txt");
        File.WriteAllText(path, "Top secret content 0xDEADBEEF");
        return path;
    }

    private Task<int> CompressAsync(
        string archiveName, Format format, string password, bool encryptFileNames = true) =>
        ArchiveCompressor.CompressFilesAsync(
            [CreateSourceFile()], Path.Combine(_temp.Path, archiveName), format,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsOverride: IncludeRootSettings(),
            password: password, encryptFileNames: encryptFileNames);

    /// <summary>暗号化に対応しない形式（TAR・GZ・BZ2・XZ）は、パスワード指定を黙って無視せず、出力を作る前に拒否する。</summary>
    [Theory]
    [InlineData(Format.Tar, TestDisplayName = "tar")]
    [InlineData(Format.GZip, TestDisplayName = "gzip")]
    [InlineData(Format.BZip2, TestDisplayName = "bzip2")]
    [InlineData(Format.XZ, TestDisplayName = "xz")]
    public async Task AFormatWithoutEncryption(Format format)
    {
        var archive = Path.Combine(_temp.Path, "out.bin");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CompressAsync("out.bin", format, "any-password"));

        Assert.Equal(App.Text("Error.PasswordNotSupportedByFormat", format.ToString()), exception.Message);
        Assert.False(File.Exists(archive));
    }

    /// <summary>
    /// ライブラリソース監査で判明: CompressionOptionSetter.Invoke は ISetProperties.SetProperties の
    /// HRESULT を破棄するため、仮に "em" 値が 7z.dll に拒否されても例外にならず
    /// **サイレントに ZipCrypto へ落ちる**経路が存在する。ここでは生成物の bytes を直接
    /// パースして WinZip AE (compression method 99 + extra field 0x9901, strength=3) を検証し、
    /// ZipCrypto 落ちをビット単位で検出する (NuGet / 7z.dll 更新時の回帰検知)。
    /// </summary>
    [Fact]
    public async Task AZipWithAPasswordIsAes256NotZipCrypto()
    {
        await CompressAsync("aes-check.zip", Format.Zip, "mypassword");
        var bytes = await File.ReadAllBytesAsync(Path.Combine(_temp.Path, "aes-check.zip"), TestContext.Current.CancellationToken);

        // local file header: PK\x03\x04
        Assert.Equal([0x50, 0x4B, 0x03, 0x04], bytes[..4]);
        // general purpose bit flag bit0 = encrypted
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 6) & 0x0001);
        // compression method 99 = AE-x (AES)。ZipCrypto なら元 method (8=Deflate) のまま。
        Assert.Equal(99, BitConverter.ToUInt16(bytes, 8));
        // extra field 0x9901 (AE-x): vendorVersion(2) + vendorId(2,'AE') + strength(1) + actualMethod(2)。強度 3 = 256bit（1=128, 2=192）。
        Assert.Equal(3, ReadAesStrength(bytes));
    }

    /// <summary>ローカルヘッダの extra field から WinZip AE の強度を読む。見つからなければ -1。</summary>
    private static int ReadAesStrength(byte[] bytes)
    {
        var nameLength = BitConverter.ToUInt16(bytes, 26);
        var extraLength = BitConverter.ToUInt16(bytes, 28);
        var offset = 30 + nameLength;
        var end = offset + extraLength;
        while (offset + 4 <= end)
        {
            var id = BitConverter.ToUInt16(bytes, offset);
            var size = BitConverter.ToUInt16(bytes, offset + 2);
            if (id == 0x9901)
                return bytes[offset + 4 + 4];
            offset += 4 + size;
        }
        return -1;
    }

    /// <summary>
    /// he=on の実効検証: CustomParameters["he"]="on" が 7z.dll に届いていれば、
    /// パスワード無しの reader はヘッダ (ファイル名一覧) 自体を読めない。
    /// 「サイズ > 50」の存在チェックでは he 指定が無視されても検出できないため、reader レベルで検証する。
    /// </summary>
    [Fact]
    public async Task ASevenZipWithEncryptedFileNamesCannotBeListedWithoutThePassword()
    {
        await CompressAsync("he-on.7z", Format.SevenZip, "mypassword", encryptFileNames: true);

        Assert.ThrowsAny<Exception>(() =>
        {
            using var reader = new ArchiveReader(Path.Combine(_temp.Path, "he-on.7z"));
            _ = reader.Items.Count;
        });
    }

    [Fact]
    public async Task ASevenZipWithEncryptedFileNamesIsListedWithThePassword()
    {
        await CompressAsync("he-on.7z", Format.SevenZip, "mypassword", encryptFileNames: true);

        Assert.Equal(["secret.txt"], ArchiveFileNames(Path.Combine(_temp.Path, "he-on.7z"), "mypassword"));
    }

    /// <summary>he=on テストの対照: encryptFileNames=false なら本文のみ暗号化で、ファイル名はパスワード無しでも列挙できる（7z 仕様通り）。</summary>
    [Fact]
    public async Task ASevenZipWithoutEncryptedFileNamesIsListedWithoutThePassword()
    {
        await CompressAsync("he-off.7z", Format.SevenZip, "mypassword", encryptFileNames: false);

        Assert.Equal(["secret.txt"], ArchiveFileNames(Path.Combine(_temp.Path, "he-off.7z")));
    }

    /// <summary>
    /// 同梱 7-Zip 26.00 は ZIP 作成時に非 ASCII パスワードを E_INVALIDARG で拒否する (upstream regression、実機確認済み)。
    /// ネイティブの不透明な SevenZipException ではなく、CreateArchiveWriter の guard が具体的なメッセージで fail-fast する。
    /// </summary>
    [Fact]
    public async Task AZipWithANonAsciiPassword()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CompressAsync("cjk.zip", Format.Zip, "にほんごパスワード"));

        Assert.Equal(App.Text("Error.ZipPasswordAsciiOnly"), exception.Message);
        Assert.False(File.Exists(Path.Combine(_temp.Path, "cjk.zip")));
    }

    /// <summary>7z は非 ASCII パスワードで正常動作する（26.00 regression は ZIP 作成のみ）。同梱 7z.dll を更新して 7z 側にも波及した場合の sentinel。書けたが読めない、も検出する。</summary>
    [Fact]
    public async Task ASevenZipWithANonAsciiPassword()
    {
        await CompressAsync("cjk.7z", Format.SevenZip, "にほんごパスワード", encryptFileNames: true);

        Assert.Equal(["secret.txt"], ArchiveFileNames(Path.Combine(_temp.Path, "cjk.7z"), "にほんごパスワード"));
    }
}
