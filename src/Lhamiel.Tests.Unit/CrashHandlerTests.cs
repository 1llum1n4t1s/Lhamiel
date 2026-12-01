using System.Diagnostics;
using System.Globalization;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="CrashHandler.DumpDirectory"/> / <see cref="CrashHandler.MaxDumpFiles"/>（static の差し替え口）を
/// テストごとに使い捨てフォルダーへ向け、終了時に元へ戻す。同じ口を使うクラスは同一 Collection で直列実行する。
/// </summary>
public abstract class CrashHandlerDumpDirectoryTestBase : IDisposable
{
    private readonly string _originalDumpDirectory = CrashHandler.DumpDirectory;
    private readonly int _originalMaxDumpFiles = CrashHandler.MaxDumpFiles;
    private readonly TestDirectory _temp = TestDirectory.Create("CrashHandler");

    protected CrashHandlerDumpDirectoryTestBase()
    {
        CrashHandler.DumpDirectory = DumpDirectory;
    }

    /// <summary>ダンプ先。テストが作るまでは存在しない（自動作成の確認にも使う）。</summary>
    protected string DumpDirectory => Path.Combine(_temp.Path, "dumps");

    protected string TempPath => _temp.Path;

    public void Dispose()
    {
        CrashHandler.MaxDumpFiles = _originalMaxDumpFiles;
        CrashHandler.DumpDirectory = _originalDumpDirectory;
        _temp.Dispose();
    }
}

/// <summary><see cref="CrashHandler.RotateOldDumps"/> のテスト。最古 1 + 最新 (MaxDumpFiles - 1) を残す契約。</summary>
[Collection("CrashHandler")]
public sealed class CrashHandlerRotateOldDumpsTests : CrashHandlerDumpDirectoryTestBase
{
    private static readonly DateTime Base = new(2026, 12, 2, 12, 0, 0);

    /// <summary>番号が大きいほど新しい dump（と、あれば同名の .txt）を作る。</summary>
    private void CreateDump(int index, bool withText = true)
    {
        Directory.CreateDirectory(DumpDirectory);
        var path = Path.Combine(DumpDirectory, $"Lhamiel_test_{index:D2}.dmp");
        File.WriteAllText(path, $"dummy dump {index}");
        File.SetLastWriteTime(path, Base.AddMinutes(index * 10));
        if (!withText)
            return;
        var text = Path.ChangeExtension(path!, ".txt");
        File.WriteAllText(text, $"exception info {index}");
        File.SetLastWriteTime(text, Base.AddMinutes(index * 10));
    }

