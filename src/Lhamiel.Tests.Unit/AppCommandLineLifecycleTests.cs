using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

public sealed class AppCommandLineLifecycleTests
{
    private const string SenderDirectory = @"C:\sender\work";

    // ── ParseCommandLineArgs ──

    [Fact]
    public void ParseCommandLineArgs_NoArguments_IsAutomaticWithDefaultFormatAndNoPaths()
    {
        var request = App.ParseCommandLineArgs([]);

        Assert.Equal(CommandLineOperation.Automatic, request.Operation);
        Assert.Equal("default", request.CompressionFormat);
        Assert.Empty(request.FilePaths);
    }

    [Theory]
    [InlineData("--extract", "Extract")]
    [InlineData("--compress", "Compress")]
    public void ParseCommandLineArgs_ParsesDirectOperation(string argument, string expected)
    {
        var request = App.ParseCommandLineArgs([argument, @"C:\sample.exe"]);

        Assert.Equal(Enum.Parse<CommandLineOperation>(expected), request.Operation);
        Assert.Equal([@"C:\sample.exe"], request.FilePaths);
    }

    [Theory]
    [InlineData("--extract", "Extract")]
    [InlineData("--compress", "Compress")]
    public void ParseCommandLineArgs_OperationOnlyHasNoWorkAndCanOpenMainWindow(string argument, string expected)
    {
        var request = App.ParseCommandLineArgs([argument]);

        Assert.Equal(Enum.Parse<CommandLineOperation>(expected), request.Operation);
        Assert.Empty(request.FilePaths);
    }

    [Fact]
    public void ParseCommandLineArgs_PreservesEveryPlayerSelectionArgument()
    {
        var request = App.ParseCommandLineArgs(
            ["--compress", @"C:\first.txt", @"C:\second.txt", @"C:\folder"]);

        Assert.Equal(CommandLineOperation.Compress, request.Operation);
        Assert.Equal([@"C:\first.txt", @"C:\second.txt", @"C:\folder"], request.FilePaths);
    }

    [Fact]
    public void ParseCommandLineArgs_CombinesFormatAndCompressionRoute()
    {
        var request = App.ParseCommandLineArgs(["--compress", "--format", "7z", @"C:\sample.zip"]);

        Assert.Equal(CommandLineOperation.Compress, request.Operation);
        Assert.Equal("7z", request.CompressionFormat);
        Assert.Equal([@"C:\sample.zip"], request.FilePaths);
    }

    [Theory]
    [InlineData("zip", "ZIP")]
    [InlineData("7Z", "7z")]
    [InlineData("tar", "TAR")]
    [InlineData("LZH", "LZH")]
    [InlineData("lha", "LZH")]
    [InlineData("LHA", "LZH")]
    public void ParseCommandLineArgs_NormalizesSupportedFormatsAndLzhAliases(string format, string expected)
    {
        var request = App.ParseCommandLineArgs(["--compress", "--format", format, @"C:\sample.txt"]);

        Assert.Equal(expected, request.CompressionFormat);
        Assert.Equal([@"C:\sample.txt"], request.FilePaths);
    }

    [Theory]
    [InlineData("rar")]
    [InlineData("zip\r\nINJECTED")]
    [InlineData("")]
    public void ParseCommandLineArgs_UnsupportedFormat_FallsBackToDefault(string format)
    {
        var request = App.ParseCommandLineArgs(["--format", format, @"C:\sample.txt"]);

        Assert.Equal("default", request.CompressionFormat);
        Assert.Equal([@"C:\sample.txt"], request.FilePaths);
    }

    [Fact]
    public void ParseCommandLineArgs_TrailingFormatWithoutValue_IsIgnoredAsOption()
    {
        var request = App.ParseCommandLineArgs([@"C:\sample.txt", "--format"]);

        Assert.Equal("default", request.CompressionFormat);
        Assert.Equal([@"C:\sample.txt"], request.FilePaths);
    }

    [Fact]
    public void ParseCommandLineArgs_UnknownOption_IsNotTreatedAsPath()
    {
        var request = App.ParseCommandLineArgs(["--unknown", @"C:\sample.txt"]);

        Assert.Equal(CommandLineOperation.Automatic, request.Operation);
        Assert.Equal([@"C:\sample.txt"], request.FilePaths);
    }

