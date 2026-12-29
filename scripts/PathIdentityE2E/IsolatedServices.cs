namespace Lhamiel.Util;

internal static class Settings
{
    internal static string AppDataDirectory { get; set; } = "";
}
internal static class TempCleanup
{
    internal static bool RegisterTrackedDirectory(string path) => Path.IsPathFullyQualified(path);
    internal static void UnregisterTrackedDirectory(string path) { _ = Path.IsPathFullyQualified(path); }
}
internal enum LogLevel { Info, Warning }
internal static class Logger
{
    internal static void Log(string message, LogLevel level = LogLevel.Info) => Console.WriteLine(level + ": " + message);
}
internal static class LockedFileRetryPolicy
{
    internal static void Execute(Action action, string contextPath, int maxAttempts)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (IOException) when (attempt < maxAttempts) { Console.WriteLine("retry: " + contextPath); Thread.Sleep(50); }
        }
    }
}
internal static class App
{
    internal static string Text(string key, params object[] args) => key + ": " + string.Join(", ", args);
}
