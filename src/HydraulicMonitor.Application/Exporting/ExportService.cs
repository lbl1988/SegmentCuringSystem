using ClosedXML.Excel;
using HydraulicMonitor.Contracts.Infrastructure;
using Serilog;

namespace HydraulicMonitor.Application.Exporting;

/// <summary>
/// Excel 导出服务（规格书 8.5 / FR-08）：
/// 历史数据导出 .xlsx，支持进度回调与取消；导出行为写审计。
/// 方法本身为 CPU 密集 + IO，调用方（UI）应 Task.Run 到后台线程。
/// </summary>
public sealed class ExportService
{
    private readonly IRealTimeDataRepository _rtRepo;
    private readonly IAuditLogRepository _auditRepo;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    public ExportService(
        IRealTimeDataRepository rtRepo,
        IAuditLogRepository auditRepo,
        ILogger log,
        TimeProvider? timeProvider = null)
    {
        _rtRepo = rtRepo ?? throw new ArgumentNullException(nameof(rtRepo));
        _auditRepo = auditRepo ?? throw new ArgumentNullException(nameof(auditRepo));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 导出指定时间段的历史数据到 Excel。
    /// </summary>
    /// <param name="progress">进度回调 0.0~1.0（按已写行数估算）。</param>
    /// <param name="ct">取消令牌：取消时抛 OperationCanceledException 并删除半成品文件。</param>
    /// <returns>导出的行数。</returns>
    public async Task<int> ExportHistoryAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string outputPath,
        string operatorName,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorName);

        var rows = await _rtRepo.QueryRangeAsync(from, to, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        try
        {
            using var workbook = new XLWorkbook();
            var ws = workbook.Worksheets.Add("History");

            // 表头
            var headers = new[] { "TsUtc", "Pressure(MPa)", "Temperature(℃)", "Level(%)", "PumpRunning", "Quality" };
            for (var c = 0; c < headers.Length; c++)
            {
                var cell = ws.Cell(1, c + 1);
                cell.Value = headers[c];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.LightGray;
            }

            // 数据行：分批写并报告进度
            for (var i = 0; i < rows.Count; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested(); // 每 1024 行检查一次取消

                var r = rows[i];
                var excelRow = i + 2;
                ws.Cell(excelRow, 1).Value = r.TsUtc;
                ws.Cell(excelRow, 2).Value = r.Pressure;
                ws.Cell(excelRow, 3).Value = r.Temperature;
                ws.Cell(excelRow, 4).Value = r.Level;
                ws.Cell(excelRow, 5).Value = r.PumpRunning;
                ws.Cell(excelRow, 6).Value = r.Quality;

                if ((i & 0x3FF) == 0 && rows.Count > 0)
                {
                    progress?.Report((double)i / rows.Count * 0.9); // 数据写入占 90%
                }
            }

            ct.ThrowIfCancellationRequested();
            ws.Columns().AdjustToContents();
            workbook.SaveAs(outputPath);
            progress?.Report(1.0);
        }
        catch (OperationCanceledException)
        {
            TryDelete(outputPath);
            await WriteAuditAsync(operatorName, "Cancel", $"导出取消：{outputPath}", ct).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(outputPath);
            await WriteAuditAsync(operatorName, "Fail", $"导出失败：{ex.Message}", ct).ConfigureAwait(false);
            throw;
        }

        await WriteAuditAsync(operatorName, "Success",
            $"导出 {rows.Count} 行 [{from:yyyy-MM-dd HH:mm}~{to:yyyy-MM-dd HH:mm}] → {outputPath}", ct).ConfigureAwait(false);

        _log.Information("Excel 导出完成：{Count} 行 → {Path}", rows.Count, outputPath);
        return rows.Count;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private async Task WriteAuditAsync(string user, string result, string message, CancellationToken ct)
    {
        try
        {
            await _auditRepo.InsertAsync(new AuditLogRow(
                Id: 0,
                TsUtc: _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                UserName: user,
                Action: "Export",
                Target: "RealTimeData",
                OldValue: null,
                NewValue: null,
                Result: result,
                Message: message), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "导出审计写入失败");
        }
    }
}
