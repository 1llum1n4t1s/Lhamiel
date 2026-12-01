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

    // ── ShortcutCreator.GetDesktopShortcutDefinition ──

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

    // ── Settings.SanitizeAfterLoad のアプリアイコン名の正規化 ──

    [Fact]
    public void SanitizeAfterLoad_UnknownAppIconVariant_FallsBackToClassic()
    {
        var settings = new Settings { AppIconVariant = "MetalBoxArrow" };

        settings.SanitizeAfterLoad();

        Assert.Equal(Settings.AppIconVariantClassic, settings.AppIconVariant);
    }

    [Theory]
    [InlineData("CRYSTAL", "Crystal")]
    [InlineData("legacy", "Legacy")]
    public void SanitizeAfterLoad_AppIconVariant_NormalizedToCanonicalCase(string input, string expected)
    {
        var settings = new Settings { AppIconVariant = input };

        settings.SanitizeAfterLoad();

        Assert.Equal(expected, settings.AppIconVariant);
    }

    // ── ショートカットのアイコン・AUMID（Windows のシェルリンクを一時フォルダーに作る） ──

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
