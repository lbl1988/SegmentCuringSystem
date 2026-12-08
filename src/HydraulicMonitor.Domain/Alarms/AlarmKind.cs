namespace HydraulicMonitor.Domain.Alarms;

/// <summary>报警来源分类。</summary>
public enum AlarmKind
{
    /// <summary>工艺报警：依赖 PLC 采样值，通信异常时冻结。</summary>
    Process = 0,

    /// <summary>系统报警：依赖通信/PLC 运行健康状态。</summary>
    System = 1,
}
