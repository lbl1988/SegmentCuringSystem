using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Contracts.Plc;
using Serilog;

namespace HydraulicMonitor.Application.Thresholds;

/// <summary>
/// 阈值写入应用服务。流程（规格书 5.4）：
///   1. 校验（范围 + 回差关系）
///   2. 读 DB2 旧阈值（拿 ConfigVersion）
///   3. 新值 ConfigVersion = old + 1；32767 → 1
///   4. 调 driver.WriteThresholdsAsync（内部整块写 + 回读比对）
///   5. 失败重试 1 次（重新 ReadThresholdsAsync 拿最新版本号）
///   6. 写审计日志
/// </summary>
public sealed class ThresholdWriteService
{
    private readonly IPlcDriver _driver;
    private readonly IAuditLogRepository _auditLogRepo;
    private readonly ILogger _log;

    public ThresholdWriteService(
        IPlcDriver driver,
        IAuditLogRepository auditLogRepo,
        ILogger log)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _auditLogRepo = auditLogRepo ?? throw new ArgumentNullException(nameof(auditLogRepo));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// 工程师下发阈值。
    /// </summary>
    /// <param name="desired">工程师填写的新阈值（ConfigVersion 字段会被忽略，由服务自动管理）</param>
    /// <param name="operatorName">操作人，写审计日志用</param>
    /// <param name="forceIgnoreWarnings">为 true 时忽略回差警告（管理员强制下发场景）</param>
    /// <returns>实际写入 PLC 的阈值（含最终 ConfigVersion）</returns>
    /// <exception cref="ThresholdValidationException">校验失败（errors 存在）时抛</exception>
    /// <exception cref="PlcNotConnectedException">PLC 未连接时抛</exception>
    public async Task<PlcThresholds> WriteAsync(
        PlcThresholds desired,
        string operatorName,
        bool forceIgnoreWarnings = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorName);

        // 1. 校验
        var validation = ThresholdValidationService.Validate(desired);
        if (!validation.IsValid)
        {
            throw new ThresholdValidationException(validation.Errors.ToArray(), validation.Warnings.ToArray());
        }

        if (!forceIgnoreWarnings && validation.Warnings.Count > 0)
        {
            // 规格书 5.3：回差警告默认阻止下发，除非管理员强制
            throw new ThresholdValidationException(
                Array.Empty<string>(),
                validation.Warnings.ToArray(),
                needsConfirmation: true);
        }

        // 2. 断线时禁止下发（规格书 5.7）
        if (_driver.ConnectionState != PlcConnectionState.Connected)
        {
            throw new PlcNotConnectedException("PLC 未连接，阈值下发被拒绝。");
        }

        // 3. 读旧值
        var oldThresholds = await _driver.ReadThresholdsAsync(ct).ConfigureAwait(false);

        // 4. ConfigVersion +1（32767 回到 1）
        var newConfigVersion = (short)(oldThresholds.ConfigVersion == short.MaxValue ? 1 : oldThresholds.ConfigVersion + 1);
        var toWrite = desired with { ConfigVersion = newConfigVersion };

        // 5. 写入（driver 内部已做回读比对）
        PlcThresholds? actualWritten = null;
        Exception? firstTryException = null;

        try
        {
            await _driver.WriteThresholdsAsync(toWrite, ct).ConfigureAwait(false);
            actualWritten = await _driver.ReadThresholdsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            firstTryException = ex;
            _log.Warning(ex, "阈值写入首次失败，准备重试 1 次");

            // 6. 重试 1 次：重新读版本号
            try
            {
                var refreshed = await _driver.ReadThresholdsAsync(ct).ConfigureAwait(false);
                newConfigVersion = (short)(refreshed.ConfigVersion == short.MaxValue ? 1 : refreshed.ConfigVersion + 1);
                toWrite = desired with { ConfigVersion = newConfigVersion };

                await _driver.WriteThresholdsAsync(toWrite, ct).ConfigureAwait(false);
                actualWritten = await _driver.ReadThresholdsAsync(ct).ConfigureAwait(false);
            }
            catch (Exception retryEx) when (retryEx is not OperationCanceledException)
            {
                // 两次都失败，写审计并抛
                await WriteAuditAsync(
                    operatorName,
                    oldThresholds,
                    toWrite,
                    result: "Fail",
                    message: $"两次尝试均失败：{firstTryException.Message} / {retryEx.Message}",
                    ct).ConfigureAwait(false);

                throw new ThresholdWriteFailedException(
                    "阈值下发失败，PLC 未确认。请检查通信。",
                    firstTryException);
            }
        }

        // 7. 审计日志（成功）
        await WriteAuditAsync(
            operatorName,
            oldThresholds,
            actualWritten,
            result: "Success",
            message: $"ConfigVersion {oldThresholds.ConfigVersion} → {actualWritten.ConfigVersion}",
            ct).ConfigureAwait(false);

        _log.Information("阈值下发成功 by {User}，ConfigVersion {Old} → {New}",
            operatorName, oldThresholds.ConfigVersion, actualWritten.ConfigVersion);

        return actualWritten;
    }

    private async Task WriteAuditAsync(
        string operatorName,
        PlcThresholds? oldT,
        PlcThresholds? newT,
        string result,
        string message,
        CancellationToken ct)
    {
        try
        {
            var row = new AuditLogRow(
                Id: 0,
                TsUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                UserName: operatorName,
                Action: "ThresholdWrite",
                Target: "DB2.HmiConfig",
                OldValue: oldT?.ToString(),
                NewValue: newT?.ToString(),
                Result: result,
                Message: message);

            await _auditLogRepo.InsertAsync(row, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 审计写失败不能影响下发主流程
            _log.Error(ex, "阈值写入审计日志失败");
        }
    }
}

/// <summary>阈值校验不通过。Errors 是硬性不允许，Warnings 是建议性；needsConfirmation=true 时表示只需管理员确认即可下发。</summary>
public sealed class ThresholdValidationException : Exception
{
    public string[] Errors { get; }
    public string[] Warnings { get; }
    public bool NeedsConfirmation { get; }

    public ThresholdValidationException(string[] errors, string[] warnings, bool needsConfirmation = false)
        : base(
            needsConfirmation
                ? $"阈值校验给出警告，需要确认才能下发：{string.Join("; ", warnings)}"
                : $"阈值校验失败：{string.Join("; ", errors)}")
    {
        Errors = errors;
        Warnings = warnings;
        NeedsConfirmation = needsConfirmation;
    }
}

/// <summary>PLC 未连接时尝试写入阈值。</summary>
public sealed class PlcNotConnectedException : Exception
{
    public PlcNotConnectedException(string message) : base(message) { }
}

/// <summary>阈值写入失败（两次尝试）。</summary>
public sealed class ThresholdWriteFailedException : Exception
{
    public ThresholdWriteFailedException(string message, Exception inner) : base(message, inner) { }
}
