using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// スキャン→Add()→Save() の間にファイルが削除された場合の動作を検証する。
/// 一時コピー廃止後の仕様: 削除されたファイルはスキップし、残りのファイルで圧縮を続行する。
/// 判定: 残す（解決済みリストの消えたファイルを writer.Add の前に飛ばし、全件消えたら空アーカイブを作らず中止する流れは、実 7z.dll の writer を通した成果物でしか証明できない）。
/// </summary>
[Collection("Sequential")]
public class FileDeletionTimingTests
{
    /// <summary>@adversarial @category state @severity high。スキャン後にファイルが削除された場合、スキップして圧縮が成功する。</summary>
    [Fact]
    public async Task DeletedBeforeAdd_SkippedAndArchiveCreated()
    {
        using var temp = TestDirectory.Create("DeleteTimingTest");
        var remaining = Path.Combine(temp.Path, "remaining.txt");
        var deleted = Path.Combine(temp.Path, "deleted.txt");
        File.WriteAllText(remaining, "残るファイル");
        File.WriteAllText(deleted, "消えるファイル");
        var archivePath = Path.Combine(temp.Path, "out.zip");
        List<(string fullPath, string relativePath)> resolvedFiles =
        [
            (remaining, "remaining.txt"),
            (deleted, "deleted.txt"),
        ];
        File.Delete(deleted); // スキャン後にファイルを削除

        await ArchiveCompressor.CompressFilesAsync(
            [temp.Path], archivePath, Format.Zip,
            resolvedFiles: resolvedFiles, settingsOverride: IncludeRootSettings());

        Assert.Equal(["remaining.txt"], ArchiveFileNames(archivePath));
    }

    /// <summary>
    /// @adversarial @category state @severity high。全ファイルが削除された場合、空のアーカイブを作らずに InvalidOperationException で中止する。
    /// v1.0.181+: 空アーカイブの誤生成を防ぐため、addedCount==0 で例外を投げる仕様。
    /// </summary>
    [Fact]
    public async Task AllFilesDeleted_ThrowsInvalidOperation()
    {
        using var temp = TestDirectory.Create("DeleteTimingTest");
        var file = Path.Combine(temp.Path, "only.txt");
        File.WriteAllText(file, "唯一のファイル");
        var archivePath = Path.Combine(temp.Path, "out.zip");
        List<(string fullPath, string relativePath)> resolvedFiles = [(file, "only.txt")];
        File.Delete(file);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ArchiveCompressor.CompressFilesAsync(
                [temp.Path], archivePath, Format.Zip,
                resolvedFiles: resolvedFiles, settingsOverride: IncludeRootSettings()));

        Assert.Equal(App.Text("Error.AllSourcesInaccessible"), exception.Message);
        Assert.False(File.Exists(archivePath));
    }
}
