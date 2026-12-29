namespace Lhamiel.Util;

/// <summary>並列 worker の出力を、重なる走査が終了するまで入力から隔離する。</summary>
internal static class CompressionOutputRegistry
{
    internal sealed record Plan(string FinalPath, string StagingDirectory, string BackupPath)
    {
        internal static Plan Create(string path)
        {
            var fullPath = Path.GetFullPath(path);
            try
            {
                var attributes = File.GetAttributes(fullPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
                    (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    throw new IOException(App.Text("Error.DirectoryLinkCompressionOutput", fullPath));
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { }
            var directory = Path.GetDirectoryName(fullPath)!;
            return new(fullPath, Path.Combine(directory, "Lhamiel_Temp_" + Guid.NewGuid().ToString("N")),
                Path.Combine(directory, ".lhamiel-bak-" + Guid.NewGuid().ToString("N")));
        }
        internal string TemporaryPath => Path.Combine(StagingDirectory, Path.GetFileName(FinalPath));
        internal IEnumerable<string> Paths => [FinalPath, StagingDirectory, BackupPath];
        internal void Prepare()
        {
            if (!TempCleanup.RegisterTrackedDirectory(StagingDirectory))
                throw new IOException("圧縮用一時ディレクトリを追跡できませんでした。");
            Directory.CreateDirectory(StagingDirectory);
            if (File.Exists(FinalPath) || Directory.Exists(FinalPath))
                Logger.Log($"上書き時の退避名: {FinalPath} -> {BackupPath}");
        }
        internal void Cleanup()
        {
            try { if (Directory.Exists(StagingDirectory)) Directory.Delete(StagingDirectory, true); }
            catch (Exception ex) { Logger.Log($"圧縮用一時ディレクトリの削除に失敗: {StagingDirectory} ({ex.Message})", LogLevel.Warning); }
            if (!Directory.Exists(StagingDirectory)) TempCleanup.UnregisterTrackedDirectory(StagingDirectory);
        }
    }

    private sealed class Payload
    {
        internal readonly string[] Paths;
        internal readonly string[] CleanupPaths;
        internal readonly HashSet<string> PathKeys;
        internal readonly HashSet<string> CleanupKeys;
        internal bool Persisted;
        internal Payload(string[] paths, string[] cleanupPaths, bool legacy = false)
        {
            Paths = paths;
            CleanupPaths = cleanupPaths;
            PathKeys = new(legacy ? paths.Select(OutputPathIdentity.GetCanonicalPath) : paths, StringComparer.OrdinalIgnoreCase);
            CleanupKeys = new(legacy ? cleanupPaths.Select(OutputPathIdentity.GetCanonicalPath) : cleanupPaths, StringComparer.OrdinalIgnoreCase);
        }
        internal bool HasResidue => CleanupPaths.Any(p => File.Exists(p) || Directory.Exists(p));
    }
    private sealed class Output(string id, Payload payload, HashSet<string> scanners)
    {
        internal string Id = id;
        internal Payload Payload = payload;
        internal HashSet<string> Scanners = scanners;
        internal bool Active = true;
        internal bool HasResidue => Payload.HasResidue;
    }
    private sealed class State
    {
        internal int Version = 2;
        internal HashSet<string> Scanners = [];
        internal List<Output> Outputs = [];
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Payload> PayloadCache = new(StringComparer.OrdinalIgnoreCase);
    private static string RegistryPath => Path.Combine(Settings.AppDataDirectory, "compression-outputs", "state.bin");
    private static string LeasePath(string registry, string id) => Path.Combine(Path.GetDirectoryName(registry)!, id + ".lease");
    private static string PayloadPath(string registry, string id) => Path.Combine(Path.GetDirectoryName(registry)!, id + ".payload");

    internal static IDisposable Register(IEnumerable<Plan> plans, CancellationToken token = default)
    {
        var planned = plans.ToArray();
        var registry = RegistryPath;
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
        using var gate = CrossProcessResourceGate.EnterMetadata(registry, token);
        var state = Read(registry);
        var stream = OpenLease(registry, id);
        try
        {
            var resolver = OutputPathIdentity.CreateResolver(planned.Select(p => Path.GetDirectoryName(p.FinalPath)!));
            Func<string, string> key = state.Version == 1 ? Path.GetFullPath : resolver.GetKey;
            var payload = new Payload(planned.SelectMany(p => p.Paths).Select(key)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), planned.SelectMany(p => new[] { p.StagingDirectory, p.BackupPath })
                .Select(key).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), legacy: state.Version == 1);
            if (state.Version == 2)
            {
                SavePayload(PayloadPath(registry, id), payload, overwrite: false);
                PayloadCache[PayloadPath(registry, id)] = payload;
            }
            state.Outputs.Add(new Output(id, payload, [.. state.Scanners]));
            Write(registry, state);
            return new OutputLease(registry, id, stream);
        }
        catch { stream.Dispose(); TryDelete(LeasePath(registry, id)); throw; }
    }

    internal static ScanLease BeginScan(CancellationToken token)
    {
        var registry = RegistryPath;
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
        using var gate = CrossProcessResourceGate.EnterMetadata(registry, token);
        var state = Read(registry);
        var stream = OpenLease(registry, id);
        try
        {
            state.Scanners.Add(id);
            foreach (var output in state.Outputs.Where(o => o.Active)) output.Scanners.Add(id);
            var exclusions = GetExclusions(state, id, registry);
            Write(registry, state);
            return new ScanLease(registry, id, stream, exclusions);
        }
        catch { stream.Dispose(); TryDelete(LeasePath(registry, id)); throw; }
    }

    internal sealed class Exclusions
    {
        private readonly HashSet<string>[] _sets;
        internal Exclusions(IEnumerable<string> paths) => _sets = [new(paths, StringComparer.OrdinalIgnoreCase)];
        private Exclusions(HashSet<string>[] sets) => _sets = sets;
        internal static Exclusions FromSets(IEnumerable<HashSet<string>> sets)
        {
            const int sharedSetThreshold = 64;
            var shared = new List<HashSet<string>>();
            var small = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var set in sets)
            {
                if (set.Count >= sharedSetThreshold) shared.Add(set);
                else small.UnionWith(set);
            }
            if (small.Count != 0) shared.Add(small);
            return new Exclusions(shared.ToArray());
        }
        internal bool Contains(string path)
        {
            for (string? current = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar); current != null; current = Path.GetDirectoryName(current))
                foreach (var set in _sets)
                    if (set.Contains(current)) return true;
            return false;
        }
    }

