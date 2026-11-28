using Trading.Backtest.Entry;
using Trading.Domain;
using Trading.Domain.Entities;

namespace Trading.Backtest.Data;

/// <summary>The live signal a recorded tick path belongs to (Signals row, IST times).</summary>
public sealed class TickSignalRow
{
    public long Id { get; set; }
    public string Symbol { get; set; } = "";
    public string SignalType { get; set; } = "";
    public DateTime CreatedOn { get; set; }
    /// <summary>Signals.OptionLtp after the fill re-anchor: the premium the live exit ladder measured every level from.</summary>
    public decimal OptionLtp { get; set; }
}

/// <summary>The premiums ExitWorker acted on for one live position, one entry per exit cycle (about one a second).</summary>
public sealed record TickPath(long SignalId, double EntryPremium, DateTime[] TimesIst, double[] OptionLtp, double[] UnderlyingLtp);

/// <summary>
/// Per-second option paths from SignalOptionTicks, found by the replay entry they belong to (same symbol, side and entry minute
/// as a live signal). Ticks exist only for options live actually held, so a replay-only entry never finds one and keeps the
/// minute path.
///
/// No look-ahead beyond what a minute replay already uses: the path is the future of the position after entry, exactly like the
/// OptionMinuteHistory path, only sampled every second. Ticks taken before the entry filled (ORDER_PLACED / PENDING) are dropped:
/// ExitWorker skips the exit ladder on an unfilled entry. Both QUOTE and CHAIN ticks are kept - the ladder acted on both.
/// </summary>
public sealed class TickPathIndex
{
    private readonly Dictionary<(string Symbol, bool IsCall, DateTime Minute), TickPath> _byEntry = new();

    public TickPathIndex(IEnumerable<SignalOptionTick> ticks, IEnumerable<TickSignalRow> signals)
    {
        var bySignal = ticks
            .Where(t => t.OptionLtp > 0 && !IsUnfilled(t.Status))
            .GroupBy(t => t.SignalId)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.TickTime).ToList());

        foreach (var s in signals)
        {
            if (s.OptionLtp <= 0 || !bySignal.TryGetValue(s.Id, out var list) || list.Count == 0)
                continue;
            var isCall = s.SignalType.Equals("CALL", StringComparison.OrdinalIgnoreCase);
            var path = new TickPath(
                s.Id, (double)s.OptionLtp,
                list.Select(t => t.TickTime).ToArray(),
                list.Select(t => (double)t.OptionLtp).ToArray(),
                list.Select(t => (double)t.UnderlyingLtp).ToArray());
            var minute = Truncate(s.CreatedOn);
            _byEntry.TryAdd((s.Symbol.ToUpperInvariant(), isCall, minute), path);
            // A replay entry one minute after the signal's minute is the same trade (same rule as the parity report's matching).
            _byEntry.TryAdd((s.Symbol.ToUpperInvariant(), isCall, minute.AddMinutes(1)), path);
        }
        Count = bySignal.Count;
    }

    /// <summary>Signals with at least one usable tick.</summary>
    public int Count { get; }

    public TickPath? Find(string symbol, TradeSide side, DateTime entryIst) =>
        _byEntry.TryGetValue((symbol.ToUpperInvariant(), side == TradeSide.Call, Truncate(entryIst)), out var p) ? p : null;

    internal static bool IsUnfilled(string? status) =>
        string.Equals(status, SignalStatus.OrderPlaced, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, SignalStatus.Pending, StringComparison.OrdinalIgnoreCase);

    private static DateTime Truncate(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Kind);
}
