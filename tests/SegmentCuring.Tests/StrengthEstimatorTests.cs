using HydraulicMonitor.Curing;
using Xunit;

namespace SegmentCuring.Tests;

public class StrengthEstimatorTests
{
    [Fact]
    public void 默认配方等效龄期符合手算结果()
    {
        var recipe = CuringRecipe.CreateDefault();

        // (25+10)/30*2h + (55+10)/30*3h + 65/30*4h + (25+10)/30*3h = 21.0h
        Assert.Equal(21.0, StrengthEstimator.EquivalentAgeFromRecipe(recipe), 3);
    }

    [Fact]
    public void 强度推定按对数公式并截断()
    {
        Assert.Equal(0, StrengthEstimator.EstimateMpa(0.5));
        Assert.Equal(27.9, StrengthEstimator.EstimateMpa(21.0), 1);
        Assert.Equal(60.0, StrengthEstimator.EstimateMpa(10000));
    }
}
