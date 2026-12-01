using System.IO.Pipes;
using System.Threading.Channels;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// IpcService の Named Pipe 通信テスト。送受信とサーバーの異常系は、実際のパイプだけが証明できるため実パイプで確かめる。
/// <para>
/// パイプ名はテストごとの GUID 付き（<see cref="_pipeName"/>）で、実行中の製品インスタンスや他のテストへ流れない。
/// </para>
/// <para>
/// 未テスト: 接続総タイムアウト（2 秒）・サーバーの読み取りタイムアウト（1.5 秒）・WaitForPipeDrain の上限は、
/// 本番の定数が固定で差し替える口がなく、実時間の待機が要るため。
/// </para>
/// </summary>
[Collection("Sequential")]
public class IpcServiceTests
{
    private const int TestTimeoutMs = 10_000;

    /// <summary>サーバーが 1 リクエストで読む JSON の上限（バイト）。IpcService.MaxRequestJsonBytes と同じ 1 MiB。</summary>
    private const int MaxRequestJsonBytes = 1024 * 1024;

    private readonly string _pipeName = $"Lhamiel.Tests.Ipc.{Guid.NewGuid():N}";

    /// <summary>テスト用のサーバー。受信した引数を順に取り出せる。引数が ["boom"] のときは受信ハンドラーが例外を投げる。</summary>
    private sealed class TestServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new(TestTimeoutMs);
        private readonly Channel<string[]> _received = Channel.CreateUnbounded<string[]>();

        public TestServer(string pipeName)
        {
            Completion = Task.Run(() => IpcService.StartServerAsync(args =>
            {
                if (args is ["boom"])
                    throw new InvalidOperationException("handler failure");
                _received.Writer.TryWrite(args);
            }, pipeName, _cts.Token));
        }

        public CancellationToken Token => _cts.Token;

        public Task Completion { get; }

        public async Task<string[]> NextAsync() => await _received.Reader.ReadAsync(_cts.Token);

