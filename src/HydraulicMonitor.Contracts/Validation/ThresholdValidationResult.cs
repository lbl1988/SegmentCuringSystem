namespace HydraulicMonitor.Contracts.Validation;

/// <summary>阈值校验结果。</summary>
public sealed record ThresholdValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);
