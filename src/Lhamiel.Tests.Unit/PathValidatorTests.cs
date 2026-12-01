using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// PathValidator のテスト。保護フォルダーの照合規則は IsAnyCandidateProtected に固定の集合を渡して確かめ、
/// IsProtectedDirectory / IsSystemCriticalDirectory は実行環境の特殊フォルダー（Desktop・Windows など）が
/// 保護対象として組み立てられていることを確かめる。
/// </summary>
public class PathValidatorTests
{
    private static HashSet<string> Set(params string[] paths) => new(paths, StringComparer.OrdinalIgnoreCase);

    // === IsAnyCandidateProtected（照合規則） ===

    [Fact]
    public void IsAnyCandidateProtected_ADriveRoot()
    {
        // 候補は末尾の区切りを除いた形（C:\ は "C:"）で渡される。
        Assert.True(PathValidator.IsAnyCandidateProtected(Set("C:"), Set(), matchSubdirectories: false));
    }

    [Fact]
    public void IsAnyCandidateProtected_AnExactMatch()
    {
        Assert.True(PathValidator.IsAnyCandidateProtected(
            Set(@"C:\Users\me\Desktop"), Set(@"C:\Users\me\Desktop"), matchSubdirectories: false));
    }

    [Fact]
    public void IsAnyCandidateProtected_AnExactMatchInADifferentCase()
    {
        Assert.True(PathValidator.IsAnyCandidateProtected(
            Set(@"c:\users\ME\desktop"), Set(@"C:\Users\me\Desktop"), matchSubdirectories: false));
    }

    [Fact]
    public void IsAnyCandidateProtected_AnUnrelatedFolder()
    {
        Assert.False(PathValidator.IsAnyCandidateProtected(
            Set(@"C:\Work\out"), Set(@"C:\Users\me\Desktop"), matchSubdirectories: true));
    }

    [Fact]
    public void IsAnyCandidateProtected_ASubfolderWhenSubfoldersAreAllowed()
    {
        Assert.False(PathValidator.IsAnyCandidateProtected(
            Set(@"C:\Users\me\Desktop\out"), Set(@"C:\Users\me\Desktop"), matchSubdirectories: false));
    }

    [Fact]
    public void IsAnyCandidateProtected_ASubfolderWhenSubfoldersAreBlocked()
    {
        Assert.True(PathValidator.IsAnyCandidateProtected(
            Set(@"C:\Windows\System32\drivers"), Set(@"C:\Windows"), matchSubdirectories: true));
    }

    [Fact]
    public void IsAnyCandidateProtected_ASiblingThatOnlySharesThePrefix()
    {
        // C:\Windows2 は C:\Windows の配下ではない。
        Assert.False(PathValidator.IsAnyCandidateProtected(
            Set(@"C:\Windows2"), Set(@"C:\Windows"), matchSubdirectories: true));
    }

    [Fact]
    public void IsAnyCandidateProtected_OnlyTheLinkTargetIsProtected()
    {
        // 字句上のパスは安全でも、ジャンクションの実体が保護対象なら保護する。
        Assert.True(PathValidator.IsAnyCandidateProtected(
            Set(@"C:\Work\link", @"C:\Windows"), Set(@"C:\Windows"), matchSubdirectories: true));
    }

    [Fact]
    public void IsAnyCandidateProtected_NoCandidates()
    {
        Assert.False(PathValidator.IsAnyCandidateProtected(Set(), Set(@"C:\Windows"), matchSubdirectories: true));
    }

    // === IsProtectedDirectory ===

    [Theory]
    [InlineData(null, TestDisplayName = "null")]
    [InlineData("   ", TestDisplayName = "whitespace")]
    public void IsProtectedDirectory_ABlankPath(string? path)
    {
        // null/空の場合は安全のために保護されているとみなす。
        Assert.True(PathValidator.IsProtectedDirectory(path!));
    }

    [Fact]
    public void IsProtectedDirectory_ADriveRoot()
    {
        Assert.True(PathValidator.IsProtectedDirectory(@"C:\"));
    }

    [Fact]
    public void IsProtectedDirectory_TheDesktop()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        Assert.SkipWhen(string.IsNullOrEmpty(desktop), "Desktop フォルダーが解決できない");

        Assert.True(PathValidator.IsProtectedDirectory(desktop));
    }

    [Fact]
    public void IsProtectedDirectory_TheUserProfile()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.SkipWhen(string.IsNullOrEmpty(profile), "UserProfile フォルダーが解決できない");

        Assert.True(PathValidator.IsProtectedDirectory(profile));
    }

    [Fact]
    public void IsProtectedDirectory_TheDesktopWithATrailingSeparator()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        Assert.SkipWhen(string.IsNullOrEmpty(desktop), "Desktop フォルダーが解決できない");

        Assert.True(PathValidator.IsProtectedDirectory(desktop + @"\"));
    }

    [Fact]
    public void IsProtectedDirectory_ASubfolderOfTemp()
    {
        Assert.False(PathValidator.IsProtectedDirectory(Path.Combine(Path.GetTempPath(), "test_subfolder_" + Guid.NewGuid())));
    }

    // === IsSystemCriticalDirectory ===

    [Theory]
    [InlineData(null, TestDisplayName = "null")]
    [InlineData("   ", TestDisplayName = "whitespace")]
    public void IsSystemCriticalDirectory_ABlankPath(string? path)
    {
        Assert.True(PathValidator.IsSystemCriticalDirectory(path!));
    }

    [Fact]
    public void IsSystemCriticalDirectory_ADriveRoot()
    {
        Assert.True(PathValidator.IsSystemCriticalDirectory(@"C:\"));
    }

    [Fact]
    public void IsSystemCriticalDirectory_TheWindowsFolder()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.SkipWhen(string.IsNullOrEmpty(windows), "Windows フォルダーが解決できない");

        Assert.True(PathValidator.IsSystemCriticalDirectory(windows));
    }

    [Fact]
    public void IsSystemCriticalDirectory_ProgramFiles()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.SkipWhen(string.IsNullOrEmpty(programFiles), "ProgramFiles フォルダーが解決できない");

        Assert.True(PathValidator.IsSystemCriticalDirectory(programFiles));
    }

    [Fact]
    public void IsSystemCriticalDirectory_TheUserProfileRoot()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.SkipWhen(string.IsNullOrEmpty(profile), "UserProfile フォルダーが解決できない");

        Assert.True(PathValidator.IsSystemCriticalDirectory(profile));
    }

    [Fact]
    public void IsSystemCriticalDirectory_ASubfolderOfSystem32()
    {
        // 回帰防止: Windows/System32/drivers 等のサブフォルダーも保護対象であること。
        // 旧実装は完全一致のみで、settings.json 改竄経由で `C:\Windows\System32\drivers` を出力先に設定できた。
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.SkipWhen(string.IsNullOrEmpty(windows), "Windows フォルダーが解決できない");

        Assert.True(PathValidator.IsSystemCriticalDirectory(Path.Combine(windows, "System32", "drivers")));
    }

    [Fact]
    public void IsSystemCriticalDirectory_ASubfolderOfTemp()
    {
        Assert.False(PathValidator.IsSystemCriticalDirectory(Path.Combine(Path.GetTempPath(), "MyExtraction")));
    }
}
