using System.Security.AccessControl;
using System.Security.Principal;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 圧縮スキャン（<see cref="ArchiveCompressor.ScanSourceFiles"/>）で列挙できなかったフォルダーの扱いを検証する。
/// <para>
/// 契約: 列挙に失敗したフォルダーは黙って 0 件扱いにせず、失敗件数を呼び出し元へ返して
/// アクセス不能スキップ数（パスワード保護時に利用者へ通知する値）に合算する。
/// また、ルート自体を列挙できなかった場合は IncludeRoot の「空フォルダーとしてルートを追加」を行わない。
/// 「全入力がアクセス不能なら空アーカイブを公開せずに失敗させる」ことは、この空のスキャン結果と
/// FileDeletionTimingTests.AllFilesDeleted_ThrowsInvalidOperation（空のリストなら中止）の組で覆う。
/// </para>
/// <para>
/// アクセス拒否は、テスト用フォルダーに現在ユーザーの「フォルダーの一覧表示」拒否 ACE を付けて再現する。
/// 後始末で必ず ACE を外してから削除する。
/// </para>
/// </summary>
public sealed class ArchiveCompressorScanFailureTests
{
    /// <summary>フォルダーの一覧表示を現在ユーザーに拒否する ACE。</summary>
    private static FileSystemAccessRule CreateDenyListRule() => new(
        WindowsIdentity.GetCurrent().User!,
        FileSystemRights.ListDirectory,
        InheritanceFlags.None,
        PropagationFlags.None,
        AccessControlType.Deny);

    /// <summary><paramref name="directory"/> の一覧表示を拒否した状態で <paramref name="body"/> を実行し、必ず元に戻す。</summary>
    private static async Task WithListDeniedAsync(string directory, Func<Task> body)
    {
        var info = new DirectoryInfo(directory);
        var rule = CreateDenyListRule();
        var security = info.GetAccessControl();
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        try
        {
            await body();
        }
        finally
        {
            var restore = info.GetAccessControl();
            restore.RemoveAccessRule(rule);
            info.SetAccessControl(restore);
        }
    }

    private static Task<List<(string fullPath, string relativePath)>> ScanAsync(
        string source, ArchiveCompressor.ScanFailureCounter failures) =>
        ArchiveCompressor.ScanSourceFiles(
            [source], GitignoreMatcher.Empty, TestContext.Current.CancellationToken,
            dirModeOverride: DirectoryStructureMode.IncludeRoot,
            scanFailures: failures);

    [Fact]
    public async Task ADeniedRootIsNotAddedAsAnEmptyFolder()
    {
        // 旧実装: IgnoreInaccessible=true で黙って 0 件になり、ルートが「空フォルダー」として
        // 追加されるため addedCount==0 ガードを通過して空フォルダーだけのアーカイブが公開され得た。
        using var temp = TestDirectory.Create("lhamiel_scanfail");
        var source = Path.Combine(temp.Path, "Denied");
        WriteFiles(source, "secret.txt");
        var failures = new ArchiveCompressor.ScanFailureCounter();
        List<(string fullPath, string relativePath)>? result = null;

        await WithListDeniedAsync(source, async () => result = await ScanAsync(source, failures));

        Assert.Empty(result!);
        Assert.Equal(1, failures.Count);
    }

    [Fact]
    public async Task ADeniedSubfolderIsCountedAndTheOtherFilesAreKept()
    {
        using var temp = TestDirectory.Create("lhamiel_scanfail");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "keep.txt", "denied/hidden-from-scan.txt");
        var failures = new ArchiveCompressor.ScanFailureCounter();
        List<(string fullPath, string relativePath)>? result = null;

        await WithListDeniedAsync(
            Path.Combine(source, "denied"), async () => result = await ScanAsync(source, failures));

        // 中身が不明なフォルダーを「空フォルダー」エントリとして出力しない。
        Assert.Equal(["Source/keep.txt"], RelativePaths(result!));
        // 列挙できなかったフォルダーは黙って捨てず、失敗として数える。
        Assert.Equal(1, failures.Count);
    }

    /// <summary>ルートは読めるが中身が列挙不能なサブフォルダーだけの場合も、ルートやサブフォルダーを「空フォルダー」として出力しない。</summary>
    [Fact]
    public async Task OnlyADeniedSubfolderIsNotAddedAsAnEmptyFolder()
    {
        using var temp = TestDirectory.Create("lhamiel_scanfail");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "denied/secret.txt");
        var failures = new ArchiveCompressor.ScanFailureCounter();
        List<(string fullPath, string relativePath)>? result = null;

        await WithListDeniedAsync(
            Path.Combine(source, "denied"), async () => result = await ScanAsync(source, failures));

        Assert.Empty(result!);
        Assert.Equal(1, failures.Count);
    }

    /// <summary>回帰防止（codex P2 #3384620482）: 列挙に成功した本当に空のフォルダーは、ルートを空フォルダーエントリとして追加する。</summary>
    [Fact]
    public async Task AnEmptyRootIsStillAddedAsAnEmptyFolder()
    {
        using var temp = TestDirectory.Create("lhamiel_scanfail");
        var source = Path.Combine(temp.Path, "Empty");
        Directory.CreateDirectory(source);
        var failures = new ArchiveCompressor.ScanFailureCounter();

        var result = await ScanAsync(source, failures);

        Assert.Equal(["Empty/"], RelativePaths(result));
        Assert.Equal(0, failures.Count);
    }

    /// <summary>一部成功の経路: 読めるファイルはアーカイブに入り、列挙できなかったフォルダーは戻り値のスキップ数（パスワード保護時に利用者へ通知する値）に合算される。</summary>
    [Fact]
    public async Task APartiallyDeniedSourceIsPublishedAndTheFailureIsCountedAsSkipped()
    {
        using var temp = TestDirectory.Create("lhamiel_scanfail");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "keep.txt", "denied/secret.txt");
        var output = Path.Combine(temp.Path, "out.zip");
        var skipped = -1;

        await WithListDeniedAsync(
            Path.Combine(source, "denied"),
            async () => skipped = await ArchiveCompressor.CompressFilesAsync(
                [source], output, Cube.FileSystem.SevenZip.Format.Zip,
                cancellationToken: TestContext.Current.CancellationToken,
                settingsOverride: IncludeRootSettings()));

        Assert.Equal(1, skipped);
        Assert.Equal(["Source/keep.txt"], ArchiveFileNames(output));
    }

    /// <summary>全入力がアクセス不能でスキャン結果が 0 件になった場合の通し: 空アーカイブを公開せず、全入力アクセス不能として失敗する。</summary>
    [Fact]
    public async Task AnEmptyScanResultFailsAsAllSourcesInaccessibleWithoutPublishingAnArchive()
    {
        using var temp = TestDirectory.Create("lhamiel_scanfail");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "secret.txt");
        var output = Path.Combine(temp.Path, "out.zip");
        List<(string fullPath, string relativePath)> emptyScan = [];

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ArchiveCompressor.CompressFilesAsync(
                [source], output, Cube.FileSystem.SevenZip.Format.Zip,
                resolvedFiles: emptyScan,
                cancellationToken: TestContext.Current.CancellationToken,
                settingsOverride: IncludeRootSettings()));

        Assert.Equal(App.Text("Error.AllSourcesInaccessible"), exception.Message);
        Assert.False(File.Exists(output));
    }
}
