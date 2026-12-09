using System.Text.Json;

namespace Paperless.Api.Services;

// Keeps a bounded in-memory application event log for the Ready diagnostics panel.
public sealed record SystemLogEntry(DateTime TimestampUtc, string Level, string Component, string Message);

public static class SystemDiagnostics
{
    private static readonly object Sync = new();
    private static readonly List<SystemLogEntry> Entries = new();

    public static void Info(string component, string message) => Add("info", component, message);
    public static void Warning(string component, string message) => Add("warning", component, message);
    public static void Error(string component, string message) => Add("error", component, message);

    public static IReadOnlyList<SystemLogEntry> GetEntries()
    {
        lock (Sync) return Entries.ToArray();
    }

    private static void Add(string level, string component, string message)
    {
        lock (Sync)
        {
            Entries.Insert(0, new SystemLogEntry(DateTime.UtcNow, level, component, message));
            if (Entries.Count > 100) Entries.RemoveAt(Entries.Count - 1);
        }
    }
}
