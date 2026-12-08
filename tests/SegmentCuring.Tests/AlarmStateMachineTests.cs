using HydraulicMonitor.Domain.Alarms;
using Xunit;

namespace SegmentCuring.Tests;

public class AlarmStateMachineTests
{
    private static AlarmRule Rule(TimeSpan on, TimeSpan off) =>
        new("ALM-TEST", AlarmLevel.Level1, on, off);

    [Fact]
    public void 条件持续达到延时后触发报警()
    {
        var now = DateTimeOffset.UtcNow;
        var machine = new AlarmStateMachine(Rule(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));

        Assert.Null(machine.Evaluate(true, now));
        Assert.Equal(AlarmState.PendingOn, machine.State);

        var raised = machine.Evaluate(true, now.AddSeconds(5));
        Assert.NotNull(raised);
        Assert.Equal(AlarmTransitionKind.Raised, raised!.Kind);
        Assert.Equal(AlarmState.Active, machine.State);
    }

    [Fact]
    public void 延时内条件消失不产生报警()
    {
        var now = DateTimeOffset.UtcNow;
        var machine = new AlarmStateMachine(Rule(TimeSpan.FromSeconds(5), TimeSpan.Zero));

        Assert.Null(machine.Evaluate(true, now));
        Assert.Null(machine.Evaluate(false, now.AddSeconds(2)));
        Assert.Equal(AlarmState.Normal, machine.State);
    }

    [Fact]
    public void 恢复延时为0时条件消失立即恢复()
    {
        var now = DateTimeOffset.UtcNow;
        var machine = new AlarmStateMachine(Rule(TimeSpan.Zero, TimeSpan.Zero));

        Assert.NotNull(machine.Evaluate(true, now));
        var cleared = machine.Evaluate(false, now.AddSeconds(1));

        Assert.NotNull(cleared);
        Assert.Equal(AlarmTransitionKind.Cleared, cleared!.Kind);
        Assert.Equal(AlarmState.Normal, machine.State);
    }
}
