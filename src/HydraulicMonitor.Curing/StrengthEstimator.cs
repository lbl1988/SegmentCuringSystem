namespace HydraulicMonitor.Curing;

/// <summary>
/// 成熟度法强度推定（Nurse-Saul）：以等效 20℃ 龄期估算混凝土强度。
/// 公式与参数可在现场按试块标定替换。
/// </summary>
public static class StrengthEstimator
{
    /// <summary>等效参考温度（℃）。</summary>
    public const double ReferenceTempC = 20.0;

    /// <summary>基准温度（℃），低于此温度不计水化。</summary>
    public const double DatumTempC = -10.0;

    /// <summary>按配方各阶段目标温度估算等效 20℃ 龄期（小时）。</summary>
    public static double EquivalentAgeFromRecipe(CuringRecipe recipe)
    {
        var te = 0.0;
        foreach (var s in recipe.Stages)
        {
            var factor = Math.Max(0, (s.TargetTempC - DatumTempC) / (ReferenceTempC - DatumTempC));
            te += factor * s.DurationMin / 60.0;
        }
        return te;
    }

    /// <summary>经验强度推定：f = a·ln(te) + b，结果截断到 [0, designMpa]。</summary>
    public static double EstimateMpa(
        double equivalentAgeHours,
        double a = 8.5,
        double b = 2.0,
        double designMpa = 60.0)
    {
        if (equivalentAgeHours <= 1) return 0;
        var f = a * Math.Log(equivalentAgeHours) + b;
        return Math.Round(Math.Clamp(f, 0, designMpa), 1);
    }
}
