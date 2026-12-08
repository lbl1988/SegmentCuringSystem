namespace HydraulicMonitor.Curing;

/// <summary>
/// 养护窑数据驱动抽象：模拟驱动与真实 S7 驱动均实现本接口。
/// 上层 CuringMonitorService 只依赖此接口。
/// </summary>
public interface ICuringDriver
{
    /// <summary>养护窑数量。</summary>
    int ChamberCount { get; }

    /// <summary>当前可用的养护配方集合。</summary>
    IReadOnlyList<CuringRecipe> Recipes { get; }

    /// <summary>读取全部窑的当前采样。tickSeconds 为本次轮询的真实间隔秒数。</summary>
    Task<IReadOnlyList<CuringChamberSnapshot>> ReadAllAsync(
        double tickSeconds, CancellationToken cancellationToken = default);

    /// <summary>下发/更新配方（模拟驱动更新内存，S7 驱动写 PLC DB）。</summary>
    Task UpdateRecipeAsync(string recipeNo, CuringRecipe recipe, CancellationToken cancellationToken = default);
}
