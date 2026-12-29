using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using LzhArchiveCreateEntryResult = Kagayoi.UnLhaRe.ArchiveCreateEntryResult;
using LzhArchiveCreateEntryStatus = Kagayoi.UnLhaRe.ArchiveCreateEntryStatus;
using LzhArchiveCreateReport = Kagayoi.UnLhaRe.ArchiveCreateReport;
using LzhArchiveEntry = Kagayoi.UnLhaRe.ArchiveEntry;
using LzhArchiveProgress = Kagayoi.UnLhaRe.ArchiveProgress;
using LzhArchiveProgressPhase = Kagayoi.UnLhaRe.ArchiveProgressPhase;
using LzhArchiveSourceEntry = Kagayoi.UnLhaRe.ArchiveSourceEntry;
using LzhCompressionMethod = Kagayoi.UnLhaRe.CompressionMethod;
using LzhErrorKind = Kagayoi.UnLhaRe.ArchiveErrorKind;
using LzhNativeException = Kagayoi.UnLhaRe.ArchiveNativeException;

namespace Lhamiel.Tests.Unit;

/// <summary>Lhamiel の LZH 分岐と Kagayoi.UnLhaRe の結合契約を確認する。</summary>
[Collection("Sequential")]
public sealed class LzhArchiveIntegrationTests(
    LzhArchiveIntegrationTests.RoundTripFixture roundTrip,
    LzhArchiveIntegrationTests.MethodFixture methods)
    : IClassFixture<LzhArchiveIntegrationTests.RoundTripFixture>, IClassFixture<LzhArchiveIntegrationTests.MethodFixture>
{
    private const string NativeAssetIsWindowsOnly = "Kagayoi.UnLhaRe の native asset は Windows 限定";

    /// <summary>
    /// <see cref="LzhArchiveBackendProvider.Current"/> を差し替え、破棄（<c>using</c> の暗黙の <c>finally</c>）で元へ戻す。
    /// 差し替えるテストは <c>[Collection("Sequential")]</c> で排他実行される。
    /// </summary>
    private static BackendScope UseBackend(ILzhArchiveBackend backend) => new(backend);

    private sealed class BackendScope : IDisposable
    {
        private readonly ILzhArchiveBackend _previous = LzhArchiveBackendProvider.Current;

        internal BackendScope(ILzhArchiveBackend backend) => LzhArchiveBackendProvider.Current = backend;

        public void Dispose() => LzhArchiveBackendProvider.Current = _previous;
    }

    /// <summary>
    /// Unicode 名・空フォルダー・選択除外・無視ファイル・更新時刻を含む入力を、本物の backend で1回だけ圧縮・展開した結果。
    /// 読み取り専用で全テストが共有し、各テストは結果の1点だけを確かめる（準備の費用を1回に抑える）。
    /// </summary>
    public sealed class RoundTripFixture : IAsyncLifetime
    {
        internal const string UnicodeContents = "日本語の本文と emoji 🌙";
        internal static readonly DateTime FileTimestamp = new(2024, 6, 7, 8, 9, 10, DateTimeKind.Local);
        internal static readonly DateTime DirectoryTimestamp = new(2024, 6, 7, 8, 9, 12, DateTimeKind.Local);

        private TestDirectory? _temp;

        internal int SkippedCount { get; private set; }

        internal string Archive { get; private set; } = "";

        internal string Output { get; private set; } = "";

        internal long SourceBytes { get; private set; }

        internal List<ProgressInfo> CompressionProgress { get; } = [];

        internal List<ProgressInfo> ExtractionProgress { get; } = [];

        internal IReadOnlyList<LzhArchiveEntry> ArchivedEntries { get; private set; } = [];

        internal ArchiveExtractor.ArchiveStructureInfo Structure { get; private set; } = new();

        public async ValueTask InitializeAsync()
        {
            if (!OperatingSystem.IsWindows())
                return;

            var cancellationToken = TestContext.Current.CancellationToken;
            _temp = TestDirectory.Create("LzhRoundTrip");
            var source = Path.Combine(_temp.Path, "入力");
            var emptyDirectory = Path.Combine(source, "空ディレクトリ");
            Directory.CreateDirectory(emptyDirectory);

            var unicodeSource = Path.Combine(source, "こんにちは.txt");
            var secondSource = Path.Combine(source, "二つ目.txt");
            var ignoredSource = Path.Combine(source, ".DS_Store");
            File.WriteAllText(unicodeSource, UnicodeContents);
            File.WriteAllText(secondSource, "second file");
            File.WriteAllText(ignoredSource, "system metadata");
            File.SetLastWriteTime(unicodeSource, FileTimestamp);
            Directory.SetLastWriteTime(emptyDirectory, DirectoryTimestamp);
            SourceBytes = new FileInfo(unicodeSource).Length
                + new FileInfo(secondSource).Length
                + new FileInfo(ignoredSource).Length;

            Archive = Path.Combine(_temp.Path, "日本語書庫.lzh");
            SkippedCount = await ArchiveCompressor.CompressFilesAsync(
                [source],
                Archive,
                Format.Lzh,
                new InlineTestProgress(value => CompressionProgress.Add(value)),
                cancellationToken,
                [
                    (unicodeSource, "資料/こんにちは.txt"),
                    (secondSource, "追加フォルダ/子.txt"),
                    (ignoredSource, ".DS_Store"),
                    (emptyDirectory, "資料/空/"),
                ]);

            ArchivedEntries = LzhArchiveBackendProvider.Current.List(Archive);
            Structure = ArchiveExtractor.GetArchiveStructureInfo(Archive, cancellationToken: cancellationToken);

            Output = Path.Combine(_temp.Path, "展開先");
            await ArchiveExtractor.ExtractArchive(
                Archive,
                Output,
                progressCallback: value => ExtractionProgress.Add(value),
                cancellationToken: cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            _temp?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static bool IsFinalizing(ProgressInfo value) =>
        value.IsIndeterminate && value.Status == App.Text("Progress.Finalizing");

    [Fact]
    public void RoundTrip_CompressionPublishesTheArchiveAndSkipsNothing()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(0, roundTrip.SkippedCount);
        Assert.True(File.Exists(roundTrip.Archive));
    }

    [Fact]
    public void RoundTrip_CompressionReportsFinalizingAsIndeterminate()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Contains(roundTrip.CompressionProgress, IsFinalizing);
    }

    [Fact]
    public void RoundTrip_CompressionEndsAt100Percent()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(100, roundTrip.CompressionProgress[^1].Percentage);
    }

    [Fact]
    public void RoundTrip_ArchiveHoldsTheUnicodeEntriesAndTheEmptyDirectory()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(
            [
                (".DS_Store", false),
                ("資料/こんにちは.txt", false),
                ("資料/空", true),
                ("追加フォルダ/子.txt", false),
            ],
            roundTrip.ArchivedEntries
                .Select(entry => (entry.Name, entry.IsDirectory))
                .Order()
                .ToArray());
    }

    [Fact]
    public void RoundTrip_StructureDoesNotSkipFolderCreationForMultipleRoots()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.False(roundTrip.Structure.ShouldSkipFolderCreation);
    }

    [Fact]
    public void RoundTrip_StructureHasNoSingleRootForMultipleRoots()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Null(roundTrip.Structure.SingleRootItemName);
    }

    [Fact]
    public void RoundTrip_StructureSumsTheUncompressedFileSizes()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(roundTrip.SourceBytes, roundTrip.Structure.TotalUncompressedSize);
    }

    [Fact]
    public void RoundTrip_StructureListsEveryRootItem()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(
            ["資料", "追加フォルダ"],
            roundTrip.Structure.RootItemNames.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void RoundTrip_ExtractionRestoresTheUnicodeFileContents()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(
            RoundTripFixture.UnicodeContents,
            File.ReadAllText(Path.Combine(roundTrip.Output, "資料", "こんにちは.txt")));
    }

    [Fact]
    public void RoundTrip_ExtractionRestoresTheEmptyDirectory()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.True(Directory.Exists(Path.Combine(roundTrip.Output, "資料", "空")));
    }

    [Fact]
    public void RoundTrip_ExtractionLeavesOutTheIgnoredMetadataFile()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.False(File.Exists(Path.Combine(roundTrip.Output, ".DS_Store")));
    }

    [Fact]
    public void RoundTrip_ExtractionReportsFinalizingAsIndeterminate()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Contains(roundTrip.ExtractionProgress, IsFinalizing);
    }

    [Fact]
    public void RoundTrip_ExtractionEndsAt100Percent()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(100, roundTrip.ExtractionProgress[^1].Percentage);
    }

    [Fact]
    public void RoundTrip_ExtractionRestoresTheFileTimestampWithinTwoSeconds()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        var actual = File.GetLastWriteTime(Path.Combine(roundTrip.Output, "資料", "こんにちは.txt"));

        Assert.InRange(Math.Abs((actual - RoundTripFixture.FileTimestamp).TotalSeconds), 0, 2);
    }

    [Fact]
    public void RoundTrip_ExtractionRestoresTheDirectoryTimestampWithinTwoSeconds()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        var actual = Directory.GetLastWriteTime(Path.Combine(roundTrip.Output, "資料", "空"));

        Assert.InRange(Math.Abs((actual - RoundTripFixture.DirectoryTimestamp).TotalSeconds), 0, 2);
    }

    /// <summary>圧縮方式（設定値）ごとに1回だけ圧縮・展開した結果。読み取り専用で全テストが共有する。</summary>
    public sealed class MethodFixture : IAsyncLifetime
    {
        internal static readonly string Contents =
            string.Concat(Enumerable.Repeat("日本語の LZH 圧縮方式別ラウンドトリップ\n", 4096));

        private TestDirectory? _temp;

        internal Dictionary<string, IReadOnlyList<LzhArchiveEntry>> EntriesByMethod { get; } = [];

        internal Dictionary<string, string> ExtractedByMethod { get; } = [];

        public async ValueTask InitializeAsync()
        {
            if (!OperatingSystem.IsWindows())
                return;

            var cancellationToken = TestContext.Current.CancellationToken;
            _temp = TestDirectory.Create("LzhMethods");
            var source = Path.Combine(_temp.Path, "source.txt");
            File.WriteAllText(source, Contents);
            foreach (var method in new[] { "LH0", "LH5", "LH6", "LH7" })
            {
                var archive = Path.Combine(_temp.Path, $"{method}.lzh");
                await ArchiveCompressor.CompressFilesAsync(
                    [source],
                    archive,
                    Format.Lzh,
                    cancellationToken: cancellationToken,
                    resolvedFiles: [(source, "source.txt")],
                    settingsOverride: new Settings { LzhCompressionMethod = method });
                EntriesByMethod[method] = LzhArchiveBackendProvider.Current.List(archive);

                var output = Path.Combine(_temp.Path, $"output-{method}");
                LzhArchiveBackendProvider.Current.Extract(
                    archive,
                    output,
                    selectedNames: null,
                    progress: null,
                    cancellationToken: cancellationToken);
                ExtractedByMethod[method] = File.ReadAllText(Path.Combine(output, "source.txt"));
            }
        }

        public ValueTask DisposeAsync()
        {
            _temp?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("LH0", "-lh0-")]
    [InlineData("LH5", "-lh5-")]
    [InlineData("LH6", "-lh6-")]
    [InlineData("LH7", "-lh7-")]
    public void CompressLzh_SelectedMethod_WritesExpectedHeader(string selectedMethod, string expectedHeaderMethod)
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        var entry = Assert.Single(methods.EntriesByMethod[selectedMethod]);

        Assert.Equal(expectedHeaderMethod, entry.Method);
    }

    [Theory]
    [InlineData("LH0")]
    [InlineData("LH5")]
    [InlineData("LH6")]
    [InlineData("LH7")]
    public void CompressLzh_SelectedMethod_RoundTripsTheContents(string selectedMethod)
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);

        Assert.Equal(MethodFixture.Contents, methods.ExtractedByMethod[selectedMethod]);
    }

    [Fact]
    public async Task ExtractLzh_BrieflyLockedArchive_IsRetried()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);
        using var temp = TestDirectory.Create(nameof(ExtractLzh_BrieflyLockedArchive_IsRetried));
        var source = Path.Combine(temp.Path, "a.txt");
        File.WriteAllText(source, "a");
        var archive = Path.Combine(temp.Path, "locked.lzh");
        await ArchiveCompressor.CompressFilesAsync(
            [source], archive, Format.Lzh, cancellationToken: TestContext.Current.CancellationToken);
        var output = Path.Combine(temp.Path, "out");

        ArchiveExtractor.ArchiveStructureInfo structure;
        using (new ExtractorBriefLock(archive, 100))
            structure = ArchiveExtractor.GetArchiveStructureInfo(archive, cancellationToken: TestContext.Current.CancellationToken);
        using (new ExtractorBriefLock(archive, 100))
            await ArchiveExtractor.ExtractArchive(archive, output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["a.txt"], structure.RootItemNames);
        Assert.Equal("a", File.ReadAllText(Path.Combine(output, "a.txt")));
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public async Task ExtractLzh_HeldByAWriter_FailsOnlyWhenReadingIsNotShared(FileShare share)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NativeAssetIsWindowsOnly);
        using var temp = TestDirectory.Create(nameof(ExtractLzh_HeldByAWriter_FailsOnlyWhenReadingIsNotShared));
        var source = Path.Combine(temp.Path, "a.txt");
        File.WriteAllText(source, "a");
        var archive = Path.Combine(temp.Path, "held.lzh");
        await ArchiveCompressor.CompressFilesAsync(
            [source], archive, Format.Lzh, cancellationToken: TestContext.Current.CancellationToken);
        var output = Path.Combine(temp.Path, "out");

        using var writer = new FileStream(archive, FileMode.Open, FileAccess.Write, share);
        var extract = () => ArchiveExtractor.ExtractArchive(archive, output, cancellationToken: TestContext.Current.CancellationToken);

        if (share == FileShare.None)
        {
            var error = await Assert.ThrowsAsync<IOException>(extract);
            Assert.Equal(32, error.HResult & 0xffff);
        }
        else
        {
            await extract();
            Assert.Equal("a", File.ReadAllText(Path.Combine(output, "a.txt")));
        }
    }

    [Fact]
    public async Task CompressLzh_WithExistingOutput_PreservesOriginalBytes()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Kagayoi.UnLhaRe の native asset は Windows 限定");
        using var temp = TestDirectory.Create(nameof(CompressLzh_WithExistingOutput_PreservesOriginalBytes));
        var source = Path.Combine(temp.Path, "source.txt");
        File.WriteAllText(source, "source");
        var archive = Path.Combine(temp.Path, "existing.lzh");
        var originalBytes = new byte[] { 0x4c, 0x48, 0x41, 0x2d, 0x4b, 0x45, 0x45, 0x50 };
        File.WriteAllBytes(archive, originalBytes);

        await Assert.ThrowsAsync<LzhNativeException>(() => ArchiveCompressor.CompressFilesAsync(
            [source],
            archive,
            Format.Lzh,
            cancellationToken: TestContext.Current.CancellationToken,
            resolvedFiles: [(source, "source.txt")]));

        Assert.Equal(originalBytes, File.ReadAllBytes(archive));
    }

    [Fact]
    public async Task CompressLzh_FromWindowsScan_NormalizesNestedEntrySeparators()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Kagayoi.UnLhaRe の native asset は Windows 限定");
        using var temp = TestDirectory.Create(nameof(CompressLzh_FromWindowsScan_NormalizesNestedEntrySeparators));
        var source = Path.Combine(temp.Path, "source");
        var nested = Path.Combine(source, "nested");
        var empty = Path.Combine(source, "empty");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(empty);
        File.WriteAllText(Path.Combine(nested, "file.txt"), "nested contents");
        var archive = Path.Combine(temp.Path, "scanned.lzh");

        var skipped = await ArchiveCompressor.CompressFilesAsync(
            [source],
            archive,
            Format.Lzh,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsOverride: new Settings
            {
                DirectoryStructureMode = DirectoryStructureMode.ExcludeRoot,
            });

        Assert.Equal(0, skipped);
        var entries = LzhArchiveBackendProvider.Current.List(archive);
        Assert.Contains(entries, entry => entry.Name == "nested/file.txt");
        Assert.Contains(entries, entry => entry.Name == "empty" && entry.IsDirectory);
        Assert.DoesNotContain(entries, entry => entry.Name.Contains('\\'));
    }

    [Fact]
    public async Task CompressLzh_WithExclusivelyLockedFile_SkipsOnlyLockedEntry()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Kagayoi.UnLhaRe の native asset は Windows 限定");
        using var temp = TestDirectory.Create(nameof(CompressLzh_WithExclusivelyLockedFile_SkipsOnlyLockedEntry));
        var readable = Path.Combine(temp.Path, "readable.txt");
        var locked = Path.Combine(temp.Path, "locked.txt");
        File.WriteAllText(readable, "readable");
        File.WriteAllText(locked, "locked");
        var archive = Path.Combine(temp.Path, "partial.lzh");

        using var lockHandle = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var skipped = await ArchiveCompressor.CompressFilesAsync(
            [readable, locked],
            archive,
            Format.Lzh,
            cancellationToken: TestContext.Current.CancellationToken,
            resolvedFiles:
            [
                (readable, "readable.txt"),
                (locked, "locked.txt"),
            ]);

        Assert.Equal(1, skipped);
        var entries = LzhArchiveBackendProvider.Current.List(archive);
        Assert.Contains(entries, entry => entry.Name == "readable.txt");
        Assert.DoesNotContain(entries, entry => entry.Name == "locked.txt");
    }

    [Fact]
    public async Task CompressLzh_WithOnlyExclusivelyLockedFile_DoesNotPublishEmptyArchive()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Kagayoi.UnLhaRe の native asset は Windows 限定");
        using var temp = TestDirectory.Create(nameof(CompressLzh_WithOnlyExclusivelyLockedFile_DoesNotPublishEmptyArchive));
        var locked = Path.Combine(temp.Path, "locked.txt");
        File.WriteAllText(locked, "locked");
        var archive = Path.Combine(temp.Path, "empty-must-not-be-published.lzh");

        using var lockHandle = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var exception = await Assert.ThrowsAsync<LzhNativeException>(() =>
            ArchiveCompressor.CompressFilesAsync(
                [locked],
                archive,
                Format.Lzh,
                cancellationToken: TestContext.Current.CancellationToken,
                resolvedFiles: [(locked, "locked.txt")]));

        Assert.Equal(LzhErrorKind.InvalidArgument, exception.Kind);
        Assert.False(File.Exists(archive));
    }

    [Fact]
    public async Task ExtractLzh_MultipleRootsDirectlyIntoExistingFolder_PreservesUnrelatedFiles()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Kagayoi.UnLhaRe の native asset は Windows 限定");
        using var temp = TestDirectory.Create(nameof(ExtractLzh_MultipleRootsDirectlyIntoExistingFolder_PreservesUnrelatedFiles));
        var first = Path.Combine(temp.Path, "first-source.txt");
        var second = Path.Combine(temp.Path, "second-source.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        var archive = Path.Combine(temp.Path, "multiple.lzh");
        await ArchiveCompressor.CompressFilesAsync(
            [first, second],
            archive,
            Format.Lzh,
            cancellationToken: TestContext.Current.CancellationToken,
            resolvedFiles:
            [
                (first, "first.txt"),
                (second, "second.txt"),
            ]);

        var output = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(output);
        var unrelated = Path.Combine(output, "keep.txt");
        File.WriteAllText(unrelated, "keep");

        var (outputPath, _) = await ArchiveProcessor.ExtractArchiveAsync(
            archive,
            output,
            outputToSameDirectory: false,
            progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsSnapshot: new Settings { CreateArchiveNameFolder = false });

        Assert.Equal(output, outputPath);
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.Equal("first", File.ReadAllText(Path.Combine(output, "first.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(output, "second.txt")));
    }

    [Fact]
    public async Task CompressLzh_WithPassword_IsRejectedBeforeCreatingOutput()
    {
        using var temp = TestDirectory.Create(nameof(CompressLzh_WithPassword_IsRejectedBeforeCreatingOutput));
        var source = Path.Combine(temp.Path, "source.txt");
        File.WriteAllText(source, "source");
        var archive = Path.Combine(temp.Path, "password.lzh");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveCompressor.CompressFilesAsync(
            [source],
            archive,
            Format.Lzh,
            cancellationToken: TestContext.Current.CancellationToken,
            resolvedFiles: [(source, "source.txt")],
            password: "not-supported"));

        Assert.False(File.Exists(archive));
    }

    [Fact]
    public async Task CompressLzh_SourceExceedingPerEntryLimit_IsRejectedBeforeBackendCreate()
    {
        using var temp = TestDirectory.Create(nameof(CompressLzh_SourceExceedingPerEntryLimit_IsRejectedBeforeBackendCreate));
        var source = Path.Combine(temp.Path, "oversized.bin");
        await using (var stream = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.SetLength(checked((long)LzhArchiveBackendProvider.CreateLimits.MaxEntryBytes + 1));
        var archive = Path.Combine(temp.Path, "oversized.lzh");
        var backend = new CancellingCreateBackend();
        using var scope = UseBackend(backend);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ArchiveCompressor.CompressFilesAsync(
                [source],
                archive,
                Format.Lzh,
                cancellationToken: TestContext.Current.CancellationToken,
                resolvedFiles: [(source, "oversized.bin")]));

        Assert.Equal(
            App.Text("Error.LzhEntryTooLarge", "oversized.bin", 256UL),
            exception.Message);
        Assert.False(backend.CreateCalled);
        Assert.False(File.Exists(archive));
    }

    [Fact]
    public async Task ExtractLzh_UsesStreamingVisitorWhenTimestampMetadataIsUnavailable()
    {
        using var temp = TestDirectory.Create(nameof(ExtractLzh_UsesStreamingVisitorWhenTimestampMetadataIsUnavailable));
        var archive = Path.Combine(temp.Path, "no-metadata.lzh");
        File.WriteAllBytes(archive, [0x00]);
        var output = Path.Combine(temp.Path, "output");
        var backend = new ExtractingBackend();
        using var scope = UseBackend(backend);

        await ArchiveExtractor.ExtractArchive(
            archive,
            output,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ExtractingBackend.Contents, File.ReadAllText(Path.Combine(output, "本文.txt")));
        Assert.True(backend.VisitEntriesCalled);
        Assert.Equal(["本文.txt"], backend.SelectedNames);
    }

    [Fact]
    public async Task VisitEntriesLzh_CancelledFromVisitor_PropagatesCancellation()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Kagayoi.UnLhaRe の native asset は Windows 限定");
        using var temp = TestDirectory.Create(nameof(VisitEntriesLzh_CancelledFromVisitor_PropagatesCancellation));
        var first = Path.Combine(temp.Path, "first.txt");
        var second = Path.Combine(temp.Path, "second.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        var archive = Path.Combine(temp.Path, "cancel-during-visit.lzh");
        await ArchiveCompressor.CompressFilesAsync(
            [first, second],
            archive,
            Format.Lzh,
            cancellationToken: TestContext.Current.CancellationToken,
            resolvedFiles:
            [
                (first, "first.txt"),
                (second, "second.txt"),
            ]);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        var visited = 0;
        var exception = Assert.ThrowsAny<OperationCanceledException>(() =>
            new UnLhaReArchiveBackend().VisitEntries(
                archive,
                _ =>
                {
                    visited++;
                    cancellation.Cancel();
                },
                cancellation.Token));

        Assert.Equal(1, visited);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact]
    public void GetArchiveStructureInfo_Lzh_UsesStreamingEntryVisitor()
    {
        using var temp = TestDirectory.Create(nameof(GetArchiveStructureInfo_Lzh_UsesStreamingEntryVisitor));
        var archive = Path.Combine(temp.Path, "streaming.LHA");
        File.WriteAllBytes(archive, [0x00]);
        var backend = new StreamingOnlyBackend(
        [
            new LzhArchiveEntry("streaming/本文.txt", "-lh0-", 17, 17, false, 0, 2),
            new LzhArchiveEntry("streaming/空", "-lhd-", 0, 0, true, 0, 2),
        ]);
        using var scope = UseBackend(backend);

        var structure = ArchiveExtractor.GetArchiveStructureInfo(
            archive,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(backend.VisitEntriesCalled);
        Assert.True(structure.ShouldSkipFolderCreation);
        Assert.Equal("streaming", structure.SingleRootItemName);
        Assert.Equal(17, structure.TotalUncompressedSize);
        Assert.Equal(["streaming"], structure.RootItemNames);
    }

    [Fact]
    public void GetArchiveStructureInfo_LzhNativeFailure_PreservesStableErrorKind()
    {
        using var temp = TestDirectory.Create(nameof(GetArchiveStructureInfo_LzhNativeFailure_PreservesStableErrorKind));
        var archive = Path.Combine(temp.Path, "broken.lzh");
        File.WriteAllBytes(archive, [0x00]);
        var expected = new LzhNativeException(-1, LzhErrorKind.Format, "invalid level-2 header");
        using var scope = UseBackend(new ThrowingVisitBackend(expected));

        var actual = Assert.Throws<LzhNativeException>(() =>
            ArchiveExtractor.GetArchiveStructureInfo(
                archive,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Same(expected, actual);
        Assert.Equal(LzhErrorKind.Format, actual.Kind);
    }

    [Fact]
    public void GetArchiveUncompressedSize_Lzh_CancellationDuringListIsNotSwallowed()
    {
        using var temp = TestDirectory.Create(nameof(GetArchiveUncompressedSize_Lzh_CancellationDuringListIsNotSwallowed));
        var archive = Path.Combine(temp.Path, "during-list.lzh");
        File.WriteAllBytes(archive, [0x00]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        using var scope = UseBackend(new CancellingListBackend(cancellation));

        var exception = Assert.ThrowsAny<OperationCanceledException>(() =>
            DiskSpaceChecker.GetArchiveUncompressedSize(archive, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task ExtractLzh_UnsafeEntryIsRejectedBeforeBackendWrites()
    {
        using var temp = TestDirectory.Create(nameof(ExtractLzh_UnsafeEntryIsRejectedBeforeBackendWrites));
        var archive = Path.Combine(temp.Path, "unsafe.lzh");
        File.WriteAllBytes(archive, [0x00]);
        var output = Path.Combine(temp.Path, "output");
        var backend = new UnsafeEntryBackend();
        using var scope = UseBackend(backend);

        await Assert.ThrowsAsync<UnsafeArchiveEntryException>(() =>
            ArchiveExtractor.ExtractArchive(
                archive,
                output,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(backend.ExtractCalled);
        Assert.False(File.Exists(Path.Combine(temp.Path, "outside.txt")));
    }

    [Fact]
    public async Task ExtractLzh_WhenStreamingListFailsAfterFirstEntry_DoesNotWrite()
    {
        using var temp = TestDirectory.Create(nameof(ExtractLzh_WhenStreamingListFailsAfterFirstEntry_DoesNotWrite));
        var archive = Path.Combine(temp.Path, "late-header-error.lzh");
        File.WriteAllBytes(archive, [0x00]);
        var output = Path.Combine(temp.Path, "output");
        var backend = new LateFailingVisitBackend();
        using var scope = UseBackend(backend);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ArchiveExtractor.ExtractArchive(
                archive,
                output,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(backend.ExtractCalled);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task CompressLzh_CancelledFromFinalizingProgress_ForwardsTokenAndDoesNotPublish()
    {
        using var temp = TestDirectory.Create(nameof(CompressLzh_CancelledFromFinalizingProgress_ForwardsTokenAndDoesNotPublish));
        var source = Path.Combine(temp.Path, "source.txt");
        File.WriteAllText(source, "source");
        var archive = Path.Combine(temp.Path, "cancelled.lzh");
        var backend = new CancellingCreateBackend();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        using var scope = UseBackend(backend);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveCompressor.CompressFilesAsync(
                [source],
                archive,
                Format.Lzh,
                new InlineTestProgress(value =>
                {
                    if (value.Status == App.Text("Progress.Finalizing"))
                        cancellation.Cancel();
                }),
                cancellation.Token,
                [(source, "source.txt")]));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.True(backend.CreateCalled);
        Assert.Equal(LzhCompressionMethod.Lh5, backend.Method);
        Assert.Equal("source.txt", Assert.Single(backend.Entries).Name);
        Assert.False(File.Exists(archive));
    }

    private sealed class InlineTestProgress(Action<ProgressInfo> report) : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value) => report(value);
    }

    private sealed class CancellingCreateBackend : ILzhArchiveBackend
    {
        internal bool CreateCalled { get; private set; }

        internal IReadOnlyList<LzhArchiveSourceEntry> Entries { get; private set; } = [];

        internal LzhCompressionMethod Method { get; private set; }

        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) => [];

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken)
        {
            CreateCalled = true;
            Entries = entries;
            Method = method;
            progress?.Report(new LzhArchiveProgress(LzhArchiveProgressPhase.Finalize, 0, 0));
            cancellationToken.ThrowIfCancellationRequested();
            return new LzhArchiveCreateReport(
                entries.Select(entry => new LzhArchiveCreateEntryResult(
                    entry.Name,
                    LzhArchiveCreateEntryStatus.Written,
                    Error: null)).ToArray());
        }
    }

    private sealed class StreamingOnlyBackend(IReadOnlyList<LzhArchiveEntry> entries) : ILzhArchiveBackend
    {
        internal bool VisitEntriesCalled { get; private set; }

        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) =>
            throw new InvalidOperationException("構造集計で全件 List を使用してはいけません。");

        public void VisitEntries(
            string archive,
            Action<LzhArchiveEntry> visitor,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null)
        {
            VisitEntriesCalled = true;
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                visitor(entry);
            }
        }

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ThrowingVisitBackend(LzhNativeException exception) : ILzhArchiveBackend
    {
        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) =>
            throw new InvalidOperationException("構造解析で全件 List を使用してはいけません。");

        public void VisitEntries(
            string archive,
            Action<LzhArchiveEntry> visitor,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) => throw exception;

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CancellingListBackend(CancellationTokenSource cancellation) : ILzhArchiveBackend
    {
        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null)
        {
            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return [];
        }

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ExtractingBackend : ILzhArchiveBackend
    {
        internal const string Contents = "timestamp metadata is optional";

        internal bool VisitEntriesCalled { get; private set; }

        internal IReadOnlyList<string>? SelectedNames { get; private set; }

        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) =>
            throw new InvalidOperationException("実展開で全件 List を使用してはいけません。");

        public void VisitEntries(
            string archive,
            Action<LzhArchiveEntry> visitor,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null)
        {
            VisitEntriesCalled = true;
            cancellationToken.ThrowIfCancellationRequested();
            visitor(new LzhArchiveEntry(
                "本文.txt",
                "-lh0-",
                (ulong)Contents.Length,
                (ulong)Contents.Length,
                false,
                0,
                2));
        }

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SelectedNames = selectedNames;
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "本文.txt"), Contents);
        }

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class UnsafeEntryBackend : ILzhArchiveBackend
    {
        internal bool ExtractCalled { get; private set; }

        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) =>
        [
            new LzhArchiveEntry("../outside.txt", "-lh0-", 1, 1, false, 0, 2),
        ];

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => ExtractCalled = true;

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class LateFailingVisitBackend : ILzhArchiveBackend
    {
        internal bool ExtractCalled { get; private set; }

        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) =>
            throw new InvalidOperationException("実展開で全件 List を使用してはいけません。");

        public void VisitEntries(
            string archive,
            Action<LzhArchiveEntry> visitor,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            visitor(new LzhArchiveEntry("safe.txt", "-lh0-", 1, 1, false, 0, 2));
            throw new InvalidDataException("後続ヘッダーが破損しています。");
        }

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => ExtractCalled = true;

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
