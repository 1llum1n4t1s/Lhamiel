namespace Lhamiel.Util;

/// <summary>
/// 失敗して元の項目が退避名のまま残ったことを、元の失敗と退避先の組で伝える。
/// 退避先のパスは分類に使う本文へ混ぜない。IOException にしないのは、再試行や型ごとの変換に取られないため。
/// </summary>
internal sealed class RetainedBackupException(Exception cause, IReadOnlyList<string> retainedBackups)
    : Exception(cause.Message, cause)
{
    public IReadOnlyList<string> RetainedBackups { get; } = [.. retainedBackups];

    /// <summary>利用者向けの文章の後ろに、退避先の案内を足す。</summary>
    public string AppendLocations(string message)
    {
        string[] lines = [message.TrimEnd(), App.Text("Error.OriginalKeptAt"), .. RetainedBackups];
        return string.Join(Environment.NewLine, lines.Where(line => line.Length > 0));
    }
}
