using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="AcrylicFallbackHelper.ShouldUseOpaqueBackgroundCore"/>（不透明背景フォールバックの判定）のテスト。
/// Windows は透過効果 OFF / リモートセッションでも AcrylicBlur を「適用済み」と報告するため、
/// OS 状態による補正が正しく効くことを確認する。OS・ウィンドウに触れる周辺は判定から分離済みで、ここは純粋関数だけを扱う。
/// </summary>
public sealed class AcrylicFallbackHelperTests
{
    [Fact]
    public void AcrylicNotGranted_FallsBackOnAnyPlatform() =>
        Assert.True(AcrylicFallbackHelper.ShouldUseOpaqueBackgroundCore(
            acrylicGranted: false, isWindows: true, isRemoteSession: false, transparencyEnabled: true));

    [Fact]
    public void AcrylicGrantedOnALocalWindowsWithTransparencyOn_KeepsAcrylic() =>
        Assert.False(AcrylicFallbackHelper.ShouldUseOpaqueBackgroundCore(
            acrylicGranted: true, isWindows: true, isRemoteSession: false, transparencyEnabled: true));

    [Fact]
    public void AcrylicGrantedButTransparencyOff_FallsBack() =>
        // ライトテーマ灰色化対策の本丸。
        Assert.True(AcrylicFallbackHelper.ShouldUseOpaqueBackgroundCore(
            acrylicGranted: true, isWindows: true, isRemoteSession: false, transparencyEnabled: false));

    [Fact]
    public void AcrylicGrantedInARemoteSession_FallsBack() =>
        Assert.True(AcrylicFallbackHelper.ShouldUseOpaqueBackgroundCore(
            acrylicGranted: true, isWindows: true, isRemoteSession: true, transparencyEnabled: true));
}
