namespace Trading.Backtest.Data;

/// <summary>One index tick (MarketTicks row), IST.</summary>
public sealed record IndexTickRow(string Symbol, DateTime TickTime, decimal LastPrice);

/// <summary>
/// Read-only index over MarketTicks (about one tick a second per index, kept 7 days by TickRetentionWorker). It exists so the replay
/// can ask the question StaleEntryGate asks live: "what was the latest index tick at that moment?". The 1-minute bars cannot answer
/// that, which is why the gate was never replayed.
/// </summary>
public sealed class IndexTickIndex
{
    private readonly Dictionary<string, (DateTime[] Times, decimal[] Prices)> _bySymbol = new(StringComparer.OrdinalIgnoreCase);

    public IndexTickIndex(IEnumerable<IndexTickRow> ticks)
    {
        foreach (var g in ticks.Where(t => t.LastPrice > 0).GroupBy(t => t.Symbol, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = g.OrderBy(t => t.TickTime).ToArray();
            _bySymbol[g.Key] = (ordered.Select(t => t.TickTime).ToArray(), ordered.Select(t => t.LastPrice).ToArray());
        }
        Count = _bySymbol.Values.Sum(v => v.Times.Length);
    }

    public int Count { get; }

    /// <summary>
    /// The newest tick at or before <paramref name="istTime"/>, like the live gate's "latest tick". Null when there is none within
    /// <paramref name="maxAge"/> (no data for that moment: the gate is then skipped, as live skips it with no usable tick).
    /// </summary>
    public (DateTime Time, decimal Price)? LastAtOrBefore(string symbol, DateTime istTime, TimeSpan maxAge)
    {
        if (!_bySymbol.TryGetValue(symbol, out var s) || s.Times.Length == 0)
            return null;

        var idx = Array.BinarySearch(s.Times, istTime);
        if (idx < 0) idx = ~idx - 1;
        if (idx < 0 || istTime - s.Times[idx] > maxAge)
            return null;

        return (s.Times[idx], s.Prices[idx]);
    }
}