    private string[] RemainingFiles() =>
        Directory.GetFiles(DumpDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    private string[] RemainingDumps() =>
        Directory.GetFiles(DumpDirectory, "*.dmp").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    [Fact]
    public void AMissingDirectory_IsLeftAlone()
    {
        CrashHandler.RotateOldDumps();

        Assert.False(Directory.Exists(DumpDirectory));
    }

    [Fact]
    public void AsManyDumpsAsTheMaximum_AreAllKept()
    {
        CrashHandler.MaxDumpFiles = 3;
        for (var i = 0; i < 3; i++) CreateDump(i);

        CrashHandler.RotateOldDumps();

        Assert.Equal(
            ["Lhamiel_test_00.dmp", "Lhamiel_test_01.dmp", "Lhamiel_test_02.dmp"],
            RemainingDumps());
    }

    [Fact]
    public void OneDumpOverTheMaximum_DeletesTheSecondOldest()
    {
        // 最古 (00) は first crash として保護され、最新 2 個 (02, 03) を残すため、01 が消える。
        CrashHandler.MaxDumpFiles = 3;
        for (var i = 0; i < 4; i++) CreateDump(i);

        CrashHandler.RotateOldDumps();

        Assert.Equal(
            ["Lhamiel_test_00.dmp", "Lhamiel_test_02.dmp", "Lhamiel_test_03.dmp"],
            RemainingDumps());
    }

    [Fact]
    public void ManyDumpsOverTheMaximum_KeepTheOldestAndTheNewest()
    {
        // 起動失敗ループ時に根本原因である "最初のクラッシュ" が rotation 削除されないよう、最古 1 + 最新 2 を残す。
        CrashHandler.MaxDumpFiles = 3;
        for (var i = 0; i < 6; i++) CreateDump(i);

        CrashHandler.RotateOldDumps();

        Assert.Equal(
            ["Lhamiel_test_00.dmp", "Lhamiel_test_04.dmp", "Lhamiel_test_05.dmp"],
            RemainingDumps());
    }

    [Fact]
    public void ADeletedDump_TakesItsCompanionTextWithIt()
    {
        CrashHandler.MaxDumpFiles = 3;
        for (var i = 0; i < 6; i++) CreateDump(i);

        CrashHandler.RotateOldDumps();

        Assert.Equal(
            [
                "Lhamiel_test_00.dmp", "Lhamiel_test_00.txt",
                "Lhamiel_test_04.dmp", "Lhamiel_test_04.txt",
                "Lhamiel_test_05.dmp", "Lhamiel_test_05.txt",
            ],
            RemainingFiles());
    }

    [Fact]
    public void ADumpWithoutACompanionText_IsDeletedAsWell()
    {
        CrashHandler.MaxDumpFiles = 3;
        for (var i = 0; i < 4; i++) CreateDump(i, withText: false);

        CrashHandler.RotateOldDumps();

        Assert.Equal(
            ["Lhamiel_test_00.dmp", "Lhamiel_test_02.dmp", "Lhamiel_test_03.dmp"],
            RemainingFiles());
    }

    [Fact]
    public void FilesThatAreNotDumps_AreNeverDeleted()
    {
        CrashHandler.MaxDumpFiles = 2;
        for (var i = 0; i < 4; i++) CreateDump(i, withText: false);
        File.WriteAllText(Path.Combine(DumpDirectory, "notes.log"), "keep");
        File.WriteAllText(Path.Combine(DumpDirectory, "orphan.txt"), "keep");

        CrashHandler.RotateOldDumps();

        Assert.Equal(
            ["Lhamiel_test_00.dmp", "Lhamiel_test_03.dmp", "notes.log", "orphan.txt"],
            RemainingFiles());
    }

    [Fact]
    public void AMaximumOfOne_KeepsOnlyTheOldestDump()
    {
        CrashHandler.MaxDumpFiles = 1;
        for (var i = 0; i < 3; i++) CreateDump(i, withText: false);

        CrashHandler.RotateOldDumps();

        Assert.Equal(["Lhamiel_test_00.dmp"], RemainingDumps());
    }

    [Fact]
    public void ALockedDump_DoesNotStopTheOthersFromBeingDeleted()
    {
        CrashHandler.MaxDumpFiles = 3;
        for (var i = 0; i < 6; i++) CreateDump(i);
        using var hold = new FileStream(
            Path.Combine(DumpDirectory, "Lhamiel_test_02.dmp"), FileMode.Open, FileAccess.Read, FileShare.None);

        CrashHandler.RotateOldDumps();

        Assert.Equal(
            [
                "Lhamiel_test_00.dmp", "Lhamiel_test_00.txt",
                "Lhamiel_test_02.dmp", "Lhamiel_test_02.txt",
                "Lhamiel_test_04.dmp", "Lhamiel_test_04.txt",
                "Lhamiel_test_05.dmp", "Lhamiel_test_05.txt",
            ],
            RemainingFiles());
    }
}

/// <summary>
/// 子プロセスを対象に、例外なし・例外ありの 2 通りでミニダンプを 1 回ずつ書き出し、結果を読み取り専用で共有する。
/// ダンプの書き出し（DbgHelp）は 1 回 40〜60 ms かかるため、検証ごとに書き直さない。
/// 自プロセスへの MiniDumpWriteDump は全スレッドをサスペンドするため、xUnit の並列実行中に他テストのスレッドが
/// ヒープロック/ローダーロックを握ったままサスペンドされると DbgHelp がデッドロックし、テストプロセス全体が
/// 無期限ハングする（実機 dump で確認済み）。テストでは必ず子プロセスを対象にする。
/// </summary>
public sealed class WrittenMiniDumps : IDisposable
{
    private readonly string _originalDumpDirectory = CrashHandler.DumpDirectory;
    private readonly TestDirectory _temp = TestDirectory.Create("CrashHandlerDumps");

    /// <summary>ダンプ先。書き出す前は存在しない（自動作成の確認にも使う）。</summary>
    public string DumpDirectory { get; }

    public string? WithoutException { get; }

    public string? WithException { get; }

    public WrittenMiniDumps()
    {
        DumpDirectory = Path.Combine(_temp.Path, "dumps");
        CrashHandler.DumpDirectory = DumpDirectory;
        try
        {
            using var target = StartTarget();
            try
            {
                WithoutException = WriteDumpWithRetry(target, null);
                WithException = WriteDumpWithRetry(
                    target, new InvalidOperationException("abc", new Exception("secret-in-inner")));
            }
            finally
            {
                Kill(target);
            }
        }
        finally
        {
            CrashHandler.DumpDirectory = _originalDumpDirectory;
        }
    }

    public void Dispose() => _temp.Dispose();

    private static Process StartTarget()
    {
        var psi = new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        var process = Process.Start(psi)!;

        // Process.Start 直後はプロセス初期化 (ntdll/モジュールロード) 完了前のことがあり、
        // その瞬間の MiniDumpWriteDump は ERROR_PARTIAL_COPY で失敗する (CI で再現)。
        // モジュール列挙が通る = 初期化完了とみなして待つ。
        for (var i = 0; i < 100; i++)
        {
            try
            {
                _ = process.Modules;
                break;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Thread.Sleep(20);
            }
            catch (InvalidOperationException)
            {
                break; // 既に終了している場合はダンプ側の失敗として顕在化させる
            }
        }
        return process;
    }

