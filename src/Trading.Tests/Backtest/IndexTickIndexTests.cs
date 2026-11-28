using Trading.Backtest.Data;
using Trading.Domain;
using Trading.Worker.SignalGates;
using Xunit;

namespace Trading.Tests.Backtest;

/// <summary>
/// The index-tick lookup behind the StaleEntryGate replay (--stale-entry-replay), plus the real 2026-11-27 NIFTY 10:45 block
/// reproduced from recorded ticks, so the replay and the live gate are known to read the same maths.
/// </summary>
public class IndexTickIndexTests
{
    private static readonly DateTime T0 = new(2026, 11, 27, 10, 45, 0);

    private static IndexTickIndex Ticks(params (int Second, decimal Price)[] rows) =>
        new(rows.Select(r => new IndexTickRow("NIFTY", T0.AddSeconds(r.Second), r.Price)));

    [Fact]
    public void LastAtOrBefore_ReturnsNewestTickNotAfterTheMoment()
    {
        var idx = Ticks((0, 100m), (1, 101m), (2, 102m), (5, 105m));

        var tick = idx.LastAtOrBefore("NIFTY", T0.AddSeconds(3), TimeSpan.FromSeconds(10));

        Assert.NotNull(tick);
        Assert.Equal(102m, tick!.Value.Price);
        Assert.Equal(T0.AddSeconds(2), tick.Value.Time);
    }

    [Fact]
    public void LastAtOrBefore_NoTickWithinMaxAge_ReturnsNull_SoTheGateIsSkippedAsLive()
    {
        var idx = Ticks((0, 100m));

        Assert.Null(idx.LastAtOrBefore("NIFTY", T0.AddSeconds(30), TimeSpan.FromSeconds(10)));
        Assert.Null(idx.LastAtOrBefore("NIFTY", T0.AddSeconds(-1), TimeSpan.FromSeconds(10)));
        Assert.Null(idx.LastAtOrBefore("SENSEX", T0, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void LastAtOrBefore_IgnoresZeroPriceTicks()
    {
        var idx = Ticks((0, 100m), (1, 0m));

        Assert.Equal(100m, idx.LastAtOrBefore("NIFTY", T0.AddSeconds(1), TimeSpan.FromSeconds(10))!.Value.Price);
        Assert.Equal(1, idx.Count);
    }

    [Fact]
    public void Nifty_20261127_1045_PutPassesAtMinuteStartButIsBlockedAtThe19SecondTick()
    {
        // Live: candle entry 25786.55, stop 25820.68, limit 0.10R. The live block read the 10:45:19 tick (25790.10, 0.104R).
        // The 10:45:00 tick (25787.55) is only 0.03R against the trade, which is why the decision second matters.
        var idx = Ticks((0, 25787.55m), (13, 25787.80m), (16, 25788.95m), (19, 25790.10m));
        const decimal entry = 25786.55m, stop = 25820.68m, limit = 0.10m;

        var atStart = idx.LastAtOrBefore("NIFTY", T0, TimeSpan.FromSeconds(10))!.Value.Price;
        var at19 = idx.LastAtOrBefore("NIFTY", T0.AddSeconds(19), TimeSpan.FromSeconds(10))!.Value.Price;

        Assert.Null(StaleEntryGate.Evaluate(TradingConst.SignalType.PUT, entry, stop, atStart, limit));
        Assert.NotNull(StaleEntryGate.Evaluate(TradingConst.SignalType.PUT, entry, stop, at19, limit));
    }
}