    internal sealed class ScanLease(string registry, string id, FileStream stream, Exclusions initial) : IDisposable
    {
        internal Exclusions Initial { get; } = initial;
        private bool _disposed;
        internal Exclusions Finish()
        {
            using var gate = CrossProcessResourceGate.EnterMetadata(registry);
            var state = Read(registry);
            var exclusions = GetExclusions(state, id, registry);
            state.Scanners.Remove(id);
            foreach (var output in state.Outputs) output.Scanners.Remove(id);
            state.Outputs.RemoveAll(o => !o.Active && o.Scanners.Count == 0 && !o.HasResidue);
            Write(registry, state);
            DisposeStream();
            return exclusions;
        }
        public void Dispose()
        {
            if (_disposed) return;
            try
            {
                using var gate = CrossProcessResourceGate.EnterMetadata(registry);
                DisposeStream();
                Write(registry, Read(registry));
            }
            finally { _disposed = true; stream.Dispose(); }
        }
        private void DisposeStream() { _disposed = true; stream.Dispose(); TryDelete(LeasePath(registry, id)); }
    }

    private sealed class OutputLease(string registry, string id, FileStream stream) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                using var gate = CrossProcessResourceGate.EnterMetadata(registry);
                try
                {
                    var state = Read(registry);
                    var output = state.Outputs.Find(o => o.Id == id);
                    if (output != null) output.Active = false;
                    state.Outputs.RemoveAll(o => !o.Active && o.Scanners.Count == 0 && !o.HasResidue);
                    Write(registry, state);
                }
                finally { stream.Dispose(); TryDelete(LeasePath(registry, id)); }
            }
            catch (Exception ex) { Logger.Log($"圧縮出力登録の解除に失敗: {ex.Message}", LogLevel.Warning); }
            finally { stream.Dispose(); }
        }
    }

    private static Exclusions GetExclusions(State state, string scanner, string registry)
    {
        var sets = state.Outputs.Where(o => o.Scanners.Contains(scanner) || !o.Active)
            .Select(o => o.Scanners.Contains(scanner) ? o.Payload.PathKeys : o.Payload.CleanupKeys);
        return Exclusions.FromSets(sets.Append(new HashSet<string>([OutputPathIdentity.GetCanonicalPath(Path.GetDirectoryName(registry)!)], StringComparer.OrdinalIgnoreCase)));
    }

    private static FileStream OpenLease(string registry, string id) => new(LeasePath(registry, id),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);

    private static bool IsAlive(string registry, string id)
    {
        var path = LeasePath(registry, id);
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { }
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return true; }
        catch (UnauthorizedAccessException) { return true; }
        TryDelete(path);
        return false;
    }

    /// <summary>登録の不要ファイルを消す。一時的なロックは短く再試行し、失敗はログに残して呼び出し元へ伝えない。</summary>
    private static void TryDelete(string path)
    {
        try { LockedFileRetryPolicy.Execute(() => File.Delete(path), path, maxAttempts: 4); }
        catch (Exception ex) { Logger.Log($"圧縮出力登録の不要ファイルを削除できません: {path}, {ex.Message}", LogLevel.Warning); }
    }

    private static State Read(string path)
    {
        var state = new State();
        if (File.Exists(path))
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            state.Version = reader.ReadInt32();
            if (state.Version is not (1 or 2)) throw new InvalidDataException("圧縮出力登録の形式が不正です。");
            var scannerCount = ReadCount(reader);
            for (var i = 0; i < scannerCount; i++)
                if (!state.Scanners.Add(ReadId(reader))) throw new InvalidDataException("圧縮出力登録の識別子が重複しています。");
            var outputCount = ReadCount(reader);
            var ids = new HashSet<string>();
            for (var i = 0; i < outputCount; i++)
            {
                var id = ReadId(reader); var active = reader.ReadBoolean();
                if (!ids.Add(id)) throw new InvalidDataException("圧縮出力登録の識別子が重複しています。");
                var payload = state.Version == 1 ? ReadPayload(reader, legacy: true) : LoadPayload(path, id);
                var scanners = new HashSet<string>();
                var count = ReadCount(reader);
                for (var j = 0; j < count; j++)
                    if (!scanners.Add(ReadId(reader))) throw new InvalidDataException("圧縮出力登録の識別子が重複しています。");
                state.Outputs.Add(new Output(id, payload, scanners) { Active = active });
            }
            EnsureEnd(reader);
        }
        state.Scanners.RemoveWhere(id => !IsAlive(path, id));
        foreach (var output in state.Outputs)
        {
            output.Scanners.IntersectWith(state.Scanners);
            if (output.Active && !IsAlive(path, output.Id)) output.Active = false;
        }
        state.Outputs.RemoveAll(o => !o.Active && o.Scanners.Count == 0 && !o.HasResidue);
        if (state.Version == 1 && state.Scanners.Count == 0 && state.Outputs.All(o => !o.Active))
        {
            state.Version = 2;
            foreach (var output in state.Outputs)
                output.Payload = new Payload(output.Payload.PathKeys.ToArray(), output.Payload.CleanupKeys.ToArray());
        }
        return state;
    }

    private static string ReadId(BinaryReader reader)
    {
        var id = reader.ReadString();
        return Guid.TryParseExact(id, "N", out _) ? id : throw new InvalidDataException("圧縮出力登録の識別子が不正です。");
    }

    private static Payload ReadPayload(BinaryReader reader, bool legacy = false)
    {
        var paths = new string[ReadCount(reader)];
        for (var i = 0; i < paths.Length; i++) paths[i] = ReadPath(reader);
        var cleanup = new string[ReadCount(reader)];
        for (var i = 0; i < cleanup.Length; i++) cleanup[i] = ReadPath(reader);
        return new Payload(paths, cleanup, legacy);
    }

    private static string ReadPath(BinaryReader reader)
    {
        var path = reader.ReadString();
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("圧縮出力登録のパスが不正です。");
        return path;
    }

    private static void EnsureEnd(BinaryReader reader)
    {
        if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("圧縮出力登録に余分なデータがあります。");
    }

    private static Payload LoadPayload(string registry, string id)
    {
        var path = PayloadPath(registry, id);
        if (!File.Exists(path)) throw new FileNotFoundException("圧縮出力登録の一覧がありません。", path);
        return PayloadCache.GetOrAdd(path, static path =>
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            var payload = ReadPayload(reader);
            EnsureEnd(reader);
            payload.Persisted = true;
            return payload;
        });
    }

    private static void SavePayload(string path, Payload payload, bool overwrite)
    {
        var next = path + ".next";
        using (var fs = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(fs))
        {
            WritePayload(writer, payload);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }
        Commit(next, path, overwrite);
        payload.Persisted = true;
    }

    private static void WritePayload(BinaryWriter writer, Payload payload)
    {
        writer.Write(payload.Paths.Length);
        foreach (var entry in payload.Paths) writer.Write(entry);
        writer.Write(payload.CleanupPaths.Length);
        foreach (var entry in payload.CleanupPaths) writer.Write(entry);
    }

    private static int ReadCount(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        var remainingBytes = reader.BaseStream.Length - reader.BaseStream.Position;
        return count >= 0 && count <= remainingBytes
            ? count : throw new InvalidDataException("圧縮出力登録の件数が不正です。");
    }

    private static void Write(string path, State state)
    {
        if (state.Version == 2)
            foreach (var output in state.Outputs)
            {
                var payloadPath = PayloadPath(path, output.Id);
                if (!output.Payload.Persisted) SavePayload(payloadPath, output.Payload, overwrite: true);
                PayloadCache[payloadPath] = output.Payload;
            }
        var next = path + ".next";
        using (var fs = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(fs))
        {
            writer.Write(state.Version); writer.Write(state.Scanners.Count);
            foreach (var id in state.Scanners) writer.Write(id);
            writer.Write(state.Outputs.Count);
            foreach (var output in state.Outputs)
            {
                writer.Write(output.Id); writer.Write(output.Active);
                if (state.Version == 1) WritePayload(writer, output.Payload);
                writer.Write(output.Scanners.Count);
                foreach (var scanner in output.Scanners) writer.Write(scanner);
            }
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }
        Commit(next, path, overwrite: true);
        var retained = state.Outputs.Select(o => PayloadPath(path, o.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var directory = Path.GetDirectoryName(path)!;
        foreach (var stalePath in Directory.EnumerateFiles(directory, "*.payload*"))
        {
            var name = Path.GetFileName(stalePath);
            var id = name.EndsWith(".payload.next", StringComparison.Ordinal) ? name[..^13]
                : name.EndsWith(".payload", StringComparison.Ordinal) ? name[..^8] : "";
            if (retained.Contains(PayloadPath(path, id)) || !Guid.TryParseExact(id, "N", out _)) continue;
            PayloadCache.TryRemove(stalePath, out _);
            TryDelete(stalePath);
        }
        var referenced = state.Scanners.Concat(state.Outputs.Select(o => o.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var leasePath in Directory.EnumerateFiles(directory, "*.lease"))
        {
            var id = Path.GetFileNameWithoutExtension(leasePath);
            if (referenced.Contains(id) || !Guid.TryParseExact(id, "N", out _)) continue;
            try { File.Delete(leasePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var cachedPath in PayloadCache.Keys.Where(p => string.Equals(Path.GetDirectoryName(p), directory, StringComparison.OrdinalIgnoreCase) && !retained.Contains(p)))
            PayloadCache.TryRemove(cachedPath, out _);
    }

    private static void Commit(string next, string path, bool overwrite)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(next, path, overwrite); return; }
            catch (Exception ex) when (attempt < 4 &&
                ((ex is IOException && (ex.HResult & 0xffff) is 32 or 33) ||
                 (ex is UnauthorizedAccessException && (ex.HResult & 0xffff) == 5)))
            { Thread.Sleep(10 << attempt); }
        }
    }
}
