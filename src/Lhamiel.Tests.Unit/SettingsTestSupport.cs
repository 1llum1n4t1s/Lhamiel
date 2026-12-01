using Lhamiel.Util;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// Settings / SettingsManager のテストが共有する補助。<see cref="Settings"/> の公開プロパティを全部まとめて扱うので、
/// プロパティを足したときに、既定値・リセット・巻き戻し・回収の網羅漏れがテストで見つかる。
/// </summary>
internal static class SettingsTestSupport
{
    internal static SettingsLoadResult Result(Settings settings, SettingsLoadStatus status, Exception? error = null)
        => new(settings, status, error);

    internal static SettingsLoadResult Loaded() => Result(new Settings(), SettingsLoadStatus.Loaded);

    internal static SettingsLoadResult Unreadable()
        => Result(new Settings(), SettingsLoadStatus.Unreadable, new IOException("locked: C:\\Users\\someone\\settings.json"));

    /// <summary>保存先に書いた設定を覚える fake。</summary>
    internal sealed class RecordingSave
    {
        public List<Settings> Saved { get; } = [];

        public void Save(Settings settings) => Saved.Add(settings);
    }

    /// <summary>設定プロパティそれぞれを既定値と異なる値へ変える（網羅漏れを検出するため、書き込める全プロパティを対象にする）。</summary>
    internal static void ChangeEveryProperty(Settings settings)
    {
        foreach (var property in typeof(Settings).GetProperties())
        {
            if (!property.CanWrite || property.GetIndexParameters().Length > 0)
                continue;

            object? changed = property.GetValue(settings) switch
            {
                string s => s + "-changed",
                bool b => !b,
                int i => i + 1,
                string[] => new[] { "changed-1", "changed-2" },
                byte[] => new byte[] { 9, 8, 7 },
                null when property.PropertyType == typeof(byte[]) => new byte[] { 9, 8, 7 },
                Enum e => Enum.GetValues(e.GetType()).Cast<object>().First(v => !v.Equals(e)),
                _ => throw new NotSupportedException($"未対応の設定プロパティ型: {property.Name} ({property.PropertyType})"),
            };
            property.SetValue(settings, changed);
        }
    }

    /// <summary>読める公開プロパティを「名前 → 文字列」で全部並べる（配列は <c>|</c> 区切り、バイト列は16進、null は <c>(null)</c>）。</summary>
    internal static Dictionary<string, string> Describe(Settings settings)
        => typeof(Settings).GetProperties()
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToDictionary(
                p => p.Name,
                p => p.GetValue(settings) switch
                {
                    string[] array => string.Join("|", array),
                    byte[] bytes => Convert.ToHexString(bytes),
                    var value => value?.ToString() ?? "(null)",
                });
}
