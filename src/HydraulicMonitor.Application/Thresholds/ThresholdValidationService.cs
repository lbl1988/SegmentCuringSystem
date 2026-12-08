using HydraulicMonitor.Contracts.Plc;
using HydraulicMonitor.Contracts.Validation;

namespace HydraulicMonitor.Application.Thresholds;

/// <summary>
/// 阈值范围 + 回差关系校验。
/// 规则来源：规格书 5.3 约束。
/// </summary>
public static class ThresholdValidationService
{
    // 物理量程
    private const double PressureMin = 0.0;
    private const double PressureMax = 40.0;
    private const double TempMin = 0.0;
    private const double TempMax = 100.0;
    private const int LevelMin = 0;
    private const int LevelMax = 100;

    // 建议最小回差（低于给警告，允许强制下发）
    private const double PressureHysteresisMin = 0.5;
    private const double TempHysteresisMin = 1.0;
    private const int LevelHysteresisMin = 2;

    /// <summary>校验阈值是否合法。</summary>
    public static ThresholdValidationResult Validate(PlcThresholds t)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        // 压力范围
        if (t.PressureHi < PressureMin || t.PressureHi > PressureMax)
            errors.Add($"压力上限 {t.PressureHi} 超出物理量程 [{PressureMin}, {PressureMax}] MPa");
        if (t.PressureHiClear < PressureMin || t.PressureHiClear > PressureMax)
            errors.Add($"压力恢复值 {t.PressureHiClear} 超出物理量程 [{PressureMin}, {PressureMax}] MPa");
        if (t.PressureHi <= t.PressureHiClear)
            errors.Add($"压力上限 {t.PressureHi} 必须大于恢复值 {t.PressureHiClear}");
        else if ((t.PressureHi - t.PressureHiClear) < PressureHysteresisMin)
            warnings.Add($"压力回差 {t.PressureHi - t.PressureHiClear:F2} MPa 低于建议最小值 {PressureHysteresisMin} MPa，可能抖动触发");

        // 温度范围
        if (t.TemperatureHi < TempMin || t.TemperatureHi > TempMax)
            errors.Add($"温度上限 {t.TemperatureHi} 超出物理量程 [{TempMin}, {TempMax}] ℃");
        if (t.TemperatureHiClear < TempMin || t.TemperatureHiClear > TempMax)
            errors.Add($"温度恢复值 {t.TemperatureHiClear} 超出物理量程 [{TempMin}, {TempMax}] ℃");
        if (t.TemperatureHi <= t.TemperatureHiClear)
            errors.Add($"温度上限 {t.TemperatureHi} 必须大于恢复值 {t.TemperatureHiClear}");
        else if ((t.TemperatureHi - t.TemperatureHiClear) < TempHysteresisMin)
            warnings.Add($"温度回差 {t.TemperatureHi - t.TemperatureHiClear:F2} ℃ 低于建议最小值 {TempHysteresisMin} ℃，可能抖动触发");

        // 液位范围
        if (t.LevelLo < LevelMin || t.LevelLo > LevelMax)
            errors.Add($"液位下限 {t.LevelLo} 超出物理量程 [{LevelMin}, {LevelMax}] %");
        if (t.LevelLoClear < LevelMin || t.LevelLoClear > LevelMax)
            errors.Add($"液位恢复值 {t.LevelLoClear} 超出物理量程 [{LevelMin}, {LevelMax}] %");
        if (t.LevelLo >= t.LevelLoClear)
            errors.Add($"液位下限 {t.LevelLo} 必须小于恢复值 {t.LevelLoClear}");
        else if ((t.LevelLoClear - t.LevelLo) < LevelHysteresisMin)
            warnings.Add($"液位回差 {t.LevelLoClear - t.LevelLo} % 低于建议最小值 {LevelHysteresisMin} %，可能抖动触发");

        return new ThresholdValidationResult(
            IsValid: errors.Count == 0,
            Errors: errors,
            Warnings: warnings);
    }
}
