using Harness.UI.Components.Meta;

namespace Harness.Tests;

public class MetaChatFeedScrollTests
{
    /// <summary>
    /// The re-pin distance must stay small: at 400px one or two wheel ticks up still counted as
    /// "near the bottom", and the next resize (stream, spinner, image) yanked the reader back down.
    /// </summary>
    [Fact]
    public void RepinPx_is_a_small_threshold_well_under_one_wheel_tick()
    {
        Assert.InRange(MetaChatFeed.RepinPx, 24, 48);
    }
}
