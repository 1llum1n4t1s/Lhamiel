using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

public sealed class TaskbarIdentityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"Lhamiel-Identity-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    // ── Resolve ──

    [Fact]
    public void Resolve_ProcessAlreadyHasIdentity_UsesIt()
    {
        const string executable = @"C:\Apps\Lhamiel\current\Lhamiel.exe";
        string[] registered = [@"C:\Apps\Lhamiel\current"];

        Assert.Equal(TaskbarIdentity.PackagedAppId,
            TaskbarIdentity.Resolve(TaskbarIdentity.PackagedAppId, executable, registered));
    }

    [Fact]
    public void Resolve_RegisteredLocationWithoutProcessIdentity_UsesRegisteredIdentity()
    {
        const string executable = @"C:\Apps\Lhamiel\current\Lhamiel.exe";
        string[] registered = [@"C:\Apps\Lhamiel\current"];

        Assert.Equal(TaskbarIdentity.PackagedAppId, TaskbarIdentity.Resolve(null, executable, registered));
    }

    [Theory]
    [InlineData(@"C:\Apps\Lhamiel\current\Lhamiel.exe", @"c:\apps\lhamiel\current\", true)]
    [InlineData(@"C:\Dev\Lhamiel\Lhamiel.exe", @"C:\Apps\Lhamiel\current", false)]
    [InlineData(@"C:\Apps\Lhamiel\current2\Lhamiel.exe", @"C:\Apps\Lhamiel\current", false)]
    [InlineData(@"C:\Apps\Lhamiel\current\Other.exe", @"C:\Apps\Lhamiel\current", false)]
    public void Resolve_OnlyUsesRegistrationForSameExecutable(string executable, string directory, bool matches)
    {
        Assert.Equal(matches ? TaskbarIdentity.PackagedAppId : TaskbarIdentity.UnpackagedAppId,
            TaskbarIdentity.Resolve(null, executable, [directory]));
    }

    // ── ReadExternalDirectories（Windows に登録されたパッケージの外部配置先を読むネイティブ呼び出し。読み取りのみ） ──

    [Fact]
    public void ReadExternalDirectories_ReturnsFullyQualifiedDirectoriesThatResolveToPackagedIdentity()
    {
        var directories = TaskbarIdentity.ReadExternalDirectories();

        Assert.All(directories, directory => Assert.True(Path.IsPathFullyQualified(directory)));
        Assert.All(directories, directory => Assert.Equal(
            TaskbarIdentity.PackagedAppId,
            TaskbarIdentity.GetAppId(Path.Combine(directory, "Lhamiel.exe"))));
        TestContext.Current.TestOutputHelper!.WriteLine($"Windows から取得した外部配置先: {string.Join(", ", directories)}");
    }

    // ── ショートカットの識別子の移行（ShortcutCreator.MigrateShortcutIdentity） ──

    private string CreateShortcutWithUnpackagedIdentity(string executable)
    {
        Directory.CreateDirectory(_directory);
        var shortcut = Path.Combine(_directory, "Lhamiel.lnk");
        Assert.True(ShellLinkNative.CreateShortcut(executable, shortcut, "identity test", executable,
            TaskbarIdentity.UnpackagedAppId, "--compress"));
        return shortcut;
    }

    [Fact]
    public void MigrateShortcutIdentity_ForAnotherExecutable_DoesNotRewrite()
    {
        var executable = Environment.ProcessPath!;
        var shortcut = CreateShortcutWithUnpackagedIdentity(executable);

        var migrated = ShortcutCreator.MigrateShortcutIdentity(
            shortcut, Path.Combine(_directory, "Other.exe"), TaskbarIdentity.PackagedAppId);

        Assert.False(migrated);
        Assert.Equal(TaskbarIdentity.UnpackagedAppId, ShellLinkNative.GetAppUserModelId(shortcut));
    }

    [Fact]
    public void MigrateShortcutIdentity_ForSameExecutable_ChangesIdentityAndPreservesTargetAndArguments()
    {
        var executable = Environment.ProcessPath!;
        var shortcut = CreateShortcutWithUnpackagedIdentity(executable);

        var migrated = ShortcutCreator.MigrateShortcutIdentity(shortcut, executable, TaskbarIdentity.PackagedAppId);

        Assert.True(migrated);
        Assert.Equal(TaskbarIdentity.PackagedAppId, ShellLinkNative.GetAppUserModelId(shortcut));
        Assert.Equal(executable, ShellLinkNative.GetTargetPath(shortcut), ignoreCase: true);
        Assert.Equal("--compress", ShellLinkNative.GetArguments(shortcut));
    }

    [Fact]
    public void MigrateShortcutIdentity_WhenAlreadyMigrated_DoesNotRewriteAgain()
    {
        var executable = Environment.ProcessPath!;
        var shortcut = CreateShortcutWithUnpackagedIdentity(executable);
        Assert.True(ShortcutCreator.MigrateShortcutIdentity(shortcut, executable, TaskbarIdentity.PackagedAppId));
        var lastWrite = File.GetLastWriteTimeUtc(shortcut);

        var migrated = ShortcutCreator.MigrateShortcutIdentity(shortcut, executable, TaskbarIdentity.PackagedAppId);

        Assert.False(migrated);
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(shortcut));
    }
}
