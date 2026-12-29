using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="CompressionOutputRegistry"/> の後始末の失敗と退避名のテスト。
/// 登録簿（隔離した AppData）を全圧縮テストと共有するので、[Collection("Sequential")] で排他実行する。
/// </summary>
[Collection("Sequential")]
public sealed class CompressionOutputRegistryTests : IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("lhamiel_registry");
    private static string RegistryDirectory => Path.Combine(Settings.AppDataDirectory, "compression-outputs");

    public void Dispose() => _temp.Dispose();

    private IDisposable Register() => CompressionOutputRegistry.Register(
        [CompressionOutputRegistry.Plan.Create(Path.Combine(_temp.Path, "out.zip"))], TestContext.Current.CancellationToken);

    private static Task ReleaseLater(FileStream handle) => Task.Delay(150, TestContext.Current.CancellationToken)
        .ContinueWith(_ => handle.Dispose(), TaskScheduler.Default);

    private static string[] Leases() => Directory.GetFiles(RegistryDirectory, "*.lease");

    [Fact]
    public void ABrokenRegistryDoesNotFailTheDisposalOfAPublishedOutput()
    {
        var state = Path.Combine(RegistryDirectory, "state.bin");
        var before = Directory.Exists(RegistryDirectory) ? Leases() : [];
        var registration = Register();
        var lease = Assert.Single(Leases().Except(before));
        File.WriteAllBytes(state, [1, 2]);
        try
        {
            registration.Dispose();

            Assert.False(File.Exists(lease));
        }
        finally { File.Delete(state); }
    }

    [Fact]
    public async Task ABrieflyLockedLeaseIsDeletedByRetrying()
    {
        var before = Directory.Exists(RegistryDirectory) ? Leases() : [];
        var registration = Register();
        var lease = Assert.Single(Leases().Except(before));
        var release = ReleaseLater(new FileStream(lease, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));

        registration.Dispose();
        await release;

        Assert.False(File.Exists(lease));
    }

    /// <summary>消せない古い payload と参照の無い lease は登録を失敗させず、次の書き込みで回収する。</summary>
    [Fact]
    public void LeftoversThatCannotBeDeletedAreCollectedByALaterWrite()
    {
        Directory.CreateDirectory(RegistryDirectory);
        var payload = Path.Combine(RegistryDirectory, $"{Guid.NewGuid():N}.payload");
        var lease = Path.Combine(RegistryDirectory, $"{Guid.NewGuid():N}.lease");
        File.WriteAllText(payload, "stale");
        File.WriteAllText(lease, "");
        using (new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.None))
            Register().Dispose();
        Assert.True(File.Exists(payload));

        Register().Dispose();

        Assert.False(File.Exists(payload));
        Assert.False(File.Exists(lease));
    }

    [Fact]
    public void ALeaseThatCannotBeOpenedIsTreatedAsAlive()
    {
        Directory.CreateDirectory(RegistryDirectory);
        var id = Guid.NewGuid().ToString("N");
        var state = Path.Combine(RegistryDirectory, "state.bin");
        var lease = Directory.CreateDirectory(Path.Combine(RegistryDirectory, id + ".lease")).FullName;
        using (var writer = new BinaryWriter(File.Create(state)))
        {
            writer.Write(2);
            writer.Write(1);
            writer.Write(id);
            writer.Write(0);
        }
        try
        {
            Register().Dispose();

            using var reader = new BinaryReader(File.OpenRead(state));
            Assert.Equal((2, 1, id), (reader.ReadInt32(), reader.ReadInt32(), reader.ReadString()));
        }
        finally
        {
            File.Delete(state);
            Directory.Delete(lease);
        }
    }

    [Fact]
    public void AnExistingOutputWithAVeryLongNameCanBeBackedUp()
    {
        var path = Path.Combine(_temp.Path, new string('a', 230) + ".zip");
        File.WriteAllText(path, "old");

        var plan = CompressionOutputRegistry.Plan.Create(path);
        File.Move(path, plan.BackupPath);

        Assert.Equal(_temp.Path, Path.GetDirectoryName(plan.BackupPath));
        Assert.StartsWith(".lhamiel-bak-", Path.GetFileName(plan.BackupPath));
    }
}
