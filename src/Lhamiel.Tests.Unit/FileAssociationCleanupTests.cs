using System.Runtime.Versioning;
using Lhamiel.Util;
using Microsoft.Win32;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// アンインストール時のファイル関連付け解除テスト。
/// レジストリは HKCU 配下の GUID で一意化したテスト用の根にだけ書き、実際の Software\Classes には触れない。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FileAssociationCleanupTests : IDisposable
{
    private readonly string _testRootPath = $@"Software\Lhamiel.Tests\FileAssociation\{Guid.NewGuid():N}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_testRootPath, throwOnMissingSubKey: false);
    }

    private static bool KeyExists(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key != null;
    }

    [Fact]
    public void DisassociateFileType_RemovesLhamielDefaultAndPreservesSharedExtensionData()
    {
        var extensionPath = $@"{_testRootPath}\.zip";
        using (var extensionKey = Registry.CurrentUser.CreateSubKey(extensionPath))
        {
            extensionKey.SetValue("", "Lhamiel.zip");
            extensionKey.SetValue("Content Type", "application/zip");
            extensionKey.CreateSubKey("OpenWithProgids").Dispose();
        }
        Registry.CurrentUser.CreateSubKey($@"{_testRootPath}\Lhamiel.zip\shell\open\command").Dispose();

        FileAssociation.DisassociateFileType(Registry.CurrentUser, _testRootPath, "zip");

        using var remainingExtensionKey = Registry.CurrentUser.OpenSubKey(extensionPath);
        Assert.NotNull(remainingExtensionKey);
        Assert.Null(remainingExtensionKey!.GetValue(""));
        Assert.Equal("application/zip", remainingExtensionKey.GetValue("Content Type"));
        Assert.Contains("OpenWithProgids", remainingExtensionKey.GetSubKeyNames());
        Assert.False(KeyExists($@"{_testRootPath}\Lhamiel.zip"));
    }

    [Theory]
    [InlineData(1, TestDisplayName = "one failure")]
    [InlineData(2, TestDisplayName = "two failures")]
    public void DisassociateFileTypes_ContinuesPastFailuresAndThenThrows(int failureCount)
    {
        Registry.CurrentUser.CreateSubKey($@"{_testRootPath}\Lhamiel.zip").Dispose();
        var invalid = Enumerable.Repeat(new string('x', 250), failureCount);

        var exception = Record.Exception(() => FileAssociation.DisassociateFileTypes(
            Registry.CurrentUser, _testRootPath, [.. invalid, ".zip"]));

        Assert.False(KeyExists($@"{_testRootPath}\Lhamiel.zip"));
        Assert.IsType(failureCount == 1 ? typeof(ArgumentException) : typeof(AggregateException), exception);
    }

    [Fact]
    public void DisassociateFileType_PreservesAnotherApplicationsDefault()
    {
        var extensionPath = $@"{_testRootPath}\.7z";
        using (var extensionKey = Registry.CurrentUser.CreateSubKey(extensionPath))
            extensionKey.SetValue("", "OtherArchiver.7z");
        Registry.CurrentUser.CreateSubKey($@"{_testRootPath}\Lhamiel.7z").Dispose();

        FileAssociation.DisassociateFileType(Registry.CurrentUser, _testRootPath, ".7z");

        using var remainingExtensionKey = Registry.CurrentUser.OpenSubKey(extensionPath);
        Assert.NotNull(remainingExtensionKey);
        Assert.Equal("OtherArchiver.7z", remainingExtensionKey!.GetValue(""));
        Assert.False(KeyExists($@"{_testRootPath}\Lhamiel.7z"));
    }
}
