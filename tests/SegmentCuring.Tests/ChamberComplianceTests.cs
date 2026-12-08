using HydraulicMonitor.Curing;
using HydraulicMonitor.Domain.Alarms;
using Xunit;

namespace SegmentCuring.Tests;

public class ChamberComplianceTests
{
    private static CuringChamberSnapshot Snapshot(
        double temp, CuringStage stage = CuringStage.Holding, DateTimeOffset? at = null) =>
        new(
            ChamberNo: "01",
            Name: "养护窑 1",
            TempC: temp,
            HumPct: 95,
            Stage: stage,
            StageElapsedMin: 10,
            StagePlannedMin: 240,
            TempRateCPerHour: 0,
            DoorClosed: true,
            FanRunning: false,
            SteamValveOpen: true,
            Fault: false,
            Heartbeat: 1,
            RecipeNo: "R-01",
            Round: 1,
            TimestampUtc: at ?? DateTimeOffset.UtcNow);

    [Fact]
    public void 恒温段超温在确认延时后触发()
    {
        var rule = new AlarmRule(CuringAlarmCodes.OverTemp, AlarmLevel.Level1,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        var compliance = new ChamberCompliance(CuringRecipe.CreateDefault(), new[] { rule });
        var now = DateTimeOffset.UtcNow;

        Assert.Empty(compliance.EvaluateProcess(Snapshot(61, at: now), now));
        var transitions = compliance.EvaluateProcess(Snapshot(61, at: now.AddSeconds(5)), now.AddSeconds(5));

        Assert.Single(transitions);
        Assert.Equal(AlarmTransitionKind.Raised, transitions[0].Kind);
        Assert.Equal(CuringAlarmCodes.OverTemp, transitions[0].AlarmCode);
    }

    [Fact]
    public void 通信中断按系统规则触发并在恢复帧清除()
    {
        var rule = new AlarmRule(CuringAlarmCodes.CommLoss, AlarmLevel.Level1,
            TimeSpan.FromSeconds(2), TimeSpan.Zero, kind: AlarmKind.System);
        var compliance = new ChamberCompliance(CuringRecipe.CreateDefault(), new[] { rule });
        var now = DateTimeOffset.UtcNow;

        Assert.Empty(compliance.EvaluateSystem(false, now));
        var raised = compliance.EvaluateSystem(false, now.AddSeconds(2));
        Assert.Single(raised);
        Assert.Equal(AlarmTransitionKind.Raised, raised[0].Kind);

        var cleared = compliance.EvaluateSystem(true, now.AddSeconds(4));
        Assert.Single(cleared);
        Assert.Equal(AlarmTransitionKind.Cleared, cleared[0].Kind);
    }

    [Fact]
    public void 故障位映射为一级报警()
    {
        var rule = new AlarmRule(CuringAlarmCodes.Fault, AlarmLevel.Level1, TimeSpan.Zero, TimeSpan.Zero);
        var compliance = new ChamberCompliance(CuringRecipe.CreateDefault(), new[] { rule });
        var now = DateTimeOffset.UtcNow;
        var snap = Snapshot(55, at: now) with { Fault = true };

        var transitions = compliance.EvaluateProcess(snap, now);

        Assert.Single(transitions);
        Assert.Equal(CuringAlarmCodes.Fault, transitions[0].AlarmCode);
    }
}
