namespace HydraulicMonitor.Contracts.Infrastructure;

/// <summary>实时数据入库 DTO。SQLite INTEGER 统一映射为 long。</summary>
public sealed record RealTimeDataRow(
    long Id,
    string TsUtc,
    double Pressure,
    double Temperature,
    long Level,
    long PumpRunning,
    long Quality);

/// <summary>报警事件入库 DTO。</summary>
public sealed record AlarmEventRow(
    long Id,
    string AlarmCode,
    long Level,
    string? TagName,
    string Message,
    double? Threshold,
    double? TriggerValue,
    string RaisedAt,
    string? ClearedAt,
    double? ClearValue,
    string? CloseReason,
    string? AckedAt,
    string? AckedBy,
    string Source);

/// <summary>审计日志入库 DTO。</summary>
public sealed record AuditLogRow(
    long Id,
    string TsUtc,
    string UserName,
    string Action,
    string? Target,
    string? OldValue,
    string? NewValue,
    string Result,
    string? Message);
