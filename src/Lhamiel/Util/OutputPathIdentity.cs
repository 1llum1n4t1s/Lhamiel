using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lhamiel.Util;

/// <summary>合法な出力ルートの別名を、置換されるファイル名を保った共通キーへ解決する。</summary>
internal static partial class OutputPathIdentity
{
    internal static string GetCanonicalPath(string path)
    {
        var fullPath = Normalize(path);
        if (!OperatingSystem.IsWindows()) return fullPath;

        var suffix = new Stack<string>();
        var current = fullPath;
        while (true)
        {
            FileAttributes? attributes = null;
            try { attributes = File.GetAttributes(current); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { }

            if (attributes is { } existing && (existing & FileAttributes.Directory) != 0)
            {
                var canonical = ResolveDirectory(current);
                while (suffix.TryPop(out var name)) canonical = Path.Combine(canonical, name);
                return Normalize(canonical);
            }
            if (attributes is not null && suffix.Count != 0)
                throw new IOException("出力パスの祖先がディレクトリではありません。");
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
                throw new IOException("出力パスの既存ルートを解決できませんでした。");
            suffix.Push(Path.GetFileName(current));
            current = parent;
        }
    }

    /// <summary>
    /// 2つのパスが同じ場所を指すか。共有フォルダー経由とローカルのパスのように、実パスの表記が揃わない組み合わせも見分ける。
    /// </summary>
    internal static bool IsSameLocation(string first, string second)
    {
        var a = GetCanonicalPath(first);
        var b = GetCanonicalPath(second);
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (!MayBeAliases(a, b)) return false;
        if (string.Equals(ToLocalPath(a, b), ToLocalPath(b, a), StringComparison.OrdinalIgnoreCase)) return true;
        if (Directory.Exists(a) && Directory.Exists(b)) return IsSameDirectory(a, b);
        return string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(a) is { } parentA && Path.GetDirectoryName(b) is { } parentB
            && IsSameDirectory(parentA, parentB);
    }

    /// <summary><paramref name="path"/> がフォルダー <paramref name="directory"/> 自身またはその配下を指すか。</summary>
    internal static bool IsSameOrInside(string directory, string path)
    {
        var parent = GetCanonicalPath(directory);
        var target = GetCanonicalPath(path);
        if (Contains(parent, target)) return true;
        if (!MayBeAliases(parent, target)) return false;
        if (Contains(ToLocalPath(parent, target), ToLocalPath(target, parent))) return true;
        for (var current = target; current is not null; current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) && IsSameDirectory(parent, current)) return true;
        }
        return false;
    }

    /// <summary>
    /// 文字列の比較だけでは別の場所と言い切れない組み合わせか。ローカルのパスどうしは実パスで決まる。
    /// 共有の実パスは、同じ共有の中でも別ボリュームへのジャンクションが解決されずに残る。
    /// </summary>
    private static bool MayBeAliases(string first, string second)
        => IsShare(first) || IsShare(second);

    private static bool IsShare(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal);

    private static bool Contains(string parent, string path) =>
        string.Equals(parent, path, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(
            Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// この PC のフォルダーを指す共有のパスを、ローカルの実パスへ直す。共有のルートより上の階層まで比べるために使う。
    /// 共有でないとき、別の PC の共有のとき、直せないときは <paramref name="path"/> をそのまま返す。
    /// </summary>
    /// <param name="path">直す実パス。</param>
    /// <param name="other">比べる相手の実パス。ドライブ文字のないボリュームは、ここから探す。</param>
    private static string ToLocalPath(string path, string other)
    {
        if (!IsShare(path)) return path;

        var existing = path;
        while (!Directory.Exists(existing))
        {
            if (Path.GetDirectoryName(existing) is not { } parent) return path;
            existing = parent;
        }
        if (TryGetDirectoryId(existing) is not { } id) return path;

        var volumes = DriveInfo.GetDrives().Where(drive => drive.DriveType != DriveType.Network && drive.IsReady).Select(drive => drive.Name);
        foreach (var volume in IsShare(other) ? volumes : volumes.Append(Directory.Exists(other) ? other : Path.GetDirectoryName(other)!))
        {
            using var hint = OpenDirectory(volume);
            if (hint.IsInvalid || !GetFileInformationByHandle(hint, out var info) || info.VolumeSerialNumber != id.Volume) continue;
            var descriptor = new FileIdDescriptor { Size = (uint)Marshal.SizeOf<FileIdDescriptor>(), FileId = id.Index };
            using var handle = OpenFileById(hint, in descriptor, 0, 7, IntPtr.Zero, 0x02000000);
            if (handle.IsInvalid || (ReadFinalPath(handle, 0) ?? ReadFinalPath(handle, 1)) is not { } local) continue;
            var suffix = Path.GetRelativePath(existing, path);
            return GetCanonicalPath(suffix == "." ? local : Path.Combine(local, suffix));
        }
        return path;
    }

    private static bool IsSameDirectory(string first, string second)
        => TryGetDirectoryId(first) is { } a && TryGetDirectoryId(second) is { } b && a == b;

    /// <summary>フォルダーのボリューム番号とファイル番号。取得できないか、番号を持たないファイルシステムなら null。</summary>
    private static (uint Volume, ulong Index)? TryGetDirectoryId(string path)
    {
        using var handle = OpenDirectory(path);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return null;
        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return index is 0 or ulong.MaxValue ? null : (info.VolumeSerialNumber, index);
    }

    internal static Resolver CreateResolver(IEnumerable<string> sourcePaths) => new(sourcePaths);

    internal sealed class Resolver
    {
        private readonly Dictionary<string, string> _roots = new(StringComparer.OrdinalIgnoreCase);

        internal Resolver(IEnumerable<string> sourcePaths)
        {
            foreach (var source in sourcePaths)
            {
                var root = Normalize(source);
                if (!Directory.Exists(root)) root = Path.GetDirectoryName(root) ?? root;
                if (!_roots.ContainsKey(root)) _roots.Add(root, GetCanonicalPath(root));
            }
        }

        internal string GetKey(string path)
        {
            var fullPath = Normalize(path);
            for (string? current = fullPath; current is not null; current = Path.GetDirectoryName(current))
            {
                if (_roots.TryGetValue(current, out var canonical))
                    return current.Length == fullPath.Length ? canonical
                        : Normalize(Path.Combine(canonical, Path.GetRelativePath(current, fullPath)));
            }
            throw new IOException("走査対象が解決済みソースルートの範囲外です。");
        }
    }

    private static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            fullPath = @"\\" + fullPath[8..];
        else if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) && fullPath.Length > 5 && fullPath[5] == ':')
            fullPath = fullPath[4..];
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        var nativePath = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
        return CreateFileW(nativePath, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
    }

    private static string ResolveDirectory(string path)
    {
        using var handle = OpenDirectory(path);
        if (handle.IsInvalid) throw NativeError("出力ディレクトリを開けませんでした。");

        var canonical = ReadFinalPath(handle, 1);
        if (canonical is null && Marshal.GetLastWin32Error() is 2 or 3 or 87)
            canonical = ReadFinalPath(handle, 0);
        return canonical ?? throw NativeError("出力ディレクトリの実パスを解決できませんでした。");
    }

    private static string? ReadFinalPath(SafeFileHandle handle, uint flags)
    {
        var buffer = new char[512];
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, flags);
            if (length == 0) return null;
            if (length < buffer.Length) return new string(buffer, 0, (int)length);
            buffer = new char[checked((int)length + 1)];
        }
    }

    private static IOException NativeError(string message)
    {
        var error = Marshal.GetLastWin32Error();
        return new IOException(message, new Win32Exception(error));
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle OpenFileById(SafeFileHandle volumeHint, in FileIdDescriptor fileId, uint access,
        uint share, IntPtr security, uint flags);

    /// <summary>FILE_ID_DESCRIPTOR。種別0（64ビットのファイル番号）だけを使う。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdDescriptor
    {
        public uint Size;
        public uint Type;
        public ulong FileId;
        public ulong Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
