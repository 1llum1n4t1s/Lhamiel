using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

public sealed class AppIconVariantTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"Lhamiel-AppIcon-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(0, "Lhamiel.lnk", null)]
    [InlineData(1, "Lhamiel展開.lnk", "--extract")]
    [InlineData(2, "Lhamiel圧縮.lnk", "--compress")]
    public void DesktopShortcutDefinition_UsesExpectedNameAndArguments(
        int kind,
        string expectedFileName,
        string? expectedArguments)
    {
        var definition = ShortcutCreator.GetDesktopShortcutDefinition((DesktopShortcutKind)kind);

        Assert.Equal((expectedFileName, expectedArguments), (definition.FileName, definition.Arguments));
    }

    private static string SystemDirectory => Environment.GetFolderPath(Environment.SpecialFolder.System);

    private static string InitialIconPath => Path.Combine(SystemDirectory, "shell32.dll");

    private static string UpdatedIconPath => Path.Combine(SystemDirectory, "imageres.dll");

    private string ShortcutPath(string name)
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "シェルリンクは Windows 専用");
        Directory.CreateDirectory(_directory);
        return Path.Combine(_directory, name);
    }

    [Fact]
    public void ShellLinkNative_CreateShortcutWithIdentity_StoresAppUserModelIdAndArguments()
    {
        var shortcutPath = ShortcutPath("Lhamiel.lnk");

        var created = ShellLinkNative.CreateShortcut(
            Environment.ProcessPath!,
            shortcutPath,
            "Lhamiel icon test",
            InitialIconPath,
            Program.AppUserModelId,
            "--extract");

        Assert.True(created);
        Assert.Equal(Program.AppUserModelId, ShellLinkNative.GetAppUserModelId(shortcutPath));
        Assert.Equal("--extract", ShellLinkNative.GetArguments(shortcutPath));
    }

    [Fact]
    public void ShellLinkNative_UpdateIconLocation_KeepsAppUserModelId()
    {
        var shortcutPath = ShortcutPath("Lhamiel.lnk");
        Assert.True(ShellLinkNative.CreateShortcut(
            Environment.ProcessPath!, shortcutPath, "Lhamiel icon test", InitialIconPath,
            Program.AppUserModelId, "--extract"));

        var updated = ShellLinkNative.UpdateIconLocation(shortcutPath, UpdatedIconPath, Program.AppUserModelId);

        Assert.True(updated);
        Assert.Equal(Program.AppUserModelId, ShellLinkNative.GetAppUserModelId(shortcutPath));
    }

    [Fact]
    public void ShellLinkNative_UpdateIconLocation_AddsAppUserModelIdToLegacyShortcut()
    {
        var shortcutPath = ShortcutPath("Lhamiel-Legacy.lnk");
        Assert.True(ShellLinkNative.CreateShortcut(
            Environment.ProcessPath!, shortcutPath, "Lhamiel legacy test", InitialIconPath));
        Assert.Null(ShellLinkNative.GetAppUserModelId(shortcutPath));

        var updated = ShellLinkNative.UpdateIconLocation(shortcutPath, UpdatedIconPath, Program.AppUserModelId);

        Assert.True(updated);
        Assert.Equal(Program.AppUserModelId, ShellLinkNative.GetAppUserModelId(shortcutPath));
    }

    private string CreateLhamielShortcut(string name = "Lhamiel.lnk")
    {
        var shortcutPath = ShortcutPath(name);
        Assert.True(ShellLinkNative.CreateShortcut(
            Environment.ProcessPath!, shortcutPath, "Lhamiel icon test", InitialIconPath, Program.AppUserModelId));
        return shortcutPath;
    }

    private static bool Refresh(
        string shortcutPath, int[] delays, out bool updated, Action<int>? wait = null, string? executablePath = null)
    {
        updated = false;
        return ShortcutCreator.RefreshShortcutIcons(
            [shortcutPath], UpdatedIconPath, executablePath ?? Environment.ProcessPath!,
            Program.AppUserModelId, delays, ref updated, wait);
    }

    private static string? IconOf(string shortcutPath)
    {
        Assert.True(ShellLinkNative.TryGetTargetAndIcon(shortcutPath, out _, out var icon));
        return icon;
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public void RefreshShortcutIcons_LockReleasedDuringRetry_UpdatesIcon(FileShare share)
    {
        var shortcutPath = CreateLhamielShortcut();
        var waits = new List<int>();
        var handle = new FileStream(shortcutPath, FileMode.Open, FileAccess.Read, share);
        try
        {
            var completed = Refresh(shortcutPath, [1, 2, 3], out var updated, delay =>
            {
                waits.Add(delay);
                if (waits.Count == 2)
                    handle.Dispose();
            });

            Assert.True(completed);
            Assert.True(updated);
        }
        finally
        {
            handle.Dispose();
        }
        Assert.Equal([1, 2], waits);
        Assert.Equal(UpdatedIconPath, IconOf(shortcutPath), ignoreCase: true);
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public void RefreshShortcutIcons_LockHeld_ReturnsFalseAfterRetries(FileShare share)
    {
        var shortcutPath = CreateLhamielShortcut();
        var waits = 0;
        using (new FileStream(shortcutPath, FileMode.Open, FileAccess.Read, share))
        {
            Assert.False(Refresh(shortcutPath, [1, 2], out var updated, _ => waits++));
            Assert.False(updated);
        }

        Assert.Equal(2, waits);
        Assert.Equal(InitialIconPath, IconOf(shortcutPath), ignoreCase: true);
    }

    [Fact]
    public void RefreshShortcutIcons_AlreadyCurrent_DoesNotWrite()
    {
        var shortcutPath = CreateLhamielShortcut();
        Assert.True(Refresh(shortcutPath, [], out var first));
        Assert.True(first);

        using var handle = new FileStream(shortcutPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.True(Refresh(shortcutPath, [], out var second));
        Assert.False(second);
    }

    [Fact]
    public void RefreshShortcutIcons_OtherExecutableOrMissing_IsLeftAlone()
    {
        var shortcutPath = CreateLhamielShortcut();

        Assert.True(Refresh(shortcutPath, [], out var updated, executablePath: Path.Combine(_directory, "Other.exe")));
        Assert.True(Refresh(Path.Combine(_directory, "Missing.lnk"), [], out var missingUpdated));

        Assert.False(updated);
        Assert.False(missingUpdated);
        Assert.Equal(InitialIconPath, IconOf(shortcutPath), ignoreCase: true);
    }

    [Fact]
    public void AddMatchingShortcuts_FindsRenamedAndNestedLinksButSkipsUnrelated()
    {
        var renamed = CreateLhamielShortcut("圧縮ツール.lnk");
        Directory.CreateDirectory(Path.Combine(_directory, "TaskBar"));
        var pinned = CreateLhamielShortcut(Path.Combine("TaskBar", "Lhamiel展開.lnk"));
        Assert.True(ShellLinkNative.CreateShortcut(
            UpdatedIconPath, ShortcutPath("Other.lnk"), "other", InitialIconPath));
        var broken = ShortcutPath("Broken.lnk");
        File.WriteAllText(broken, "broken");
        var unreadable = CreateLhamielShortcut("Lhamiel - コピー.lnk");

        var top = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (new FileStream(unreadable, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ShortcutCreator.AddMatchingShortcuts(top, _directory, recurse: false, Environment.ProcessPath!);
            ShortcutCreator.AddMatchingShortcuts(all, _directory, recurse: true, Environment.ProcessPath!);
        }

        Assert.Equal(new[] { renamed, unreadable }.Order(), top.Order());
        Assert.Equal(new[] { renamed, unreadable, pinned }.Order(), all.Order());
    }

    [Fact]
    public void ShortcutCreator_CreateShortcut_StoresCurrentAppUserModelId()
    {
        var shortcutPath = ShortcutPath("Lhamiel-Creator.lnk");

        var created = ShortcutCreator.CreateShortcut(
            Environment.ProcessPath!, shortcutPath, "Lhamiel creator test", InitialIconPath);

        Assert.True(created);
        Assert.Equal(Program.AppUserModelId, ShellLinkNative.GetAppUserModelId(shortcutPath));
    }
}