    [Fact]
    public void ParseCommandLineArgs_ShellSelection_ReadsPathsFromFileAndConsumesIt()
    {
        var token = Guid.NewGuid().ToString("N");
        var path = ShellSelectionFile.GetPath(token);
        try
        {
            File.WriteAllBytes(
                path, System.Text.Encoding.Unicode.GetBytes(@"C:\first.txt" + '\0' + @"C:\second.txt" + '\0'));

            var request = App.ParseCommandLineArgs(["--compress", ShellSelectionFile.Argument, token]);

            Assert.Equal(CommandLineOperation.Compress, request.Operation);
            Assert.Equal([@"C:\first.txt", @"C:\second.txt"], request.FilePaths);
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ParseCommandLineArgs_ShellSelectionWithoutToken_Throws()
    {
        Assert.Throws<InvalidDataException>(() => App.ParseCommandLineArgs([ShellSelectionFile.Argument]));
    }

    [Theory]
    [InlineData("--compression-request token")]
    [InlineData("--compression-request")]
    public void ParseCommandLineArgs_CompressionRequestOutsideWorker_Throws(string commandLine)
    {
        var args = commandLine.Split(' ');

        Assert.Throws<InvalidDataException>(() => App.ParseCommandLineArgs(args));
    }

    // ── AbsolutizeForwardedPathArgs（IPC 転送前のパス引数絶対化。2 つ目のインスタンス → 既存インスタンス） ──
    // 受信側は自分のカレントディレクトリでパスを解決するため、送信側で絶対化してから送る。

    [Fact]
    public void AbsolutizeForwardedPathArgs_RelativePath_IsResolvedAgainstSenderDirectory()
    {
        var result = App.AbsolutizeForwardedPathArgs(
            ["--compress", "data.txt", @"sub\folder", @"..\up.zip"], SenderDirectory);

        Assert.Equal(
            ["--compress", @"C:\sender\work\data.txt", @"C:\sender\work\sub\folder", @"C:\sender\up.zip"],
            result);
    }

    [Theory]
    [InlineData(@"\foo", @"C:\foo")]
    [InlineData(@"C:foo", @"C:\sender\work\foo")]
    public void AbsolutizeForwardedPathArgs_RootOrDriveRelativePath_IsResolvedAgainstSenderDirectory(
        string argument, string expected)
    {
        var result = App.AbsolutizeForwardedPathArgs([argument], SenderDirectory);

        Assert.Equal([expected], result);
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_AbsolutePath_IsUnchanged()
    {
        string[] args = [@"D:\archive\a.zip", @"\\server\share\b.7z", @"\\?\C:\long\c.lzh"];

        var result = App.AbsolutizeForwardedPathArgs(args, SenderDirectory);

        Assert.Equal(args, result);
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_OptionValues_AreUnchanged()
    {
        // --format の値・--shell-selection のトークン・その他オプションは変えない。
        var result = App.AbsolutizeForwardedPathArgs(
            ["--compress", "--format", "7z", ShellSelectionFile.Argument, "token123", "--extract", "rel.zip"],
            SenderDirectory);

        Assert.Equal(
            ["--compress", "--format", "7z", ShellSelectionFile.Argument, "token123", "--extract", @"C:\sender\work\rel.zip"],
            result);
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_CompressionRequestToken_IsUnchanged()
    {
        var result = App.AbsolutizeForwardedPathArgs(
            [CompressionWorkerLauncher.RequestArgument, "request-id", "rel.zip"], SenderDirectory);

        Assert.Equal(
            [CompressionWorkerLauncher.RequestArgument, "request-id", @"C:\sender\work\rel.zip"],
            result);
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_TrailingFormatWithoutValue_FollowsParserRule()
    {
        // ParseCommandLineArgs は値の無い末尾 --format を単なるオプションとして無視する。同じ規則で扱う。
        var result = App.AbsolutizeForwardedPathArgs(["rel.zip", "--format"], SenderDirectory);

        Assert.Equal([@"C:\sender\work\rel.zip", "--format"], result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\0name")]
    public void AbsolutizeForwardedPathArgs_UnresolvableArgument_IsForwardedAsIs(string argument)
    {
        var result = App.AbsolutizeForwardedPathArgs([argument], SenderDirectory);

        Assert.Equal([argument], result);
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_DoesNotMutateInput()
    {
        string[] args = ["--compress", "--format", "zip", "rel.txt"];

        _ = App.AbsolutizeForwardedPathArgs(args, SenderDirectory);

        Assert.Equal(["--compress", "--format", "zip", "rel.txt"], args);
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_ResultParsesToTheSameRequestWithAbsolutePaths()
    {
        var result = App.AbsolutizeForwardedPathArgs(["--compress", "--format", "zip", "rel.txt"], SenderDirectory);

        var request = App.ParseCommandLineArgs(result);

        Assert.Equal(CommandLineOperation.Compress, request.Operation);
        Assert.Equal("ZIP", request.CompressionFormat);
        Assert.Equal([@"C:\sender\work\rel.txt"], request.FilePaths);
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_EmptyArgs_ReturnsEmpty()
    {
        Assert.Empty(App.AbsolutizeForwardedPathArgs([], SenderDirectory));
    }

    [Fact]
    public void AbsolutizeForwardedPathArgs_NullArgs_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => App.AbsolutizeForwardedPathArgs(null!, SenderDirectory));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void AbsolutizeForwardedPathArgs_MissingBaseDirectory_Throws(string? baseDirectory)
    {
        Assert.ThrowsAny<ArgumentException>(() => App.AbsolutizeForwardedPathArgs(["rel.txt"], baseDirectory!));
    }

    // ── HandleIpcForwardResult / TryFinishEmptyCommandLineRequest ──

    [Fact]
    public void HandleIpcForwardResult_FailureNotifiesUser()
    {
        var notified = false;

        Assert.False(App.HandleIpcForwardResult(false, () => notified = true));
        Assert.True(notified);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryFinishEmptyCommandLineRequest_InvokesShutdownContract(bool shouldShutdown)
    {
        bool? requestedShutdown = null;

        var finished = App.TryFinishEmptyCommandLineRequest(
            processablePathCount: 0,
            shouldShutdown,
            value => requestedShutdown = value);

        Assert.True(finished);
        Assert.Equal(shouldShutdown, requestedShutdown);
    }

    [Fact]
    public void TryFinishEmptyCommandLineRequest_WithProcessablePath_DoesNotShutdown()
    {
        var callbackInvoked = false;

        var finished = App.TryFinishEmptyCommandLineRequest(
            processablePathCount: 1,
            shouldShutdown: true,
            _ => callbackInvoked = true);

        Assert.False(finished);
        Assert.False(callbackInvoked);
    }
}
