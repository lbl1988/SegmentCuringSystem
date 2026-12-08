namespace HydraulicMonitor.Infrastructure;

/// <summary>
/// Infrastructure 内部通用扩展。
/// </summary>
internal static class InfrastructureExtensions
{
    /// <summary>把 DateTimeOffset 格式化为 SQLite 存储约定的 ISO8601 UTC 字符串。</summary>
    public static string ToIsoString(this DateTimeOffset dt) =>
        dt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
}
