using Microsoft.Data.Sqlite;

namespace HydraulicMonitor.Curing;

/// <summary>
/// 养护域 SQLite 存储（独立 curing.db，与液压站库互不影响）。
/// 表：CuringCurve / CuringAlarm / CuringSegment。
/// </summary>
public sealed class CuringStore
{
    private readonly string _connectionString;

    public CuringStore(string dbPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA busy_timeout=5000;

            CREATE TABLE IF NOT EXISTS CuringCurve(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TsUtc TEXT NOT NULL,
                ChamberNo TEXT NOT NULL,
                Temp REAL NOT NULL,
                Hum REAL NOT NULL,
                Stage INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_CuringCurve_Chamber_Ts ON CuringCurve(ChamberNo, TsUtc);
            CREATE INDEX IF NOT EXISTS IX_CuringCurve_Chamber_Id ON CuringCurve(ChamberNo, Id DESC);

            CREATE TABLE IF NOT EXISTS CuringAlarm(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AlarmCode TEXT NOT NULL,
                ChamberNo TEXT NOT NULL,
                Level INTEGER NOT NULL,
                Message TEXT NOT NULL,
                RaisedAt TEXT NOT NULL,
                ClearedAt TEXT,
                AckedAt TEXT,
                AckedBy TEXT,
                TriggerValue REAL,
                Threshold REAL
            );
            CREATE INDEX IF NOT EXISTS IX_CuringAlarm_Open ON CuringAlarm(ChamberNo, AlarmCode, ClearedAt);
            CREATE INDEX IF NOT EXISTS IX_CuringAlarm_Raised ON CuringAlarm(RaisedAt);

            CREATE TABLE IF NOT EXISTS CuringBatch(
                BatchNo TEXT PRIMARY KEY,
                ChamberNo TEXT NOT NULL,
                RoundNo INTEGER NOT NULL,
                RecipeNo TEXT NOT NULL,
                StartedAt TEXT NOT NULL,
                EndedAt TEXT,
                PeakTemp REAL
            );
            CREATE INDEX IF NOT EXISTS IX_CuringBatch_Chamber ON CuringBatch(ChamberNo, StartedAt);

            CREATE TABLE IF NOT EXISTS CuringSegment(
                SegmentNo TEXT PRIMARY KEY,
                BatchNo TEXT NOT NULL,
                ChamberNo TEXT NOT NULL,
                Spec TEXT NOT NULL,
                InAt TEXT NOT NULL,
                OutAt TEXT,
                PeakTemp REAL,
                TotalMinutes INTEGER,
                Status TEXT NOT NULL,
                StrengthEstimate REAL
            );
            CREATE INDEX IF NOT EXISTS IX_CuringSegment_Batch ON CuringSegment(BatchNo);
            CREATE INDEX IF NOT EXISTS IX_CuringSegment_InAt ON CuringSegment(InAt DESC);
            CREATE INDEX IF NOT EXISTS IX_CuringSegment_OutAt ON CuringSegment(OutAt);

            CREATE TABLE IF NOT EXISTS CuringRecipeConfig(
                RecipeNo TEXT PRIMARY KEY,
                Json TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS QualityInspection(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SegmentNo TEXT NOT NULL,
                CheckedAt TEXT NOT NULL,
                Result TEXT NOT NULL,
                DefectType TEXT,
                Confidence REAL,
                ReviewedBy TEXT,
                ReviewedAt TEXT,
                ReviewResult TEXT
            );
            CREATE INDEX IF NOT EXISTS IX_Quality_Segment ON QualityInspection(SegmentNo);
            CREATE INDEX IF NOT EXISTS IX_Quality_Checked ON QualityInspection(CheckedAt);

            CREATE TABLE IF NOT EXISTS QualityReviewLog(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                InspectionId INTEGER NOT NULL,
                SegmentNo TEXT NOT NULL,
                ReviewedBy TEXT NOT NULL,
                ReviewedAt TEXT NOT NULL,
                ReviewResult TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_QualityReview_Inspection ON QualityReviewLog(InspectionId);
            """;
        await cmd.ExecuteNonQueryAsync(ct);

        // 旧库补流水：把已经有复核结论但缺少流水记录的行补一条，保证改判历史从升级后连续可查。
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO QualityReviewLog(InspectionId, SegmentNo, ReviewedBy, ReviewedAt, ReviewResult)
            SELECT q.Id, q.SegmentNo, q.ReviewedBy, q.ReviewedAt, q.ReviewResult
            FROM QualityInspection q
            WHERE q.ReviewedAt IS NOT NULL AND q.ReviewedBy IS NOT NULL AND q.ReviewResult IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM QualityReviewLog l WHERE l.InspectionId = q.Id)
            """, ct: ct);

        // 报警对账：重启后状态机归零，历史未恢复记录先统一关闭（条件持续会按确认延时重新触发），
        // 再建立“同一窑 + 同一代码仅一条未恢复”的部分唯一索引，杜绝重复与幽灵报警。
        var reconciledAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        await ExecuteNonQueryAsync(conn,
            "UPDATE CuringAlarm SET ClearedAt=$at WHERE ClearedAt IS NULL", ("$at", reconciledAt), ct);
        await ExecuteNonQueryAsync(conn, """
            CREATE UNIQUE INDEX IF NOT EXISTS UX_CuringAlarm_Open
            ON CuringAlarm(ChamberNo, AlarmCode) WHERE ClearedAt IS NULL
            """, ct: ct);

        // 兼容旧库：补充后加列（失败说明列已存在）
        try
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE CuringSegment ADD COLUMN StrengthEstimate REAL";
            await alter.ExecuteNonQueryAsync(ct);
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }

        // （已废弃）旧版本一次性修正逻辑：
        // 之前版本 Service 层 TotalMinutes 字段错存配方理论时长；
        // 后来又错改回用 Driver 时间戳差值（模拟加速下仅 2 min）。
        // 现在 Service 层直接写 state.Recipe.TotalMinutes（720 min），
        // 本修正 SQL 会把正确值用 julianday 差值再覆盖一次 → 必须移除。
    }

    public async Task AppendCurveAsync(
        IReadOnlyList<(string ChamberNo, double Temp, double Hum, CuringStage Stage, DateTimeOffset AtUtc)> points,
        CancellationToken ct = default)
    {
        if (points.Count == 0) return;

        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "INSERT INTO CuringCurve(TsUtc, ChamberNo, Temp, Hum, Stage) VALUES ($ts,$no,$t,$h,$s)";

        var pTs = cmd.CreateParameter(); pTs.ParameterName = "$ts"; cmd.Parameters.Add(pTs);
        var pNo = cmd.CreateParameter(); pNo.ParameterName = "$no"; cmd.Parameters.Add(pNo);
        var pT = cmd.CreateParameter(); pT.ParameterName = "$t"; cmd.Parameters.Add(pT);
        var pH = cmd.CreateParameter(); pH.ParameterName = "$h"; cmd.Parameters.Add(pH);
        var pS = cmd.CreateParameter(); pS.ParameterName = "$s"; cmd.Parameters.Add(pS);

        foreach (var p in points)
        {
            pTs.Value = p.AtUtc.UtcDateTime.ToString("O");
            pNo.Value = p.ChamberNo;
            pT.Value = p.Temp;
            pH.Value = p.Hum;
            pS.Value = (int)p.Stage;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task InsertAlarmAsync(
        string code, string chamberNo, int level, string message,
        DateTimeOffset raisedAt, double? trigger, double? threshold, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        // 同一窑 + 同一代码只允许一条未恢复记录：重复触发时更新原记录而不是再插一条。
        cmd.CommandText = """
            INSERT INTO CuringAlarm(AlarmCode,ChamberNo,Level,Message,RaisedAt,TriggerValue,Threshold)
            VALUES ($c,$n,$l,$m,$r,$t,$th)
            ON CONFLICT(ChamberNo, AlarmCode) WHERE ClearedAt IS NULL
            DO UPDATE SET
                Level=excluded.Level,
                Message=excluded.Message,
                RaisedAt=excluded.RaisedAt,
                TriggerValue=excluded.TriggerValue,
                Threshold=excluded.Threshold,
                AckedAt=NULL,
                AckedBy=NULL
            """;
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$n", chamberNo);
        cmd.Parameters.AddWithValue("$l", level);
        cmd.Parameters.AddWithValue("$m", message);
        cmd.Parameters.AddWithValue("$r", raisedAt.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$t", (object?)trigger ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$th", (object?)threshold ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>关闭该窑该报警代码下所有未恢复记录（历史遗留重复也能一次清理）。</summary>
    public async Task ClearAlarmAsync(string code, string chamberNo, DateTimeOffset clearedAt, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE CuringAlarm SET ClearedAt=$at
            WHERE AlarmCode=$c AND ChamberNo=$n AND ClearedAt IS NULL
            """;
        cmd.Parameters.AddWithValue("$at", clearedAt.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$n", chamberNo);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>关闭某窑全部未恢复报警（配方热更新重建状态机后使用，避免残留幽灵报警）。</summary>
    public async Task ClearChamberAlarmsAsync(string chamberNo, DateTimeOffset clearedAt, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE CuringAlarm SET ClearedAt=$at WHERE ChamberNo=$n AND ClearedAt IS NULL";
        cmd.Parameters.AddWithValue("$at", clearedAt.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$n", chamberNo);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AckAlarmAsync(long id, string user, DateTimeOffset ackedAt, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE CuringAlarm SET AckedAt=$at, AckedBy=$u WHERE Id=$id AND AckedAt IS NULL";
        cmd.Parameters.AddWithValue("$at", ackedAt.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$u", user);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<CuringAlarmRow>> QueryOpenAlarmsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id,AlarmCode,ChamberNo,Level,Message,RaisedAt,ClearedAt,AckedAt,AckedBy,TriggerValue,Threshold
            FROM CuringAlarm WHERE ClearedAt IS NULL ORDER BY Level, RaisedAt DESC
            """;
        return await ReadAlarmsAsync(cmd, ct);
    }

    public async Task<IReadOnlyList<CuringAlarmRow>> QueryAlarmsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id,AlarmCode,ChamberNo,Level,Message,RaisedAt,ClearedAt,AckedAt,AckedBy,TriggerValue,Threshold
            FROM CuringAlarm WHERE RaisedAt >= $f AND RaisedAt <= $t ORDER BY RaisedAt DESC
            """;
        cmd.Parameters.AddWithValue("$f", from.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$t", to.UtcDateTime.ToString("O"));
        return await ReadAlarmsAsync(cmd, ct);
    }

    public async Task InsertSegmentsAsync(IReadOnlyList<SegmentRow> segments, CancellationToken ct = default)
    {
        if (segments.Count == 0) return;

        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        // 不再使用 INSERT OR REPLACE：重试时忽略已存在的同一管片，绝不覆盖历史档案。
        cmd.CommandText = """
            INSERT INTO CuringSegment(SegmentNo,BatchNo,ChamberNo,Spec,InAt,OutAt,PeakTemp,TotalMinutes,Status,StrengthEstimate)
            VALUES ($no,$b,$c,$sp,$in,$out,$pk,$tm,$st,$se)
            ON CONFLICT(SegmentNo) DO NOTHING
            """;
        var pNo = cmd.CreateParameter(); pNo.ParameterName = "$no"; cmd.Parameters.Add(pNo);
        var pB = cmd.CreateParameter(); pB.ParameterName = "$b"; cmd.Parameters.Add(pB);
        var pC = cmd.CreateParameter(); pC.ParameterName = "$c"; cmd.Parameters.Add(pC);
        var pSp = cmd.CreateParameter(); pSp.ParameterName = "$sp"; cmd.Parameters.Add(pSp);
        var pIn = cmd.CreateParameter(); pIn.ParameterName = "$in"; cmd.Parameters.Add(pIn);
        var pOut = cmd.CreateParameter(); pOut.ParameterName = "$out"; cmd.Parameters.Add(pOut);
        var pPk = cmd.CreateParameter(); pPk.ParameterName = "$pk"; cmd.Parameters.Add(pPk);
        var pTm = cmd.CreateParameter(); pTm.ParameterName = "$tm"; cmd.Parameters.Add(pTm);
        var pSt = cmd.CreateParameter(); pSt.ParameterName = "$st"; cmd.Parameters.Add(pSt);
        var pSe = cmd.CreateParameter(); pSe.ParameterName = "$se"; cmd.Parameters.Add(pSe);

        foreach (var s in segments)
        {
            pNo.Value = s.SegmentNo;
            pB.Value = s.BatchNo;
            pC.Value = s.ChamberNo;
            pSp.Value = s.Spec;
            pIn.Value = s.InAt.UtcDateTime.ToString("O");
            pOut.Value = s.OutAt?.UtcDateTime.ToString("O") ?? (object)DBNull.Value;
            pPk.Value = (object?)s.PeakTemp ?? DBNull.Value;
            pTm.Value = (object?)s.TotalMinutes ?? DBNull.Value;
            pSt.Value = s.Status;
            pSe.Value = (object?)s.StrengthEstimate ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>读取当前最大批次序号（批次号形如 01-B0025，取 -B 之后的数字）。</summary>
    public async Task<int> GetMaxBatchSeqAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(CAST(substr(BatchNo, instr(BatchNo, '-B') + 2) AS INTEGER)), 0) FROM CuringBatch";
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : Convert.ToInt32(value);
    }

    /// <summary>写入/更新批次（幂等，重试安全）。</summary>
    public async Task UpsertBatchAsync(CuringBatchRow batch, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO CuringBatch(BatchNo,ChamberNo,RoundNo,RecipeNo,StartedAt,EndedAt,PeakTemp)
            VALUES ($b,$c,$r,$rc,$s,$e,$p)
            ON CONFLICT(BatchNo) DO UPDATE SET
                RoundNo=excluded.RoundNo,
                RecipeNo=excluded.RecipeNo,
                EndedAt=excluded.EndedAt,
                PeakTemp=excluded.PeakTemp
            """;
        cmd.Parameters.AddWithValue("$b", batch.BatchNo);
        cmd.Parameters.AddWithValue("$c", batch.ChamberNo);
        cmd.Parameters.AddWithValue("$r", batch.RoundNo);
        cmd.Parameters.AddWithValue("$rc", batch.RecipeNo);
        cmd.Parameters.AddWithValue("$s", batch.StartedAt.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$e", (object?)batch.EndedAt?.UtcDateTime.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$p", (object?)batch.PeakTemp ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// 一个事务内完成：结束旧批次 → 写入新批次 → 写入 6 片管片档案。
    /// 调用方只有在本次调用成功后才提交内存批次状态，失败可安全重试（全部语句幂等）。
    /// </summary>
    public async Task SaveBatchCompletionAsync(
        CuringBatchRow newBatch,
        IReadOnlyList<SegmentRow> segments,
        string? endedBatchNo,
        DateTimeOffset endedAt,
        double endedPeak,
        CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        if (!string.IsNullOrEmpty(endedBatchNo))
        {
            await using var end = conn.CreateCommand();
            end.Transaction = tx;
            end.CommandText = "UPDATE CuringBatch SET EndedAt=$e, PeakTemp=$p WHERE BatchNo=$b";
            end.Parameters.AddWithValue("$e", endedAt.UtcDateTime.ToString("O"));
            end.Parameters.AddWithValue("$p", endedPeak);
            end.Parameters.AddWithValue("$b", endedBatchNo);
            await end.ExecuteNonQueryAsync(ct);
        }

        await using (var batch = conn.CreateCommand())
        {
            batch.Transaction = tx;
            batch.CommandText = """
                INSERT INTO CuringBatch(BatchNo,ChamberNo,RoundNo,RecipeNo,StartedAt,EndedAt,PeakTemp)
                VALUES ($b,$c,$r,$rc,$s,NULL,$p)
                ON CONFLICT(BatchNo) DO UPDATE SET
                    RoundNo=excluded.RoundNo,
                    RecipeNo=excluded.RecipeNo,
                    PeakTemp=excluded.PeakTemp
                """;
            batch.Parameters.AddWithValue("$b", newBatch.BatchNo);
            batch.Parameters.AddWithValue("$c", newBatch.ChamberNo);
            batch.Parameters.AddWithValue("$r", newBatch.RoundNo);
            batch.Parameters.AddWithValue("$rc", newBatch.RecipeNo);
            batch.Parameters.AddWithValue("$s", newBatch.StartedAt.UtcDateTime.ToString("O"));
            batch.Parameters.AddWithValue("$p", newBatch.PeakTemp ?? (object)DBNull.Value);
            await batch.ExecuteNonQueryAsync(ct);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO CuringSegment(SegmentNo,BatchNo,ChamberNo,Spec,InAt,OutAt,PeakTemp,TotalMinutes,Status,StrengthEstimate)
                VALUES ($no,$b,$c,$sp,$in,$out,$pk,$tm,$st,$se)
                ON CONFLICT(SegmentNo) DO NOTHING
                """;
            var pNo = cmd.CreateParameter(); pNo.ParameterName = "$no"; cmd.Parameters.Add(pNo);
            var pB = cmd.CreateParameter(); pB.ParameterName = "$b"; cmd.Parameters.Add(pB);
            var pC = cmd.CreateParameter(); pC.ParameterName = "$c"; cmd.Parameters.Add(pC);
            var pSp = cmd.CreateParameter(); pSp.ParameterName = "$sp"; cmd.Parameters.Add(pSp);
            var pIn = cmd.CreateParameter(); pIn.ParameterName = "$in"; cmd.Parameters.Add(pIn);
            var pOut = cmd.CreateParameter(); pOut.ParameterName = "$out"; cmd.Parameters.Add(pOut);
            var pPk = cmd.CreateParameter(); pPk.ParameterName = "$pk"; cmd.Parameters.Add(pPk);
            var pTm = cmd.CreateParameter(); pTm.ParameterName = "$tm"; cmd.Parameters.Add(pTm);
            var pSt = cmd.CreateParameter(); pSt.ParameterName = "$st"; cmd.Parameters.Add(pSt);
            var pSe = cmd.CreateParameter(); pSe.ParameterName = "$se"; cmd.Parameters.Add(pSe);

            foreach (var s in segments)
            {
                pNo.Value = s.SegmentNo;
                pB.Value = s.BatchNo;
                pC.Value = s.ChamberNo;
                pSp.Value = s.Spec;
                pIn.Value = s.InAt.UtcDateTime.ToString("O");
                pOut.Value = s.OutAt?.UtcDateTime.ToString("O") ?? (object)DBNull.Value;
                pPk.Value = (object?)s.PeakTemp ?? DBNull.Value;
                pTm.Value = (object?)s.TotalMinutes ?? DBNull.Value;
                pSt.Value = s.Status;
                pSe.Value = (object?)s.StrengthEstimate ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>回写质检结论到管片档案状态。</summary>
    public async Task UpdateSegmentStatusAsync(string segmentNo, string status, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE CuringSegment SET Status=$st WHERE SegmentNo=$no";
        cmd.Parameters.AddWithValue("$st", status);
        cmd.Parameters.AddWithValue("$no", segmentNo);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<SegmentRow>> QuerySegmentsAsync(int limit = 200, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT SegmentNo,BatchNo,ChamberNo,Spec,InAt,OutAt,PeakTemp,TotalMinutes,Status,StrengthEstimate
            FROM CuringSegment ORDER BY InAt DESC LIMIT $l
            """;
        cmd.Parameters.AddWithValue("$l", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<SegmentRow>();
        while (await r.ReadAsync(ct)) list.Add(ReadSegment(r));
        return list;
    }

    /// <summary>
    /// KPI 聚合统计：一次 SQL 得到累计/当日/合格数/平均峰值 + 最近 N 天完工数，
    /// 不再先取 1000 行再在内存统计；"当日"边界由调用方按东八区计算后传入 UTC 区间。
    /// </summary>
    public async Task<CuringKpiStats> QueryKpiStatsAsync(
        DateTimeOffset todayStartUtc, DateTimeOffset todayEndUtc,
        TimeSpan localOffset, int dailyDays = 7, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);

        int total, today, pass;
        double? avg;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COUNT(*),
                       COALESCE(SUM(CASE WHEN OutAt >= $a AND OutAt < $b THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN Status='合格' THEN 1 ELSE 0 END), 0),
                       AVG(PeakTemp)
                FROM CuringSegment
                """;
            cmd.Parameters.AddWithValue("$a", todayStartUtc.UtcDateTime.ToString("O"));
            cmd.Parameters.AddWithValue("$b", todayEndUtc.UtcDateTime.ToString("O"));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            total = r.GetInt32(0);
            today = r.GetInt32(1);
            pass = r.GetInt32(2);
            avg = r.IsDBNull(3) ? null : r.GetDouble(3);
        }

        var from = todayStartUtc.AddDays(-(dailyDays - 1));
        var shift = localOffset >= TimeSpan.Zero
            ? $"+{localOffset.TotalHours:0.#} hours"
            : $"{localOffset.TotalHours:0.#} hours";
        var byDate = new Dictionary<string, int>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT date(OutAt, $shift) AS d, COUNT(*)
                FROM CuringSegment WHERE OutAt >= $f GROUP BY d ORDER BY d
                """;
            cmd.Parameters.AddWithValue("$shift", shift);
            cmd.Parameters.AddWithValue("$f", from.UtcDateTime.ToString("O"));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!r.IsDBNull(0)) byDate[r.GetString(0)] = r.GetInt32(1);
            }
        }

        var daily = new List<int>(dailyDays);
        for (var i = 0; i < dailyDays; i++)
        {
            var date = (todayStartUtc + localOffset).AddDays(-(dailyDays - 1 - i)).ToString("yyyy-MM-dd");
            daily.Add(byDate.GetValueOrDefault(date));
        }

        return new CuringKpiStats(total, today, pass, avg, daily);
    }

    public async Task<SegmentRow?> GetSegmentAsync(string segmentNo, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT SegmentNo,BatchNo,ChamberNo,Spec,InAt,OutAt,PeakTemp,TotalMinutes,Status,StrengthEstimate
            FROM CuringSegment WHERE SegmentNo=$no
            """;
        cmd.Parameters.AddWithValue("$no", segmentNo);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadSegment(r) : null;
    }

    /// <summary>保存配方（JSON 序列化，按配方号覆盖）。</summary>
    public async Task SaveRecipeAsync(string recipeNo, string json, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO CuringRecipeConfig(RecipeNo, Json, UpdatedAt) VALUES ($n,$j,$u)
            ON CONFLICT(RecipeNo) DO UPDATE SET Json=$j, UpdatedAt=$u
            """;
        cmd.Parameters.AddWithValue("$n", recipeNo);
        cmd.Parameters.AddWithValue("$j", json);
        cmd.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>读取已保存的配方 JSON，未保存过返回 null。</summary>
    public async Task<string?> LoadRecipeJsonAsync(string recipeNo, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Json FROM CuringRecipeConfig WHERE RecipeNo=$n";
        cmd.Parameters.AddWithValue("$n", recipeNo);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<IReadOnlyList<(DateTimeOffset AtUtc, double Temp, double Hum, int Stage)>> QueryCurveAsync(        string chamberNo, int limit = 600, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT TsUtc,Temp,Hum,Stage FROM CuringCurve
            WHERE ChamberNo=$n ORDER BY Id DESC LIMIT $l
            """;
        cmd.Parameters.AddWithValue("$n", chamberNo);
        cmd.Parameters.AddWithValue("$l", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<(DateTimeOffset, double, double, int)>();
        while (await r.ReadAsync(ct))
        {
            list.Add((DateTimeOffset.Parse(r.GetString(0)), r.GetDouble(1), r.GetDouble(2), r.GetInt32(3)));
        }
        list.Reverse();
        return list;
    }

    /// <summary>写入一条视觉检测结果（真实 AI 模型可通过 REST 上报）。</summary>
    public async Task InsertQualityAsync(
        string segmentNo, DateTimeOffset checkedAt, string result,
        string? defectType, double? confidence, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO QualityInspection(SegmentNo,CheckedAt,Result,DefectType,Confidence)
            VALUES ($n,$at,$r,$d,$c)
            """;
        cmd.Parameters.AddWithValue("$n", segmentNo);
        cmd.Parameters.AddWithValue("$at", checkedAt.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$r", result);
        cmd.Parameters.AddWithValue("$d", (object?)defectType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c", (object?)confidence ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<QualityInspectionRow>> QueryQualityAsync(
        int limit = 200, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id,SegmentNo,CheckedAt,Result,DefectType,Confidence,ReviewedBy,ReviewedAt,ReviewResult
            FROM QualityInspection ORDER BY CheckedAt DESC LIMIT $l
            """;
        cmd.Parameters.AddWithValue("$l", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<QualityInspectionRow>();
        while (await r.ReadAsync(ct))
        {
            list.Add(new QualityInspectionRow(
                Id: r.GetInt64(0),
                SegmentNo: r.GetString(1),
                CheckedAt: DateTimeOffset.Parse(r.GetString(2)),
                Result: r.GetString(3),
                DefectType: r.IsDBNull(4) ? null : r.GetString(4),
                Confidence: r.IsDBNull(5) ? null : r.GetDouble(5),
                ReviewedBy: r.IsDBNull(6) ? null : r.GetString(6),
                ReviewedAt: r.IsDBNull(7) ? null : DateTimeOffset.Parse(r.GetString(7)),
                ReviewResult: r.IsDBNull(8) ? null : r.GetString(8)));
        }
        return list;
    }

    /// <summary>人工复核质检结果：更新最新结论，同时追加一条不可篡改的复核流水（保留改判历史）。</summary>
    public async Task ReviewQualityAsync(
        long id, string segmentNo, string user, DateTimeOffset at, string reviewResult,
        CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var update = conn.CreateCommand())
        {
            update.Transaction = (SqliteTransaction)tx;
            update.CommandText = """
                UPDATE QualityInspection SET ReviewedBy=$u, ReviewedAt=$at, ReviewResult=$rr
                WHERE Id=$id
                """;
            update.Parameters.AddWithValue("$u", user);
            update.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
            update.Parameters.AddWithValue("$rr", reviewResult);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(ct);
        }

        await using (var log = conn.CreateCommand())
        {
            log.Transaction = (SqliteTransaction)tx;
            log.CommandText = """
                INSERT INTO QualityReviewLog(InspectionId, SegmentNo, ReviewedBy, ReviewedAt, ReviewResult)
                VALUES($id, $seg, $u, $at, $rr)
                """;
            log.Parameters.AddWithValue("$id", id);
            log.Parameters.AddWithValue("$seg", segmentNo);
            log.Parameters.AddWithValue("$u", user);
            log.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
            log.Parameters.AddWithValue("$rr", reviewResult);
            await log.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>复核流水（按时间倒序），用于页面展示与导出。</summary>
    public async Task<IReadOnlyList<QualityReviewLogRow>> QueryQualityReviewLogsAsync(
        int limit = 2000, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, InspectionId, SegmentNo, ReviewedBy, ReviewedAt, ReviewResult
            FROM QualityReviewLog ORDER BY Id DESC LIMIT $l
            """;
        cmd.Parameters.AddWithValue("$l", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<QualityReviewLogRow>();
        while (await r.ReadAsync(ct))
        {
            list.Add(new QualityReviewLogRow(
                Id: r.GetInt64(0),
                InspectionId: r.GetInt64(1),
                SegmentNo: r.GetString(2),
                ReviewedBy: r.GetString(3),
                ReviewedAt: DateTimeOffset.Parse(r.GetString(4)),
                ReviewResult: r.GetString(5)));
        }
        return list;
    }

    private static SegmentRow ReadSegment(SqliteDataReader r) => new(
        SegmentNo: r.GetString(0),
        BatchNo: r.GetString(1),
        ChamberNo: r.GetString(2),
        Spec: r.GetString(3),
        InAt: DateTimeOffset.Parse(r.GetString(4)),
        OutAt: r.IsDBNull(5) ? null : DateTimeOffset.Parse(r.GetString(5)),
        PeakTemp: r.IsDBNull(6) ? null : r.GetDouble(6),
        TotalMinutes: r.IsDBNull(7) ? null : r.GetInt32(7),
        Status: r.GetString(8),
        StrengthEstimate: r.IsDBNull(9) ? null : r.GetDouble(9));

    private static async Task<IReadOnlyList<CuringAlarmRow>> ReadAlarmsAsync(
        SqliteCommand cmd, CancellationToken ct)
    {
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<CuringAlarmRow>();
        while (await r.ReadAsync(ct))
        {
            list.Add(new CuringAlarmRow(
                Id: r.GetInt64(0),
                AlarmCode: r.GetString(1),
                ChamberNo: r.GetString(2),
                Level: r.GetInt32(3),
                Message: r.GetString(4),
                RaisedAt: DateTimeOffset.Parse(r.GetString(5)),
                ClearedAt: r.IsDBNull(6) ? null : DateTimeOffset.Parse(r.GetString(6)),
                AckedAt: r.IsDBNull(7) ? null : DateTimeOffset.Parse(r.GetString(7)),
                AckedBy: r.IsDBNull(8) ? null : r.GetString(8),
                TriggerValue: r.IsDBNull(9) ? null : r.GetDouble(9),
                Threshold: r.IsDBNull(10) ? null : r.GetDouble(10)));
        }
        return list;
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection conn, string sql,
        (string Name, object? Value)? parameter = null,
        CancellationToken ct = default)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (parameter is { } p) cmd.Parameters.AddWithValue(p.Name, p.Value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }
}
