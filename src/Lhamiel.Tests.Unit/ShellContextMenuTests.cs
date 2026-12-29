using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Lhamiel.Util;
using Microsoft.Win32;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// エクスプローラー右クリックメニュー登録のテスト。
/// レジストリは HKCU 配下の GUID で一意化したテスト用の根にだけ書き、実際の Software\Classes には触れない。
/// パッケージの配置・照合・COM 能力確認のネイティブ呼び出しは引数のデリゲートで差し替える。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ShellContextMenuTests : IDisposable
{
    private const string AppPath = @"C:\Program Files\Lhamiel\Lhamiel.exe";
    private const int EFail = unchecked((int)0x80004005);
    private const int ENoInterface = unchecked((int)0x80004002);

    private readonly string _testRootPath = $@"Software\Lhamiel.Tests\ShellContextMenu\{Guid.NewGuid():N}";
    private readonly List<string> _artifactDirectories = [];

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_testRootPath, throwOnMissingSubKey: false);
        foreach (var directory in _artifactDirectories.Where(Directory.Exists))
            Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void Register_ExtractOnly_AddsExtractVerbForFilesOnly()
    {
        Register(AppPath, extractEnabled: true, compressEnabled: false);

        AssertVerb("*", AppPath, ContextMenuOperation.Extract);
        Assert.False(VerbExists("Directory", ContextMenuOperation.Extract));
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        Assert.False(VerbExists("Directory", ContextMenuOperation.Compress));
    }

    [Fact]
    public void Register_CompressOnly_AddsCompressVerbForFilesAndDirectories()
    {
        Register(AppPath, extractEnabled: false, compressEnabled: true);

        AssertVerb("*", AppPath, ContextMenuOperation.Compress);
        AssertVerb("Directory", AppPath, ContextMenuOperation.Compress);
        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        Assert.False(VerbExists("Directory", ContextMenuOperation.Extract));
    }

    [Fact]
    public void Register_WhenPreviousNamedVerbsExist_ReplacesThemWithCommandGuidVerbs()
    {
        foreach (var path in new[]
        {
            $@"{_testRootPath}\*\shell\Lhamiel.Extract",
            $@"{_testRootPath}\*\shell\Lhamiel.Compress",
            $@"{_testRootPath}\Directory\shell\Lhamiel.Compress",
        })
        {
            Registry.CurrentUser.CreateSubKey(path).Dispose();
        }

        Register(AppPath, extractEnabled: true, compressEnabled: true);

        Assert.False(KeyExists($@"{_testRootPath}\*\shell\Lhamiel.Extract"));
        Assert.False(KeyExists($@"{_testRootPath}\*\shell\Lhamiel.Compress"));
        Assert.False(KeyExists($@"{_testRootPath}\Directory\shell\Lhamiel.Compress"));
        AssertVerb("*", AppPath, ContextMenuOperation.Extract);
    }

    [Fact]
    public void Unregister_RemovesNewAndLegacyLhamielVerbs()
    {
        Register(AppPath, extractEnabled: true, compressEnabled: true);
        Registry.CurrentUser.CreateSubKey(ShellContextMenu.BuildLegacyVerbPath(_testRootPath, "*")).Dispose();

        ShellContextMenu.Unregister(Registry.CurrentUser, _testRootPath);

        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        Assert.False(KeyExists(ShellContextMenu.BuildLegacyVerbPath(_testRootPath, "*")));
    }

    [Fact]
    public void ApplyRegistration_OnWindows11_RegistersSparsePackageAndWritesIndependentState()
    {
        var appPath = CreateModernAppPath();
        var applicationDirectory = Path.GetDirectoryName(appPath)!;
        (string ExtensionPath, string PackageUri, string ExternalLocationUri)? invocation = null;
        Register(appPath, extractEnabled: true, compressEnabled: true);
        Registry.CurrentUser.CreateSubKey(ShellContextMenu.BuildLegacyVerbPath(_testRootPath, "*")).Dispose();
        Registry.CurrentUser.CreateSubKey(ShellContextMenu.BuildLegacyVerbPath(_testRootPath, "Directory")).Dispose();

        Apply(appPath, extract: true, compress: false, register: (extensionPath, packageUri, externalLocationUri) =>
        {
            invocation = (extensionPath, packageUri, externalLocationUri);
            return 0;
        });

        Assert.Equal(
            (Path.Combine(applicationDirectory, ShellContextMenu.ShellExtensionFileName),
                new Uri(Path.Combine(applicationDirectory, ShellContextMenu.ModernPackageFileName)).AbsoluteUri,
                new Uri(applicationDirectory + Path.DirectorySeparatorChar).AbsoluteUri),
            invocation);
        AssertVerb("*", appPath, ContextMenuOperation.Extract, useSelectionHandler: true);
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        Assert.False(VerbExists("Directory", ContextMenuOperation.Compress));
        Assert.False(KeyExists(ShellContextMenu.BuildLegacyVerbPath(_testRootPath, "*")));
        Assert.False(KeyExists(ShellContextMenu.BuildLegacyVerbPath(_testRootPath, "Directory")));
        AssertState(extractEnabled: true, compressEnabled: false);
    }

    [Fact]
    public void ApplyRegistration_WhenModernArtifactsAreMissing_FallsBackToEnabledLegacyVerbs()
    {
        var appPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Lhamiel.exe");

        Apply(appPath, extract: false, compress: true,
            register: (_, _, _) => throw new InvalidOperationException("配布物が無い場合は呼ばれません。"));

        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        AssertVerb("*", appPath, ContextMenuOperation.Compress);
        AssertVerb("Directory", appPath, ContextMenuOperation.Compress);
        AssertState(extractEnabled: false, compressEnabled: true);
    }

    [Fact]
    public void ApplyRegistration_WhenModernMenuIsNotPreferred_UsesLegacyVerbsWithoutRegisteringPackage()
    {
        var appPath = CreateModernAppPath();

        Apply(appPath, extract: true, compress: false, preferModernMenu: false,
            register: (_, _, _) => throw new InvalidOperationException("モダンメニュー非対応では呼ばれません。"));

        AssertVerb("*", appPath, ContextMenuOperation.Extract);
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        AssertState(extractEnabled: true, compressEnabled: false);
    }

    [Fact]
    public void ApplyRegistration_WhenBothDisabled_KeepsSparsePackageAndWritesDisabledState()
    {
        SeedPublishedState(AppPath, extractEnabled: true, compressEnabled: true);

        Apply(AppPath, extract: false, compress: false,
            register: (_, _, _) => throw new InvalidOperationException("登録処理は呼ばれません。"));

        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        AssertState(extractEnabled: false, compressEnabled: false);
    }

    [Fact]
    public void ApplyRegistration_WhenModernRegistrationFails_PreservesPreviousPublishedState()
    {
        var appPath = CreateModernAppPath();
        SeedPublishedState(appPath, extractEnabled: false, compressEnabled: true);

        AssertThrowsHResult(EFail, () => Apply(appPath, extract: true, compress: false, register: (_, _, _) => EFail));

        AssertState(extractEnabled: false, compressEnabled: true);
        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        AssertVerb("*", appPath, ContextMenuOperation.Compress);
        AssertVerb("Directory", appPath, ContextMenuOperation.Compress);
    }

    [Fact]
    public void ApplyRegistration_WhenPackageRemovalIsPending_PreservesPreviousPublishedState()
    {
        var appPath = CreateModernAppPath();
        SeedPublishedState(appPath, extractEnabled: true, compressEnabled: true);

        AssertThrowsHResult(
            ShellContextMenu.PackagePendingRemovalHResult,
            () => Apply(appPath, extract: true, compress: false,
                register: (_, _, _) => ShellContextMenu.PackagePendingRemovalHResult));

        AssertVerb("*", appPath, ContextMenuOperation.Extract);
        AssertVerb("*", appPath, ContextMenuOperation.Compress);
        AssertVerb("Directory", appPath, ContextMenuOperation.Compress);
        AssertState(extractEnabled: true, compressEnabled: true);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void ApplyRegistration_DeploysPackageOnlyWhenItIsNotCurrent(bool current, int expectedDeployCount)
    {
        var appPath = CreateModernAppPath();
        var directory = Path.GetDirectoryName(appPath)!;
        WritePackageManifest(Path.Combine(directory, ShellContextMenu.ModernPackageFileName), "1.2.3.4");
        var deployed = 0;
        (string Dll, string ExternalDirectory, ulong Version)? query = null;

        Apply(appPath, extract: true, compress: false,
            register: (_, _, _) => { deployed++; return 0; },
            isModernPackageCurrent: (dll, externalDirectory, version) =>
            {
                query = (dll, externalDirectory, version);
                return current;
            });

        Assert.Equal(expectedDeployCount, deployed);
        Assert.Equal(
            (Path.Combine(directory, ShellContextMenu.ShellExtensionFileName), directory, 0x0001000200030004UL),
            query);
        AssertVerb("*", appPath, ContextMenuOperation.Extract, useSelectionHandler: true);
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        AssertState(extractEnabled: true, compressEnabled: false);
    }

    [Fact]
    public void ApplyRegistration_WhenCapabilityIsAvailableForBoth_UsesSelectionHandlerForEveryVerb()
    {
        var appPath = CreateModernAppPath();
        var checkedClassIds = new List<string>();

        Apply(appPath, extract: true, compress: true, checkSelectionCommandActivation: Capability(checkedClassIds, 0, 0));

        Assert.Equal([ShellContextMenu.ExtractCommandClsid, ShellContextMenu.CompressCommandClsid], checkedClassIds);
        AssertVerb("*", appPath, ContextMenuOperation.Extract, useSelectionHandler: true);
        AssertVerb("*", appPath, ContextMenuOperation.Compress, useSelectionHandler: true);
        AssertVerb("Directory", appPath, ContextMenuOperation.Compress, useSelectionHandler: true);
        AssertState(extractEnabled: true, compressEnabled: true);
    }

    [Fact]
    public void ApplyRegistration_WhenExtractOnlyIsEnabledAndLacksCapability_FallsBackToStaticCommandAndChecksOnlyExtract()
    {
        var appPath = CreateModernAppPath();
        var checkedClassIds = new List<string>();

        Apply(appPath, extract: true, compress: false,
            checkSelectionCommandActivation: Capability(checkedClassIds, ENoInterface, 0));

        Assert.Equal([ShellContextMenu.ExtractCommandClsid], checkedClassIds);
        AssertVerb("*", appPath, ContextMenuOperation.Extract);
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        AssertState(extractEnabled: true, compressEnabled: false);
    }

    [Fact]
    public void ApplyRegistration_WhenCompressOnlyIsEnabledAndLacksCapability_FallsBackToStaticCommandAndChecksOnlyCompress()
    {
        var appPath = CreateModernAppPath();
        var checkedClassIds = new List<string>();

        Apply(appPath, extract: false, compress: true,
            checkSelectionCommandActivation: Capability(checkedClassIds, 0, ENoInterface));

        Assert.Equal([ShellContextMenu.CompressCommandClsid], checkedClassIds);
        AssertVerb("*", appPath, ContextMenuOperation.Compress);
        AssertVerb("Directory", appPath, ContextMenuOperation.Compress);
        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        AssertState(extractEnabled: false, compressEnabled: true);
    }

    [Fact]
    public void ApplyRegistration_WhenOnlyCompressLacksCapability_FallsBackToStaticCommandsForBoth()
    {
        var appPath = CreateModernAppPath();

        Apply(appPath, extract: true, compress: true,
            checkSelectionCommandActivation: Capability([], 0, ENoInterface));

        AssertVerb("*", appPath, ContextMenuOperation.Extract);
        AssertVerb("*", appPath, ContextMenuOperation.Compress);
        AssertVerb("Directory", appPath, ContextMenuOperation.Compress);
        AssertState(extractEnabled: true, compressEnabled: true);
    }

    [Fact]
    public void ApplyRegistration_AfterFallback_ReapplyingWithCapabilityRestoresSelectionHandler()
    {
        var appPath = CreateModernAppPath();
        Apply(appPath, extract: true, compress: true, checkSelectionCommandActivation: Capability([], ENoInterface, ENoInterface));

        Apply(appPath, extract: true, compress: true, checkSelectionCommandActivation: Capability([], 0, 0));

        AssertVerb("*", appPath, ContextMenuOperation.Extract, useSelectionHandler: true);
        AssertVerb("*", appPath, ContextMenuOperation.Compress, useSelectionHandler: true);
        AssertVerb("Directory", appPath, ContextMenuOperation.Compress, useSelectionHandler: true);
    }

    [Theory]
    [InlineData(EFail)]
    [InlineData(unchecked((int)0x80070005))]
    [InlineData(unchecked((int)0x80040154))]
    public void ApplyRegistration_WhenCapabilityCheckFailsOtherwise_ThrowsHResultAndPreservesPreviousPublishedState(
        int hResult)
    {
        var appPath = CreateModernAppPath();
        SeedPublishedState(appPath, extractEnabled: false, compressEnabled: true);

        AssertThrowsHResult(hResult, () => Apply(appPath, extract: true, compress: false,
            checkSelectionCommandActivation: (_, _) => hResult));

        AssertState(extractEnabled: false, compressEnabled: true);
        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        AssertVerb("*", appPath, ContextMenuOperation.Compress);
    }

    [Fact]
    public void RemoveRegistration_UnregistersEverythingAndDeletesState()
    {
        var appPath = CreateModernAppPath();
        SeedPublishedState(appPath, extractEnabled: true, compressEnabled: true);
        (string ExtensionPath, string PackageFamilyName)? invocation = null;

        ShellContextMenu.RemoveRegistration(
            Registry.CurrentUser,
            _testRootPath,
            appPath,
            (extensionPath, packageFamilyName) =>
            {
                invocation = (extensionPath, packageFamilyName);
                return 0;
            });

        Assert.Equal(
            (Path.Combine(Path.GetDirectoryName(appPath)!, ShellContextMenu.ShellExtensionFileName),
                ShellContextMenu.ModernPackageFamilyName),
            invocation);
        Assert.False(VerbExists("*", ContextMenuOperation.Extract));
        Assert.False(VerbExists("*", ContextMenuOperation.Compress));
        Assert.False(KeyExists(ShellContextMenu.BuildStatePath(_testRootPath)));
    }

    [Fact]
    public void RemoveRegistration_WhenAVerbCannotBeDeleted_RemovesTheRestAndThrows()
    {
        var appPath = CreateModernAppPath();
        SeedPublishedState(appPath, extractEnabled: true, compressEnabled: true);
        var lockedPath = ShellContextMenu.BuildVerbPath(_testRootPath, "*", ContextMenuOperation.Extract);
        var rule = new RegistryAccessRule(
            WindowsIdentity.GetCurrent().User!, RegistryRights.Delete, AccessControlType.Deny);
        using var locked = Registry.CurrentUser.OpenSubKey(
            lockedPath, RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadKey | RegistryRights.ChangePermissions)!;
        var security = locked.GetAccessControl();
        security.AddAccessRule(rule);
        locked.SetAccessControl(security);
        var unregistered = false;
        try
        {
            var exception = Record.Exception(() => ShellContextMenu.RemoveRegistration(
                Registry.CurrentUser,
                _testRootPath,
                appPath,
                (_, _) =>
                {
                    unregistered = true;
                    return 0;
                }));

            Assert.NotNull(exception);
            Assert.True(unregistered);
            Assert.False(VerbExists("*", ContextMenuOperation.Compress));
            Assert.False(KeyExists(ShellContextMenu.BuildStatePath(_testRootPath)));
        }
        finally
        {
            security.RemoveAccessRule(rule);
            locked.SetAccessControl(security);
        }
    }

    private void Register(string appPath, bool extractEnabled, bool compressEnabled, bool useSelectionHandler = false) =>
        ShellContextMenu.Register(
            Registry.CurrentUser, _testRootPath, appPath, extractEnabled, compressEnabled, useSelectionHandler);

    private void Apply(
        string appPath,
        bool extract,
        bool compress,
        bool preferModernMenu = true,
        Func<string, string, string, int>? register = null,
        Func<string, string, ulong, bool>? isModernPackageCurrent = null,
        Func<string, string, int>? checkSelectionCommandActivation = null) =>
        ShellContextMenu.ApplyRegistration(
            Registry.CurrentUser,
            _testRootPath,
            appPath,
            extract,
            compress,
            preferModernMenu,
            register ?? ((_, _, _) => 0),
            isModernPackageCurrent,
            checkSelectionCommandActivation);

    /// <summary>公開済みの verb と表示状態を作り、失敗後に保たれることを確かめる前提にする。</summary>
    private void SeedPublishedState(string appPath, bool extractEnabled, bool compressEnabled)
    {
        Register(appPath, extractEnabled, compressEnabled);
        ShellContextMenu.WriteState(Registry.CurrentUser, _testRootPath, extractEnabled, compressEnabled);
    }

    /// <summary>展開・圧縮それぞれの COM 能力確認が返す HRESULT を、確認された CLSID の記録つきで差し替える。</summary>
    private static Func<string, string, int> Capability(List<string> checkedClassIds, int extractResult, int compressResult) =>
        (_, classId) =>
        {
            checkedClassIds.Add(classId);
            return classId == ShellContextMenu.ExtractCommandClsid ? extractResult : compressResult;
        };

    /// <summary>Marshal.ThrowExceptionForHR の例外型は HRESULT によって異なるため、型でなく HRESULT で照合する。</summary>
    private static void AssertThrowsHResult(int expected, Action action)
    {
        var exception = Assert.ThrowsAny<Exception>(action);
        Assert.Equal(expected, exception.HResult);
    }

    private static void WritePackageManifest(string packagePath, string version)
    {
        using var file = File.Create(packagePath);
        using var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("AppxManifest.xml").Open());
        writer.Write(
            $"<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\"><Identity Version=\"{version}\" /></Package>");
    }

    private string CreateModernAppPath()
    {
        var applicationDirectory = Path.Combine(Path.GetTempPath(), "Lhamiel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(applicationDirectory);
        _artifactDirectories.Add(applicationDirectory);
        File.WriteAllText(Path.Combine(applicationDirectory, ShellContextMenu.ShellExtensionFileName), string.Empty);
        File.WriteAllText(Path.Combine(applicationDirectory, ShellContextMenu.ModernPackageFileName), string.Empty);
        return Path.Combine(applicationDirectory, "Lhamiel.exe");
    }

    private static bool KeyExists(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key != null;
    }

    private bool VerbExists(string targetClass, ContextMenuOperation operation) =>
        KeyExists(ShellContextMenu.BuildVerbPath(_testRootPath, targetClass, operation));

    private void AssertVerb(string targetClass, string appPath, ContextMenuOperation operation, bool useSelectionHandler = false)
    {
        var verbPath = ShellContextMenu.BuildVerbPath(_testRootPath, targetClass, operation);
        var clsid = operation == ContextMenuOperation.Extract
            ? ShellContextMenu.ExtractCommandClsid
            : ShellContextMenu.CompressCommandClsid;
        Assert.Equal($@"{_testRootPath}\{targetClass}\shell\{clsid}", verbPath);
        using var verbKey = Registry.CurrentUser.OpenSubKey(verbPath);
        Assert.NotNull(verbKey);
        Assert.Equal(
            operation == ContextMenuOperation.Extract
                ? ShellContextMenu.ExtractMenuText
                : ShellContextMenu.CompressMenuText,
            verbKey!.GetValue(""));
        Assert.Equal($"\"{appPath}\",0", verbKey.GetValue("Icon"));
        Assert.Equal("Player", verbKey.GetValue("MultiSelectModel"));
        Assert.Null(verbKey.GetValue("ExplorerCommandHandler"));

        using var commandKey = Registry.CurrentUser.OpenSubKey($@"{verbPath}\command");
        Assert.NotNull(commandKey);
        Assert.Equal(ShellContextMenu.BuildCommand(appPath, operation), commandKey!.GetValue(""));
        Assert.Equal(useSelectionHandler ? clsid : null, commandKey.GetValue("DelegateExecute"));
    }

    private void AssertState(bool extractEnabled, bool compressEnabled)
    {
        using var stateKey = Registry.CurrentUser.OpenSubKey(ShellContextMenu.BuildStatePath(_testRootPath));
        Assert.NotNull(stateKey);
        Assert.Equal(extractEnabled ? 1 : 0, stateKey!.GetValue(ShellContextMenu.ExtractEnabledValueName));
        Assert.Equal(compressEnabled ? 1 : 0, stateKey.GetValue(ShellContextMenu.CompressEnabledValueName));
    }
}
