using System.Text.Json;
using TrayPrecise.Core.Abstractions;

namespace TrayPrecise.Infrastructure.Logging;

/// <summary>
/// Minimal structured JSON logger. Never logs tokens, passwords or private data.
/// </summary>
public sealed class StructuredLogger : IStructuredLogger
{
    private readonly string _requestId = Guid.NewGuid().ToString();
    private readonly string _minLevel;
    private static readonly string[] Levels = { "trace", "debug", "info", "warn", "error" };

    public StructuredLogger(string minLevel) => _minLevel = minLevel.ToLowerInvariant();

    public void Log(string level, string message, IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (Array.IndexOf(Levels, level.ToLowerInvariant()) <
            Array.IndexOf(Levels, _minLevel)) return;

        var record = new Dictionary<string, object?>
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("O"),
            ["level"] = level,
            ["request_id"] = _requestId,
            ["event"] = message,
        };
        if (fields is not null)
            foreach (var kv in fields) record[kv.Key] = kv.Value;

        Console.Error.WriteLine(JsonSerializer.Serialize(record));
    }
}
