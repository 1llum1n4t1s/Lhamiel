using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="CompressionPasswordSession"/> の DPAPI ラッパに対するテスト。
/// Windows 限定の機能 (<c>ProtectedData</c> は Windows API) なので非 Windows ではスキップする。
/// </summary>
public class CompressionPasswordSessionTests
{
    [Fact]
    public void Protect_TooLongPlaintext_Throws()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        var overflow = new string('a', CompressionPasswordSession.MaxPlaintextLength + 1);

        var ex = Assert.Throws<ArgumentException>(() => CompressionPasswordSession.Protect(overflow));

        Assert.Equal(
            $"Password too long (max {CompressionPasswordSession.MaxPlaintextLength} chars, got {CompressionPasswordSession.MaxPlaintextLength + 1}). (Parameter 'plaintext')",
            ex.Message);
    }

    [Theory]
    [InlineData("日本語パスワード", TestDisplayName = "Japanese")]
    [InlineData("🔐🗝️絵文字パスワード", TestDisplayName = "emoji")]
    public void ProtectThenUnprotect_RoundTrip_ReturnsSamePlaintext(string plaintext)
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");

        var recovered = CompressionPasswordSession.TryUnprotect(CompressionPasswordSession.Protect(plaintext));

        Assert.Equal(plaintext, recovered);
    }

    [Fact]
    public void ProtectThenUnprotect_AtMaxLength_ReturnsSamePlaintext()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        var maxLen = new string('x', CompressionPasswordSession.MaxPlaintextLength);

        var recovered = CompressionPasswordSession.TryUnprotect(CompressionPasswordSession.Protect(maxLen));

        Assert.Equal(maxLen, recovered);
    }

    [Fact]
    public void TryUnprotect_NullCiphertext_ReturnsNull()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");

        Assert.Null(CompressionPasswordSession.TryUnprotect(null));
    }

    [Fact]
    public void TryUnprotect_EmptyCiphertext_ReturnsNull()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");

        Assert.Null(CompressionPasswordSession.TryUnprotect([]));
    }

    [Fact]
    public void TryUnprotect_GarbageCiphertext_ReturnsNullWithoutThrowing()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        // 意図的に壊れたバイト列 → CryptographicException が内部で握り潰されて null が返る
        var garbage = new byte[64];
        for (var i = 0; i < garbage.Length; i++) garbage[i] = (byte)(i * 7 + 13);

        Assert.Null(CompressionPasswordSession.TryUnprotect(garbage));
    }
}
