namespace Kaleidoscope.Services
{
    /// <summary>
    /// Test-only stand-in for Kaleidoscope.Services.LogService (which needs Dalamud's IPluginLog), so
    /// source files that log can be compiled into the test assembly. Records warnings and errors so
    /// tests can assert that a failure was reported.
    /// </summary>
    public static class LogService
    {
        private static readonly object Gate = new();
        private static readonly List<string> Entries = new();

        public static IReadOnlyList<string> Snapshot()
        {
            lock (Gate) return Entries.ToList();
        }

        private static void Add(string level, LogCategory category, string message)
        {
            lock (Gate) Entries.Add($"{level} [{category}] {message}");
        }

        public static void Verbose(LogCategory category, string message) { }
        public static void Debug(LogCategory category, string message) { }
        public static void Info(LogCategory category, string message) { }
        public static void Warning(LogCategory category, string message) => Add("WRN", category, message);
        public static void Error(LogCategory category, string message) => Add("ERR", category, message);
        public static void Error(LogCategory category, string message, Exception ex) => Add("ERR", category, $"{message} ({ex.GetType().Name})");
    }
}
