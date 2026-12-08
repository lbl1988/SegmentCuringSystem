using ClosedXML.Excel;
using HydraulicMonitor.Curing;

namespace HydraulicMonitor.Web.Services;

/// <summary>养护报表导出（Excel）：管片档案 + 报警记录。</summary>
public sealed class CuringExportService
{
    /// <summary>质检复核导出：检测记录 + 复核流水两个工作表。</summary>
    public byte[] BuildQualityWorkbook(
        IReadOnlyList<QualityInspectionRow> records,
        IReadOnlyList<QualityReviewLogRow> logs)
    {
        using var wb = new XLWorkbook();

        var counts = logs.GroupBy(l => l.InspectionId).ToDictionary(g => g.Key, g => g.Count());
        var ws = wb.AddWorksheet("质检记录");
        string[] headers =
        {
            "管片编号", "检测时间", "AI 结果", "缺陷类型", "置信度",
            "复核人", "复核时间", "复核结论", "复核次数",
        };
        for (var c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];

        var r = 2;
        foreach (var q in records)
        {
            ws.Cell(r, 1).Value = q.SegmentNo;
            ws.Cell(r, 2).Value = q.CheckedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            ws.Cell(r, 3).Value = q.Result;
            ws.Cell(r, 4).Value = q.DefectType ?? "";
            ws.Cell(r, 5).Value = q.Confidence?.ToString("P0") ?? "";
            ws.Cell(r, 6).Value = q.ReviewedBy ?? "";
            ws.Cell(r, 7).Value = q.ReviewedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
            ws.Cell(r, 8).Value = q.ReviewResult ?? "待复核";
            ws.Cell(r, 9).Value = counts.TryGetValue(q.Id, out var n) ? n : 0;
            r++;
        }

        ws.SheetView.FreezeRows(1);
        if (r > 2) ws.Range(1, 1, r - 1, headers.Length).SetAutoFilter();
        ws.Columns().AdjustToContents();

        var ws2 = wb.AddWorksheet("复核流水");
        string[] headers2 = { "管片编号", "检测记录ID", "复核人", "复核时间", "复核结论" };
        for (var c = 0; c < headers2.Length; c++) ws2.Cell(1, c + 1).Value = headers2[c];

        r = 2;
        foreach (var l in logs)
        {
            ws2.Cell(r, 1).Value = l.SegmentNo;
            ws2.Cell(r, 2).Value = l.InspectionId;
            ws2.Cell(r, 3).Value = l.ReviewedBy;
            ws2.Cell(r, 4).Value = l.ReviewedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            ws2.Cell(r, 5).Value = l.ReviewResult;
            r++;
        }

        ws2.SheetView.FreezeRows(1);
        if (r > 2) ws2.Range(1, 1, r - 1, headers2.Length).SetAutoFilter();
        ws2.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    /// <summary>管片追溯页导出：列结构与页面表格一致，直接返回 xlsx 字节。</summary>
    public byte[] BuildSegmentsWorkbook(IReadOnlyList<SegmentRow> segments)
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("管片档案");

        string[] headers =
        {
            "管片编号", "批次", "养护窑", "规格", "入窑时间",
            "出窑时间", "累计时长(min)", "峰值温度(℃)", "推定强度(MPa)", "状态",
        };
        for (var c = 0; c < headers.Length; c++)
        {
            ws.Cell(1, c + 1).Value = headers[c];
        }

        var header = ws.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#0F1C33");
        header.Style.Font.FontColor = XLColor.FromHtml("#60A5FA");

        var r = 2;
        foreach (var s in segments)
        {
            ws.Cell(r, 1).Value = s.SegmentNo;
            ws.Cell(r, 2).Value = s.BatchNo;
            ws.Cell(r, 3).Value = s.ChamberNo;
            ws.Cell(r, 4).Value = s.Spec;
            ws.Cell(r, 5).Value = s.InAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            ws.Cell(r, 6).Value = s.OutAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
            if (s.TotalMinutes is { } tm) ws.Cell(r, 7).Value = tm;
            if (s.PeakTemp is { } pk) ws.Cell(r, 8).Value = pk;
            if (s.StrengthEstimate is { } st) ws.Cell(r, 9).Value = st;
            ws.Cell(r, 10).Value = s.Status;
            r++;
        }

        ws.SheetView.FreezeRows(1);
        if (r > 2) ws.Range(1, 1, r - 1, headers.Length).SetAutoFilter();
        ws.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public byte[] BuildReportWorkbook(
        IReadOnlyList<SegmentRow> segments,
        IReadOnlyList<CuringAlarmRow> alarms)
    {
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

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
