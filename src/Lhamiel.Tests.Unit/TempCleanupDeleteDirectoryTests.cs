using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="TempCleanup.DeleteDirectorySafely"/> のテスト。
/// 読み取り専用の要素も消し、ジャンクション（reparse point）は辿らずリンクだけを外して、リンク先を残す契約を確かめる。
/// ジャンクションの作成は子プロセス（mklink）を要するため、ジャンクションを使うテストは 2 件に絞っている。
/// </summary>
public sealed class TempCleanupDeleteDirectoryTests : IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("TempCleanupDelete");

    public void Dispose() => _temp.Dispose();

    private string Combine(params string[] parts) => Path.Combine([_temp.Path, .. parts]);

    private static void WriteFile(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void ATreeOfFilesAndDirectories_IsRemovedWholly()
    {
        var target = Combine("target");
        WriteFile(Path.Combine(target, "a.txt"));
        WriteFile(Path.Combine(target, "sub", "deeper", "b.txt"));
        Directory.CreateDirectory(Path.Combine(target, "empty"));

        TempCleanup.DeleteDirectorySafely(target);

        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void ReadOnlyFilesAndDirectories_AreRemoved()
    {
        var target = Combine("target");
        var readOnlyFile = Path.Combine(target, "ro.txt");
        var nested = Path.Combine(target, "sub", "ro2.txt");
        var readOnlyDirectory = Path.Combine(target, "rodir");
        var inReadOnlyDirectory = Path.Combine(readOnlyDirectory, "ro3.txt");
        WriteFile(readOnlyFile);
        WriteFile(nested);
        WriteFile(inReadOnlyDirectory);
        File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);
        File.SetAttributes(nested, FileAttributes.ReadOnly);
        File.SetAttributes(inReadOnlyDirectory, FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(target, "sub"), FileAttributes.Directory | FileAttributes.ReadOnly);
        File.SetAttributes(readOnlyDirectory, FileAttributes.Directory | FileAttributes.ReadOnly);

        TempCleanup.DeleteDirectorySafely(target);

        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void AReadOnlyRootDirectory_IsRemoved()
    {
        var target = Combine("target");
        WriteFile(Path.Combine(target, "a.txt"));
        File.SetAttributes(target, FileAttributes.Directory | FileAttributes.ReadOnly);

        TempCleanup.DeleteDirectorySafely(target);

        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void AJunctionInside_IsUnlinkedAndItsTargetIsLeftUntouched()
    {
        var target = Combine("target");
        var outsideFile = Combine("outside", "preserve.txt");
        WriteFile(Path.Combine(target, "a.txt"));
        WriteFile(outsideFile, "preserve");
        File.SetAttributes(outsideFile, FileAttributes.ReadOnly);
        DirectoryJunction.Create(Path.Combine(target, "link"), Combine("outside"));
        try
        {
            TempCleanup.DeleteDirectorySafely(target);

            Assert.False(Directory.Exists(target));
            Assert.Equal("preserve", File.ReadAllText(outsideFile));
            Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(outsideFile) & FileAttributes.ReadOnly);
        }
        finally
        {
            File.SetAttributes(outsideFile, FileAttributes.Normal);
        }
    }

    [Fact]
    public void AJunctionAsTheRoot_IsUnlinkedAndItsTargetIsKept()
    {
        var outsideFile = Combine("outside", "preserve.txt");
        WriteFile(outsideFile, "preserve");
        var link = Combine("link");
        DirectoryJunction.Create(link, Combine("outside"));

        TempCleanup.DeleteDirectorySafely(link);

        Assert.False(Directory.Exists(link));
        Assert.Equal("preserve", File.ReadAllText(outsideFile));
    }
}