        public Task CancelAsync() => _cts.CancelAsync();

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try { await Completion; } catch (OperationCanceledException) { }
            _cts.Dispose();
        }
    }

    private Task<bool> SendAsync(string[] args, CancellationToken cancellationToken) =>
        IpcService.SendArgsToExistingInstanceAsync(args, _pipeName, cancellationToken);

    /// <summary>引数 1 つの JSON 配列 <c>["aaa…"]</c> を、ちょうど <paramref name="totalBytes"/> バイトで作る。</summary>
    private static string RequestJson(int totalBytes) => $"[\"{new string('a', totalBytes - 4)}\"]";

    /// <summary>JSON の組み立てを通さず、生のバイト列をそのまま送る。</summary>
    private async Task SendRawAsync(byte[] payload, CancellationToken cancellationToken)
    {
        using var client = new NamedPipeClientStream(
            ".", _pipeName, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(TestTimeoutMs, cancellationToken);
        await client.WriteAsync(payload, cancellationToken);
    }

    // === SendArgsToExistingInstanceAsync / StartServerAsync の往復 ===

    [Fact]
    public async Task SendAndReceive_ASelectionTokenIsExpandedToTheWholeBatch()
    {
        var token = Guid.NewGuid().ToString("N");
        var path = ShellSelectionFile.GetPath(token);
        var paths = Enumerable.Range(0, 2000).Select(i => $@"C:\日本語の選択\file {i}.txt").ToArray();
        await using var server = new TestServer(_pipeName);
        try
        {
            File.WriteAllBytes(path, System.Text.Encoding.Unicode.GetBytes(string.Join('\0', paths) + '\0'));

            var sent = await SendAsync(["--compress", ShellSelectionFile.Argument, token], server.Token);

            Assert.True(sent);
            Assert.Equal(paths, App.ParseCommandLineArgs(await server.NextAsync()).FilePaths);
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SendAndReceive_NoArguments()
    {
        await using var server = new TestServer(_pipeName);

        var sent = await SendAsync([], server.Token);

        Assert.True(sent);
        Assert.Empty(await server.NextAsync());
    }

    [Fact]
    public async Task SendAndReceive_NonAsciiArguments()
    {
        await using var server = new TestServer(_pipeName);
        string[] args = [@"C:\test\file.zip", "--extract", @"C:\テスト\ファイル.zip", "日本語パス", "émojis🎉"];

        await SendAsync(args, server.Token);

        Assert.Equal(args, await server.NextAsync());
    }

    [Fact]
    public async Task SendAndReceive_ThreeSendsInARow()
    {
        await using var server = new TestServer(_pipeName);

        var sent = new[]
        {
            await SendAsync(["file0.zip"], server.Token),
            await SendAsync(["file1.zip"], server.Token),
            await SendAsync(["file2.zip"], server.Token),
        };

        Assert.Equal([true, true, true], sent);
        Assert.Equal(
            new[] { new[] { "file0.zip" }, new[] { "file1.zip" }, new[] { "file2.zip" } },
            new[] { await server.NextAsync(), await server.NextAsync(), await server.NextAsync() });
    }

    // === SendArgsToExistingInstanceAsync ===

    [Fact]
    public async Task SendArgs_NoServerAndACancellationWhileConnecting()
    {
        // 本番の接続総タイムアウト（2 秒）は待たず、接続待ちの最中にキャンセルして false になることを確かめる。
        using var cts = new CancellationTokenSource(50);

        var sent = await SendAsync(["test.zip"], cts.Token);

        Assert.False(sent);
    }

    [Fact]
    public async Task SendArgs_ACancelledTokenBeforeTheCall()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var sent = await SendAsync(["test.zip"], cts.Token);

        Assert.False(sent);
    }

    [Fact]
    public async Task SendArgs_APayloadOverTheLimit_IsNotSentAndTheServerKeepsServing()
    {
        // クライアントは 1 MiB を超える JSON を送らず false を返す（サーバー側で破棄される送信を成功扱いにしない）。
        await using var server = new TestServer(_pipeName);
        var oversized = new string('a', 1024 * 1024);

        var oversizedSent = await SendAsync([oversized], server.Token);
        var afterSent = await SendAsync(["after"], server.Token);

        Assert.Equal((false, true), (oversizedSent, afterSent));
        Assert.Equal(["after"], await server.NextAsync());
    }

    [Fact]
    public async Task SendArgs_ReportsTheServerProcessIdOnConnect()
    {
        await using var server = new TestServer(_pipeName);
        uint? reportedPid = null;

        await IpcService.SendArgsToExistingInstanceAsync(["a.zip"], _pipeName, server.Token, pid => reportedPid = pid);

        Assert.Equal((uint)Environment.ProcessId, reportedPid);
    }

    // === StartServerAsync ===

    [Fact]
    public async Task StartServer_MalformedJson_IsDiscardedAndTheServerKeepsServing()
    {
        await using var server = new TestServer(_pipeName);
        await SendRawAsync("{not json"u8.ToArray(), server.Token);

        await SendAsync(["after"], server.Token);

        Assert.Equal(["after"], await server.NextAsync());
    }

    [Fact]
    public async Task StartServer_ARequestOneByteOverTheLimit_IsDiscardedAndTheServerKeepsServing()
    {
        // 先頭の 1 MiB は完全な JSON 配列。上限を 1 バイト超える末尾の空白があるときだけ、サーバーは破棄する。
        // 破棄しなければ、先頭の 1 MiB が読み取り済みの引数として受信ハンドラーに届く。
        await using var server = new TestServer(_pipeName);
        var json = RequestJson(MaxRequestJsonBytes) + " ";
        await SendRawAsync(System.Text.Encoding.UTF8.GetBytes(json), server.Token);

        await SendAsync(["after"], server.Token);

        Assert.Equal(["after"], await server.NextAsync());
    }

    [Fact]
    public async Task SendAndReceive_ARequestExactlyAtTheLimit()
    {
        await using var server = new TestServer(_pipeName);
        // 送信側は整形付き JSON にするため、空文字列 1 つの JSON の長さを引いて、ちょうど上限のバイト数にする。
        var emptyArgumentBytes = System.Text.Encoding.UTF8.GetByteCount(
            System.Text.Json.JsonSerializer.Serialize([""], AppJsonContext.Default.StringArray));
        var argument = new string('a', MaxRequestJsonBytes - emptyArgumentBytes);

        var sent = await SendAsync([argument], server.Token);

        Assert.True(sent);
        Assert.Equal([argument], await server.NextAsync());
    }

    [Fact]
    public async Task StartServer_ANullElement_IsDiscardedAndTheServerKeepsServing()
    {
        // JSON の配列要素は null を許すが、CLI 引数の契約では受け付けない。
        await using var server = new TestServer(_pipeName);
        await SendRawAsync("[\"a.zip\",null]"u8.ToArray(), server.Token);

        await SendAsync(["after"], server.Token);

        Assert.Equal(["after"], await server.NextAsync());
    }

    [Fact]
    public async Task StartServer_AThrowingHandler_DoesNotStopTheServer()
    {
        await using var server = new TestServer(_pipeName);
        await SendAsync(["boom"], server.Token);

        await SendAsync(["after"], server.Token);

        Assert.Equal(["after"], await server.NextAsync());
    }

    [Fact]
    public async Task StartServer_ACancellationWhileWaiting_CompletesTheTask()
    {
        await using var server = new TestServer(_pipeName);

        await server.CancelAsync();
        await server.Completion.WaitAsync(TimeSpan.FromMilliseconds(TestTimeoutMs));

        Assert.True(server.Completion.IsCompletedSuccessfully);
    }
}
