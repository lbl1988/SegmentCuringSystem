using ClosedXML.Excel;
using HydraulicMonitor.Curing;

namespace HydraulicMonitor.Web.Services;

/// <summary>养护报表导出（Excel）：管片档案 + 报警记录。</summary>
public sealed class CuringExportService
{
    public string ExportReport(
        IReadOnlyList<SegmentRow> segments,
        IReadOnlyList<CuringAlarmRow> alarms,
        string outputDir)
    {
        Directory.CreateDirectory(outputDir);

        using var wb = new XLWorkbook();

        var ws1 = wb.AddWorksheet("管片档案");
        ws1.Cell(1, 1).Value = "管片编号"; ws1.Cell(1, 2).Value = "批次";
        ws1.Cell(1, 3).Value = "养护窑"; ws1.Cell(1, 4).Value = "规格";
        ws1.Cell(1, 5).Value = "入窑时间"; ws1.Cell(1, 6).Value = "出窑时间";
        ws1.Cell(1, 7).Value = "峰值温度℃"; ws1.Cell(1, 8).Value = "累计时长min";
        ws1.Cell(1, 9).Value = "状态";
        ws1.Range(1, 1, 1, 9).Style.Font.Bold = true;

        var r = 2;
        foreach (var s in segments)
        {
            ws1.Cell(r, 1).Value = s.SegmentNo;
            ws1.Cell(r, 2).Value = s.BatchNo;
            ws1.Cell(r, 3).Value = s.ChamberNo;
            ws1.Cell(r, 4).Value = s.Spec;
            ws1.Cell(r, 5).Value = s.InAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            ws1.Cell(r, 6).Value = s.OutAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
            if (s.PeakTemp is { } pk) ws1.Cell(r, 7).Value = pk;
            if (s.TotalMinutes is { } tm) ws1.Cell(r, 8).Value = tm;
            ws1.Cell(r, 9).Value = s.Status;
            r++;
        }
        ws1.Columns().AdjustToContents();

        var ws2 = wb.AddWorksheet("报警记录");
        ws2.Cell(1, 1).Value = "报警代码"; ws2.Cell(1, 2).Value = "养护窑";
        ws2.Cell(1, 3).Value = "级别"; ws2.Cell(1, 4).Value = "消息";
        ws2.Cell(1, 5).Value = "发生时间"; ws2.Cell(1, 6).Value = "恢复时间";
        ws2.Cell(1, 7).Value = "触发值"; ws2.Cell(1, 8).Value = "阈值";
        ws2.Cell(1, 9).Value = "确认人";
        ws2.Range(1, 1, 1, 9).Style.Font.Bold = true;

        r = 2;
        foreach (var a in alarms)
        {
            ws2.Cell(r, 1).Value = a.AlarmCode;
            ws2.Cell(r, 2).Value = a.ChamberNo;
            ws2.Cell(r, 3).Value = a.Level == 1 ? "一级" : "二级";
            ws2.Cell(r, 4).Value = a.Message;
            ws2.Cell(r, 5).Value = a.RaisedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            ws2.Cell(r, 6).Value = a.ClearedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
            if (a.TriggerValue is { } tv) ws2.Cell(r, 7).Value = tv;
            if (a.Threshold is { } th) ws2.Cell(r, 8).Value = th;
            ws2.Cell(r, 9).Value = a.AckedBy ?? "";
            r++;
        }
        ws2.Columns().AdjustToContents();

        var fileName = $"curing_report_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
        var path = Path.Combine(outputDir, fileName);
        wb.SaveAs(path);
        return fileName;
    }
}
