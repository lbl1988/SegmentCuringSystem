using System.Buffers.Binary;

namespace HydraulicMonitor.Curing;

/// <summary>
/// 管片养护窑 S7 驱动：每窑一个 DB（默认 DB100 起，32 字节），整块读取。
/// 字节布局（与方案 5.1 一致）：
///   DBD0 Temp(Real) / DBD4 Hum(Real) / DBD8 SteamPressure(Real)
///   DBW12 Stage(Int) / DBW14 StageElapsedMin(Int) / DBW16 RecipeIdx(Int)
///   DBX18.0 窑门关闭 / .1 风机 / .2 蒸汽阀 / .3 故障
///   DBW20 ValveOpenPct(Int) / DBW22 Heartbeat(Int) / DBW24 Round(Int)
/// 温度速率由驱动用两次采样的真实时间差计算。
/// </summary>
public sealed class S7CuringDriver : ICuringDriver, IAsyncDisposable
{
    public const int BaseDbNumber = 100;
    public const int ChamberByteLength = 32;

    private readonly string _ipAddress;
    private readonly global::S7.Net.CpuType _cpuType;
    private readonly int _rack;
    private readonly int _slot;
    private readonly int _chamberCount;

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly Dictionary<int, (double Temp, DateTimeOffset At)> _prev = new();

    private readonly List<CuringRecipe> _recipes = new()
    {
        CuringRecipe.CreateDefault("R-01", "标准蒸养", "Φ6.2m 管片"),
        CuringRecipe.CreateDefault("R-02", "早强蒸养", "Φ5.4m 管片"),
    };

    private global::S7.Net.Plc? _plc;
    private bool _disposed;

    public S7CuringDriver(
        string ipAddress,
        int chamberCount = 12,
        global::S7.Net.CpuType cpuType = global::S7.Net.CpuType.S71200,
        int rack = 0,
        int slot = 1)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
            throw new ArgumentException("PLC IP 地址不能为空。", nameof(ipAddress));

        _ipAddress = ipAddress;
        _chamberCount = chamberCount;
        _cpuType = cpuType;
        _rack = rack;
        _slot = slot;
    }

    public int ChamberCount => _chamberCount;

    public IReadOnlyList<CuringRecipe> Recipes => _recipes;

    public async Task<IReadOnlyList<CuringChamberSnapshot>> ReadAllAsync(
        double tickSeconds, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = new List<CuringChamberSnapshot>(_chamberCount);
            for (var i = 0; i < _chamberCount; i++)
            {
                var bytes = await _plc!.ReadBytesAsync(
                    global::S7.Net.DataType.DataBlock,
                    BaseDbNumber + i,
                    startByteAdr: 0,
                    count: ChamberByteLength,
                    cancellationToken).ConfigureAwait(false);

                list.Add(Parse(i, bytes));
            }
            return list;
        }
        catch (Exception ex)
        {
            // 断线：关闭连接，下一轮重连
            CloseQuietly();
            throw new InvalidOperationException($"读取养护窑 PLC 失败：{ex.Message}", ex);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>更新内存配方缓存。（写 PLC 配方 DB 需按现场 DB 设计实现，此处保留接口）</summary>
    public Task UpdateRecipeAsync(string recipeNo, CuringRecipe recipe, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var idx = _recipes.FindIndex(r => string.Equals(r.RecipeNo, recipeNo, StringComparison.Ordinal));
        if (idx >= 0) _recipes[idx] = recipe;
        else _recipes.Add(recipe);
        return Task.CompletedTask;
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_plc?.IsConnected == true) return;

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_plc?.IsConnected == true) return;

            CloseQuietly();
            _plc = new global::S7.Net.Plc(_cpuType, _ipAddress, (short)_rack, (short)_slot);
            await Task.Run(() => _plc.Open(), ct).ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private CuringChamberSnapshot Parse(int index, byte[] b)
    {
        var temp = (double)BinaryPrimitives.ReadSingleBigEndian(b.AsSpan(0, 4));
        var hum = (double)BinaryPrimitives.ReadSingleBigEndian(b.AsSpan(4, 4));
        var stage = (CuringStage)BinaryPrimitives.ReadInt16BigEndian(b.AsSpan(12, 2));
        var elapsed = BinaryPrimitives.ReadInt16BigEndian(b.AsSpan(14, 2));
        var recipeIdx = BinaryPrimitives.ReadInt16BigEndian(b.AsSpan(16, 2));
        var bits = b[18];
        var heartbeat = BinaryPrimitives.ReadInt16BigEndian(b.AsSpan(22, 2));
        var round = BinaryPrimitives.ReadInt16BigEndian(b.AsSpan(24, 2));
        if (round <= 0) round = 1;

        var recipe = recipeIdx >= 0 && recipeIdx < _recipes.Count ? _recipes[recipeIdx] : _recipes[0];
        var planned = recipe.Stages.FirstOrDefault(x => x.Stage == stage)?.DurationMin ?? 0;

        var now = DateTimeOffset.UtcNow;
        double rate = 0;
        if (_prev.TryGetValue(index, out var prev))
        {
            var hours = (now - prev.At).TotalHours;
            if (hours > 1e-4) rate = Math.Round((temp - prev.Temp) / hours, 1);
        }
        _prev[index] = (temp, now);

        return new CuringChamberSnapshot(
            ChamberNo: $"{index + 1:00}",
            Name: $"养护窑 {index + 1}",
            TempC: Math.Round(temp, 2),
            HumPct: Math.Round(hum, 1),
            Stage: stage is < CuringStage.PreStop or > CuringStage.Completed ? CuringStage.PreStop : stage,
            StageElapsedMin: elapsed < 0 ? 0 : elapsed,
            StagePlannedMin: planned,
            TempRateCPerHour: rate,
            DoorClosed: (bits & 0b0001) != 0,
            FanRunning: (bits & 0b0010) != 0,
            SteamValveOpen: (bits & 0b0100) != 0,
            Fault: (bits & 0b1000) != 0,
            Heartbeat: heartbeat,
            RecipeNo: recipe.RecipeNo,
            Round: round,
            TimestampUtc: now);
    }

    private void CloseQuietly()
    {
        try
        {
            _plc?.Close();
            if (_plc is IDisposable d) d.Dispose();
        }
        catch
        {
            // 忽略关闭异常
        }
        finally
        {
            _plc = null;
        }
    }

    private void EnsureNotDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(S7CuringDriver));
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        CloseQuietly();
        _ioLock.Dispose();
        _connectLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
