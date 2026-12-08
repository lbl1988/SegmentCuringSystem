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
            Cache = SqliteCacheMode.Shared,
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
            """;
        await cmd.ExecuteNonQueryAsync(ct);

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

        // 一次性修正：累计时长应当 = 实际出窑时间 - 实际入窑时间（之前版本错存配方理论总时长）
        using (var fixCmd = conn.CreateCommand())
        {
            fixCmd.CommandText = """
                UPDATE CuringSegment
                SET TotalMinutes = CAST((julianday(OutAt) - julianday(InAt)) * 1440 AS INTEGER)
                WHERE OutAt IS NOT NULL AND InAt IS NOT NULL
                """;
            await fixCmd.ExecuteNonQueryAsync(ct);
        }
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
        cmd.CommandText = """
            INSERT INTO CuringAlarm(AlarmCode,ChamberNo,Level,Message,RaisedAt,TriggerValue,Threshold)
            VALUES ($c,$n,$l,$m,$r,$t,$th)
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

    public async Task ClearAlarmAsync(string code, string chamberNo, DateTimeOffset clearedAt, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE CuringAlarm SET ClearedAt=$at
            WHERE Id = (SELECT Id FROM CuringAlarm
                        WHERE AlarmCode=$c AND ChamberNo=$n AND ClearedAt IS NULL
                        ORDER BY Id DESC LIMIT 1)
            """;
        cmd.Parameters.AddWithValue("$at", clearedAt.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$c", code);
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
        cmd.CommandText = """
            INSERT OR REPLACE INTO CuringSegment(SegmentNo,BatchNo,ChamberNo,Spec,InAt,OutAt,PeakTemp,TotalMinutes,Status,StrengthEstimate)
            VALUES ($no,$b,$c,$sp,$in,$out,$pk,$tm,$st,$se)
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

    /// <summary>人工复核质检结果（合格放行 / 退回返工）。</summary>
    public async Task ReviewQualityAsync(
        long id, string user, DateTimeOffset at, string reviewResult, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE QualityInspection SET ReviewedBy=$u, ReviewedAt=$at, ReviewResult=$rr
            WHERE Id=$id
            """;
        cmd.Parameters.AddWithValue("$u", user);
        cmd.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$rr", reviewResult);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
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

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }
}
