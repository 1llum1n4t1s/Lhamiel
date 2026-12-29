using System.Runtime.InteropServices;
namespace Lhamiel.Util;

/// <summary>
/// ネイティブライブラリのロードと生存期間を管理するクラス
/// </summary>
public static partial class NativeLibraryManager
{
    private static IntPtr _hModule = IntPtr.Zero;
    private static readonly Lock _initLock = new();

    /// <summary>
    /// 7z.dll をプロセスにロードして固定します。
    /// これにより、ライブラリの Dispose 時に DLL がアンロードされるのを防ぎ、
    /// 後から実行されるファイナライザによるアクセス違反を回避します。
    /// <para>
    /// 現状は <see cref="App"/> コンストラクタから 1 回だけ呼ばれるが、将来の経路追加で
    /// 並列呼び出しが発生した場合に LoadLibrary が二重実行されてハンドル leak しないよう
    /// double-checked locking で thread-safe 化している。RTK レビュー #C2-011 対応。
    /// </para>
    /// </summary>
    public static void Initialize()
    {
        if (_hModule != IntPtr.Zero) return;

        lock (_initLock)
        {
            if (_hModule != IntPtr.Zero) return;

            if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS))
            {
                var setDirErr = Marshal.GetLastWin32Error();
                Logger.Log($"SetDefaultDllDirectories に失敗（既定探索のまま継続）。エラーコード: {setDirErr}", LogLevel.Warning);
            }

            var dllPath = Path.Combine(AppContext.BaseDirectory, "7z.dll");

            if (!File.Exists(dllPath))
            {
                Logger.Log($"7z.dll が見つかりません: {dllPath}", LogLevel.Warning);
                return;
            }

            _hModule = LoadLibraryEx(dllPath, IntPtr.Zero,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);

            if (_hModule == IntPtr.Zero)
            {
                var errorCode = Marshal.GetLastWin32Error();
                Logger.Log($"7z.dll のロードに失敗しました。エラーコード: {errorCode}", LogLevel.Error);
            }
            else
            {
                Logger.Log($"7z.dll をプロセスに固定しました: {dllPath}");
            }
        }
    }

    private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x00000100;
    private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);
}
