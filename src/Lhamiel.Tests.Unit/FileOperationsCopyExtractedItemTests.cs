using System.Security;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <c>FileOperations.CopyExtractedItem</c> のテスト。一時展開先から出力先へ 1 エントリを写す契約を、実ファイルで確かめる。
/// </summary>
public sealed class FileOperationsCopyExtractedItemTests : IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("CopyExtracted");

    public void Dispose() => _temp.Dispose();

    private string Staged => Path.Combine(_temp.Path, "staged");

    private string Out => Path.Combine(_temp.Path, "out");

    private void Stage(string relativePath, string content)
    {
        var path = Path.Combine(Staged, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void PlaceInOutput(string relativePath, string content)
    {
        var path = Path.Combine(Out, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void AFileInANestedFolder_IsCopiedAndTheMissingFoldersAreCreated()
    {
        Stage(Path.Combine("dir", "a.txt"), "new");

        FileOperations.CopyExtractedItem(Staged, Out, "dir/a.txt", isDirectory: false);

        Assert.Equal("new", File.ReadAllText(Path.Combine(Out, "dir", "a.txt")));
    }

    [Fact]
    public void ADirectoryEntry_CreatesTheDirectory()
    {
        FileOperations.CopyExtractedItem(Staged, Out, "empty", isDirectory: true);

        Assert.True(Directory.Exists(Path.Combine(Out, "empty")));
    }

    [Fact]
    public void AnExistingFileWithoutOverwrite_Throws()
    {
        Stage("a.txt", "new");
        PlaceInOutput("a.txt", "old");

        Assert.Throws<IOException>(() => FileOperations.CopyExtractedItem(Staged, Out, "a.txt", isDirectory: false));
    }

    [Fact]
    public void AnExistingFileWithoutOverwrite_KeepsItsContent()
    {
        Stage("a.txt", "new");
        PlaceInOutput("a.txt", "old");

        Assert.Throws<IOException>(() => FileOperations.CopyExtractedItem(Staged, Out, "a.txt", isDirectory: false));

        Assert.Equal("old", File.ReadAllText(Path.Combine(Out, "a.txt")));
    }

    [Fact]
    public void AnExistingFileWithOverwrite_IsReplaced()
    {
        Stage("a.txt", "new");
        PlaceInOutput("a.txt", "old");

        FileOperations.CopyExtractedItem(Staged, Out, "a.txt", isDirectory: false, overwrite: true);

        Assert.Equal("new", File.ReadAllText(Path.Combine(Out, "a.txt")));
    }

    [Fact]
    public void ASourceThatWasNeverExtracted_Throws()
    {
        Directory.CreateDirectory(Staged);

        var error = Assert.Throws<FileNotFoundException>(
            () => FileOperations.CopyExtractedItem(Staged, Out, "missing.txt", isDirectory: false));

        Assert.Equal(Path.Combine(Staged, "missing.txt"), error.FileName);
    }

    [Fact]
    public void ANameThatEscapesTheFolders_ThrowsAndWritesNothingOutside()
    {
        Stage("a.txt", "new");
        Directory.CreateDirectory(Out);

        Assert.Throws<SecurityException>(
            () => FileOperations.CopyExtractedItem(Staged, Out, @"..\escaped.txt", isDirectory: false));

        Assert.False(File.Exists(Path.Combine(_temp.Path, "escaped.txt")));
    }
}