    /// <summary>
    /// 初期化タイミング起因の一過性失敗 (ERROR_PARTIAL_COPY 等) を吸収するリトライ付きダンプ。
    /// 本物の失敗 (アクセス拒否・対象消滅など) は全試行が失敗して null が返る。
    /// </summary>
    private static string? WriteDumpWithRetry(Process target, Exception? triggerException)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var path = CrashHandler.WriteMiniDump(target, triggerException);
            if (path is not null)
                return path;
            Thread.Sleep(100);
        }
        return null;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(); // ping.exe は子プロセスを持たない。木ごとの終了は列挙に 20 ms 以上かかる。
        }
        catch
        {
            // ベストエフォート（既に終了済みなど）
        }
    }
}

/// <summary>
/// <see cref="CrashHandler.WriteMiniDump(Process, Exception?)"/> の成功経路のテスト。
/// 書き出しは <see cref="WrittenMiniDumps"/> が 1 回だけ行い、ここは結果のファイルを検証する。
/// </summary>
[Collection("CrashHandler")]
public sealed class CrashHandlerWriteMiniDumpTests(WrittenMiniDumps dumps) : IClassFixture<WrittenMiniDumps>
{
    private string CompanionTextOf(string? dumpPath) => File.ReadAllText(Path.ChangeExtension(dumpPath!, ".txt"));

    [Fact]
    public void ADump_IsWrittenIntoTheDumpDirectoryWhichIsCreatedOnDemand() =>
        Assert.Equal(dumps.DumpDirectory, Path.GetDirectoryName(dumps.WithoutException));

    [Fact]
    public void ADump_IsNotEmpty() =>
        Assert.True(new FileInfo(dumps.WithoutException!).Length > 0);

    [Fact]
    public void WithoutAnException_NoCompanionTextIsWritten() =>
        Assert.False(File.Exists(Path.ChangeExtension(dumps.WithoutException!, ".txt")));

    [Fact]
    public void WithAnException_TheCompanionTextStartsWithATimestamp()
    {
        var firstLine = CompanionTextOf(dumps.WithException).Split('\n')[0];

        Assert.True(
            DateTimeOffset.TryParseExact(
                firstLine["Timestamp: ".Length..], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            firstLine);
    }

    [Fact]
    public void WithAnException_TheCompanionTextHoldsTheSummaryWithoutMessages()
    {
        var text = CompanionTextOf(dumps.WithException);

        Assert.Equal(
            "Exception: System.InvalidOperationException (HResult=0x80131509)\n"
                + "\nInnerException: System.Exception (HResult=0x80131500)\n",
            text[(text.IndexOf('\n') + 1)..]);
    }
}

/// <summary><see cref="CrashHandler.WriteMiniDump(Process, Exception?)"/> の失敗経路のテスト（null を返し、ダンプを残さない）。</summary>
[Collection("CrashHandler")]
public sealed class CrashHandlerWriteMiniDumpFailureTests : CrashHandlerDumpDirectoryTestBase
{
    [Fact]
    public void WhenTheDumpDirectoryCannotBeCreated_ReturnsNull()
    {
        // ダンプ先の親がファイルなら CreateDirectory が失敗する（対象プロセスには触れる前に失敗するので自プロセスでよい）。
        var file = Path.Combine(TempPath, "not-a-directory");
        File.WriteAllText(file, "x");
        CrashHandler.DumpDirectory = Path.Combine(file, "dumps");
        using var self = Process.GetCurrentProcess();

        Assert.Null(CrashHandler.WriteMiniDump(self));
    }

    [Fact]
    public void WhenTheProcessHasAlreadyExited_ReturnsNullAndLeavesNoDumpFileBehind()
    {
        using var exited = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c exit 0")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        exited.WaitForExit();

        var path = CrashHandler.WriteMiniDump(exited);

        Assert.Null(path);
        Assert.Empty(Directory.GetFiles(DumpDirectory));
    }
}

/// <summary><see cref="CrashHandler.HandleUnobservedTaskException"/> のテスト。</summary>
[Collection("CrashHandler")]
public sealed class CrashHandlerUnobservedTaskExceptionTests : CrashHandlerDumpDirectoryTestBase
{
    private static UnobservedTaskExceptionEventArgs Args() =>
        new(new AggregateException(new InvalidOperationException("abc")));

    [Fact]
    public void AnUnobservedTaskException_IsMarkedObserved()
    {
        var args = Args();

        CrashHandler.HandleUnobservedTaskException(null, args);

        Assert.True(args.Observed);
    }

    [Fact]
    public void AnUnobservedTaskException_WritesNoDump()
    {
        // 継続するプロセスでは自己ダンプによるロック待ちを起こさない。
        CrashHandler.HandleUnobservedTaskException(null, Args());

        Assert.False(Directory.Exists(DumpDirectory));
    }
}
