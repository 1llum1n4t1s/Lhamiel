using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="UpdateChecker.CheckAndDownloadAsync"/> のテスト。
/// テストホストでは Velopack の <c>VelopackApp.Build().Run()</c>（アプリの Program.Main が呼ぶ）が走らず、
/// <c>UpdateManager</c> の構築が「VelopackLocator が未設定」で失敗する。この失敗は例外を外へ出さず Error 結果に変える
/// 経路として決定的に動く。<c>UpdateManager</c> はメソッド内で組み立てていて更新元を差し替えられないため、
/// NotInstalled / NoUpdate / Downloaded / タイムアウトの各結果と、キャンセルの再スローはここでは確かめられない。
/// </summary>
public sealed class UpdateCheckerTests
{
    private sealed class RecordingProgress : IProgress<string>
    {
        public List<string> Reports { get; } = [];

        public void Report(string value) => Reports.Add(value);
    }

    [Fact]
    public async Task AFailureBuildingTheUpdateManager_ReturnsAnErrorResultWithoutThrowing()
    {
        var result = await UpdateChecker.CheckAndDownloadAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            new UpdateChecker.CheckResult(
                UpdateChecker.UpdateResult.Error, null, null, App.Text("Update.CheckError")),
            result);
    }

    [Fact]
    public async Task AFailureBuildingTheUpdateManager_ReportsNoStatusToTheCaller()
    {
        var progress = new RecordingProgress();

        await UpdateChecker.CheckAndDownloadAsync(progress, TestContext.Current.CancellationToken);

        Assert.Empty(progress.Reports);
    }
}
