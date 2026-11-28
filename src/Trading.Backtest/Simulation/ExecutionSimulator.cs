
using Trading.Backtest.Data;
using Trading.Backtest.Entry;
using Trading.Backtest.Settings;
using Trading.Domain;
using Trading.Worker.SignalGates;

namespace Trading.Backtest.Simulation;

/// <summary>One symbol's rebuilt decision points plus the 1m bars its trades are replayed on.</summary>
public sealed class SymbolData
{
    public required string Symbol { get; init; }
    public required MarketPoint[] Points { get; init; }
    public required Bar[] Bars { get; init; }
    public required int StrikeInterval { get; init; }
}

public enum PremiumMode
{
    /// <summary>Index move x average delta for every trade.</summary>
    ModelOnly,

    /// <summary>Stored option prices where they cover the trade, else the model.</summary>
    OptionHistoryWhereAvailable,
}

public sealed record SimulationOptions(
    TradeSide Side,
    StopModel StopModel,
    PremiumMode PremiumMode,
    CostModel? Costs,
    Func<MarketPoint, bool>? RejectEntry = null,
    int? MaxTradesPerSymbolDay = null,
    int MaxConcurrentPositions = 1,
    bool PerSymbolSlots = false,
    bool DisableHandoffCooldown = false,
    int? KeepEveryNth = null,
    bool BothSides = false,
    bool LogSignals = false,
    DayRiskLimits? DayRisk = null,
    bool StopFillAtClose = false,
    bool StopTouchLow = false);

/// <summary>
/// The live day-level stops, replayed when supplied (null = not replayed, the old behaviour):
///   ConsecutiveLossGate - the last N closed trades of the IST day, ALL symbols, all losses -> no more trades that day
///     (N from StrategySettings via ConsecutiveLossGate.ResolveLimit; compiled default TradingSettings.MaxConsecLosses);
///   daily loss limit - AdaptiveLotSizingService (EnableDailyLossLimit, budget = Capital x MaxLossPercent / 100).
/// Only trades already closed at the decision time count, as in TradeJournal. Unrealised P&amp;L is taken as 0: with one
/// position slot nothing is open when a new entry is considered.
/// </summary>
public sealed record DayRiskLimits(int CompiledMaxConsecLosses, decimal Capital, decimal MaxLossPercent, bool IsPaper, int CompiledMaxTradesPerDay = 10)
{
    public static DayRiskLimits From(Trading.Infrastructure.TradingSettings t, Trading.Domain.Entities.TradingMode? mode) =>
        new(t.MaxConsecLosses, t.Capital, t.MaxLossPercent, mode == Trading.Domain.Entities.TradingMode.Paper, t.MaxTradesPerDay);
}

/// <summary>
/// Per-signal execution log.
/// </summary>
public sealed record SignalLogRow(
    DateTime TimeIst,
    string Symbol,
    string Side,
    string Path,
    string Outcome,
    string OpenSymbol,
    DateTime? HeldUntilIst,
    DateTime? ExitIst,
    string ExitReason,
    double? PnlRs,
    double? CostRs);

/// <summary>
/// Records every EntryEvaluator decision, including decisions
/// where no signal was produced.
/// </summary>
public sealed record EvaluationLogRow(
    DateTime TimeIst,
    string Symbol,
    string Side,
    string Path,
    bool SignalProduced,
    bool Candidate,
    string BlockedBy,
    string Reason);

public sealed class SimulationResult
{
    public List<Trade> Trades { get; } = [];

    public List<SignalLogRow> Log { get; } = [];

    // NEW: one row for every evaluator decision.
    public List<EvaluationLogRow> Evaluations { get; } = [];

    public int TotalSignals { get; set; }

    public Dictionary<string, int> BlockedBy { get; } = new();

    public int BlockedCount => BlockedBy.Values.Sum();

    public int DataUnavailable { get; set; }

    public int OiUnverifiable { get; set; }

    public int RealPremiumTrades =>
        Trades.Count(t => t.Source == PremiumSource.OptionMinuteHistory);
}

/// <summary>
/// Chronological replay across symbols.
/// </summary>
public sealed class ExecutionSimulator
{
    private readonly EntryEvaluator _entry;
    private readonly BacktestSettings _settings;
    private readonly ExitModel _exit;
    private readonly OptionHistoryIndex? _options;
    private readonly EntryQuoteIndex? _quotes;

    /// <summary>Symbols treated as active for CrossIndexAgreementGate (live: IInstrumentCache.GetActive). Null = the gate is not replayed.</summary>
    public IReadOnlyCollection<string>? CrossIndexSymbols { get; init; }

    /// <summary>Research only (--fixed-bracket): stop and target this many premium points from entry, full exit, no live ladder. Null = live exit logic.</summary>
    public double? FixedBracketPoints { get; init; }

    /// <summary>--stop-fill close: book stop exits at min(stop, the minute close that crossed it). Used by ExecuteAt (signal parity); Run reads it from SimulationOptions.</summary>
    public bool StopFillAtClose { get; init; }

    /// <summary>--stop-touch low: also test the stop against an estimated minute low (index bar low x delta). Research only; an estimate, not a real quote.</summary>
    public bool StopTouchLow { get; init; }

    /// <summary>Research only (--fixed-target): target distance when it differs from <see cref="FixedBracketPoints"/> (the stop distance).</summary>
    public double? FixedTargetPoints { get; init; }

    /// <summary>
    /// Per-second exit paths (SignalOptionTicks) for entries live also took. When an entry finds one, the exit replay runs on those
    /// ticks, from the live fill premium, and continues on the minute path only after the last tick (Trade.ExitSource says which
    /// decided the exit). Null (--exit-ticks off, or no table/rows) = minute replay for every trade, as before.
    /// </summary>
    public TickPathIndex? Ticks { get; init; }

    /// <summary>
    /// Index ticks for replaying StaleEntryGate (--stale-entry-replay). Null = the gate is not replayed, as before.
    /// The live gate fires on the latest tick at the moment the signal is built, which is not always the start of the minute (the first
    /// minute-start tick of a setup that live fired 19 s into the minute can pass while the live tick blocked), so the decision time is
    /// minute start + <see cref="StaleEntryOffsetSeconds"/>. That offset is an assumption, not a measurement of the live second.
    /// </summary>
    public IndexTickIndex? StaleEntryTicks { get; init; }

    /// <summary>Seconds after the decision minute at which the stale-entry tick is read. See <see cref="StaleEntryTicks"/>.</summary>
    public int StaleEntryOffsetSeconds { get; init; }

    private Trading.Backtest.Entry.CrossIndexReplay? _parityCrossIndex;

    /// <summary>
    /// StaleEntryGate for ONE decision minute, using the real live gate maths (<see cref="StaleEntryGate.Evaluate"/>) on the latest
    /// recorded index tick. Entry = the last closed 1m close, stop = the replay's ATR index stop, limit = the live StrategySettings row.
    /// Null = proceed (gate off, no ticks, or the tick is inside the limit).
    /// </summary>
    internal string? StaleEntryBlock(MarketPoint p, string signalType)
    {
        if (StaleEntryTicks is null || !_settings.GetBool(StaleEntryGate.EnableKey, p.Symbol, false))
            return null;

        if (!_exit.Symbols.TryGetValue(p.Symbol, out var cfg))
            return null;

        if (StaleEntryTicks.LastAtOrBefore(p.Symbol, p.TimeIst.AddSeconds(StaleEntryOffsetSeconds), TimeSpan.FromSeconds(10)) is not { } tick)
            return null;

        var stopPoints = (decimal)_exit.IndexStopPoints(p, cfg);
        var entry = (decimal)p.Ltp;
        var stop = signalType == TradingConst.SignalType.PUT ? entry + stopPoints : entry - stopPoints;
        var maxAdverseR = _settings.GetDecimal(StaleEntryGate.MaxAdverseKey, p.Symbol, StaleEntryGate.DefaultMaxAdverseR);

        var reason = StaleEntryGate.Evaluate(signalType, entry, stop, tick.Price, maxAdverseR);
        return reason is null ? null : $"{reason} [tick {tick.Time:HH:mm:ss}] ({p.Symbol})";
    }

    /// <summary>
    /// CrossIndexAgreementGate for ONE decision minute (signal-parity rows, which have no queue). Same gate, same settings rows and the
    /// same closed-bar rules as the stateful <see cref="Run"/>; null = proceed, or the gate is off / not configured for replay.
    /// </summary>
    public string? CrossIndexBlock(IReadOnlyList<SymbolData> data, MarketPoint p, TradeSide side)
    {
        if (CrossIndexSymbols is not { Count: > 0 } active)
            return null;

        var symbol = p.Symbol;
        if (!_settings.GetBool(CrossIndexAgreementGate.EnableKey, symbol, false))
            return null;

        _parityCrossIndex ??= new Trading.Backtest.Entry.CrossIndexReplay(data.Select(x => (x.Symbol, x.Bars)), active);

        return _parityCrossIndex.Block(
            symbol,
            side == TradeSide.Call ? TradingConst.SignalType.CALL : TradingConst.SignalType.PUT,
            p.TimeUtc,
            _settings.GetInt(CrossIndexAgreementGate.SideKey, symbol, CrossIndexAgreementGate.SideBoth),
            _settings.GetInt(CrossIndexAgreementGate.LookbackKey, symbol, CrossIndexAgreementGate.DefaultLookback),
            _settings.GetInt(CrossIndexAgreementGate.MinAgreeKey, symbol, CrossIndexAgreementGate.DefaultMinAgree));
    }

    /// <param name="quotes">Real entry quotes from the database for days without OptionMinuteHistory (null = average-premium model).</param>
    public ExecutionSimulator(
        EntryEvaluator entry,
        BacktestSettings settings,
        ExitModel exit,
        OptionHistoryIndex? options,
        EntryQuoteIndex? quotes = null)
    {
        _entry = entry;
        _settings = settings;
        _exit = exit;
        _options = options;
        _quotes = quotes;
    }

    public SimulationResult Run(
        IReadOnlyList<SymbolData> data,
        SimulationOptions opt)
    {
        var result = new SimulationResult();

        // CrossIndexAgreementGate needs every symbol's 1m series at each decision time.
        var crossIndex = CrossIndexSymbols is { Count: > 0 } active
            ? new Trading.Backtest.Entry.CrossIndexReplay(data.Select(x => (x.Symbol, x.Bars)), active)
            : null;

        var sides = opt.BothSides
            ? new[] { TradeSide.Call, TradeSide.Put }
            : new[] { opt.Side };

        var timeline = data
            .SelectMany((d, di) =>
                d.Points.Select(p => (Point: p, Data: d, Order: di)))
            .OrderBy(x => x.Point.TimeUtc)
            .ThenBy(x => x.Order)
            .ToList();

        var open = new List<(DateTime ExitUtc, string Symbol)>();

        (DateTime Utc, string Symbol, string Reason)? lastExitAny = null;

        var lastExitSameSide =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        var rejectedAt =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        var tradesPerSymbolDay =
            new Dictionary<(string, DateTime), int>();

        // MaxDailyTradesGate counts the day's accepted signals across all symbols (live: Signals created today, not OrderRejected).
        var tradesPerDay = new Dictionary<DateTime, int>();

        var validEntrySeen = 0;

        // Closed trades per IST exit date, for the day-level gates (TradeJournal is stamped at the exit).
        var closedByIstDay = new Dictionary<DateTime, List<Trade>>();

        foreach (var (p, d, _) in timeline)
            foreach (var side in sides)
            {
                var signalType = side == TradeSide.Call
                    ? TradingConst.SignalType.CALL
                    : TradingConst.SignalType.PUT;

                // Evaluate using the existing EntryEvaluator.
                var verdict = _entry.Evaluate(p, side);

                // NEW: log every evaluator decision.
                // This runs before any execution gates.
                if (opt.LogSignals)
                {
                    result.Evaluations.Add(new EvaluationLogRow(
                        p.TimeIst,
                        p.Symbol,
                        side.ToString().ToUpperInvariant(),
                        verdict.Path,
                        verdict.SignalProduced,
                        verdict.Candidate,
                        verdict.BlockedBy ?? "",
                        verdict.Reason ?? ""
                    ));
                }

                void Rej(
                    string gate,
                    DateTime? heldUntilUtc = null,
                    string openSymbol = "")
                {
                    Block(result, gate);

                    if (opt.LogSignals)
                    {
                        result.Log.Add(new SignalLogRow(
                            p.TimeIst,
                            p.Symbol,
                            side.ToString().ToUpperInvariant(),
                            verdict.Path,
                            gate,
                            openSymbol,
                            heldUntilUtc.HasValue
                                ? heldUntilUtc.Value + SessionClock.IstOffset
                                : null,
                            null,
                            "",
                            null,
                            null
                        ));
                    }
                }

                if (!verdict.SignalProduced)
                {
                    if (verdict.BlockedBy?.StartsWith(
                        "DataUnavailable",
                        StringComparison.Ordinal) == true)
                    {
                        result.DataUnavailable++;
                    }

                    continue;
                }

                result.TotalSignals++;

                if (!verdict.Candidate)
                {
                    Rej(verdict.BlockedBy ?? "UnknownEntryGate");
                    continue;
                }

                var symbol = p.Symbol;
                var nowIst = p.TimeIst;

                // ConsecutiveLossGate (live pre-gate, runs before OnePositionGate).
                if (opt.DayRisk is { } risk)
                {
                    var limit = ConsecutiveLossGate.ResolveLimit(_settings, symbol, risk.CompiledMaxConsecLosses, risk.IsPaper);
                    if (limit > 0 && ClosedToday(closedByIstDay, p) is { Count: > 0 } today)
                    {
                        var recent = today.OrderByDescending(t => t.ExitUtc).Take(limit).ToList();
                        if (recent.Count >= limit && recent.All(t => t.PnlRs < 0))
                        {
                            Rej("ConsecutiveLossGate");
                            continue;
                        }
                    }
                }

                // MaxDailyTradesGate (live pre-gate): applied only when its StrategySettings row is on; 0 = unlimited.
                if (_settings.GetBool("EnableMaxDailyTradesGate", symbol, false))
                {
                    var maxPerDay = _settings.GetInt("MaxTradesPerDay", symbol, opt.DayRisk?.CompiledMaxTradesPerDay ?? 10);
                    if (maxPerDay > 0 && tradesPerDay.GetValueOrDefault(p.TimeIst.Date) >= maxPerDay)
                    {
                        Rej("MaxDailyTradesGate");
                        continue;
                    }
                }

                if (opt.MaxTradesPerSymbolDay is { } cap &&
                    tradesPerSymbolDay.GetValueOrDefault(
                        (symbol, p.TimeIst.Date)) >= cap)
                {
                    Rej("MaxTradesPerSymbolDay");
                    continue;
                }

                // OnePositionGate.
                open.RemoveAll(o => o.ExitUtc <= p.TimeUtc);

                var inUse = opt.PerSymbolSlots
                    ? open.Count(o => string.Equals(
                        o.Symbol,
                        symbol,
                        StringComparison.OrdinalIgnoreCase))
                    : open.Count;

                if (inUse >= opt.MaxConcurrentPositions)
                {
                    Rej(
                        "OnePositionGate",
                        open.Min(o => o.ExitUtc),
                        string.Join('+', open.Select(o => o.Symbol)));

                    continue;
                }

                // Daily loss limit (AdaptiveLotSizingService: 0 lots = no trade), after the strategy is chosen.
                if (opt.DayRisk is { } lossRisk &&
                    _settings.GetBool(Trading.Worker.AdaptiveLotSizingService.EnableDailyLossLimitKey, symbol, true) &&
                    ClosedToday(closedByIstDay, p) is { Count: > 0 } closedToday)
                {
                    var grossLoss = (decimal)Math.Abs(closedToday.Where(t => t.PnlRs < 0).Sum(t => t.PnlRs));
                    var net = (decimal)closedToday.Sum(t => t.PnlRs);
                    if (Trading.Worker.AdaptiveLotSizingService.DailyLossReason(lossRisk.Capital, lossRisk.MaxLossPercent, grossLoss, net, 0m) is not null)
                    {
                        Rej("DailyLossLimit");
                        continue;
                    }
                }

                // OI confirmation.
                if (Trading.Backtest.Entry.LiveGates.Has<OiConfirmationGate>() &&
                    _settings.GetBool(
                    "EnableOiConfirmationGate", symbol, true) &&
                    _options is not null)
                {
                    var prevClose = p.NextBarIndex >= 2
                        ? d.Bars[p.NextBarIndex - 2].Close
                        : p.LastClosedBar.Close;

                    var confirms = _options.OiConfirms(
                        symbol,
                        side,
                        nowIst,
                        d.StrikeInterval,
                        p.LastClosedBar.Close - prevClose);

                    if (confirms is false)
                    {
                        Rej("OiConfirmationGate");
                        continue;
                    }

                    if (confirms is null)
                        result.OiUnverifiable++;
                }
                else if (Trading.Backtest.Entry.LiveGates.Has<OiConfirmationGate>() &&
                    _settings.GetBool(
                    "EnableOiConfirmationGate", symbol, true))
                {
                    result.OiUnverifiable++;
                }

                // DuplicateSignalGate.
                var key = $"{symbol}|{side}";

                var rejectedCooldown = _settings.GetInt(
                    "RejectedEntryCooldownMinutes", symbol, 5);

                if (rejectedCooldown > 0 &&
                    rejectedAt.TryGetValue(key, out var rej) &&
                    p.TimeUtc - rej < TimeSpan.FromMinutes(rejectedCooldown))
                {
                    Rej(
                        "DuplicateSignalGate",
                        rej + TimeSpan.FromMinutes(rejectedCooldown));

                    continue;
                }

                if (lastExitSameSide.TryGetValue(key, out var lastClose) &&
                    p.TimeUtc - lastClose < TimeSpan.FromMinutes(5))
                {
                    Rej(
                        "DuplicateSignalGate",
                        lastClose + TimeSpan.FromMinutes(5));

                    continue;
                }

                // StaleEntryGate (live post-gate, after DuplicateSignalGate / RiskGate / IndexStopFloorGate, before EarlyTrendGate). Off unless
                // --stale-entry-replay supplied the index ticks.
                if (StaleEntryBlock(p, signalType) is not null)
                {
                    Rej("StaleEntryGate");
                    continue;
                }

                // CrossIndexAgreementGate (live post-gate, after SessionTrendGate and before HandoffCooldownGate).
                if (crossIndex is not null &&
                    _settings.GetBool(CrossIndexAgreementGate.EnableKey, symbol, false) &&
                    crossIndex.Block(
                        symbol,
                        signalType,
                        p.TimeUtc,
                        _settings.GetInt(CrossIndexAgreementGate.SideKey, symbol, CrossIndexAgreementGate.SideBoth),
                        _settings.GetInt(CrossIndexAgreementGate.LookbackKey, symbol, CrossIndexAgreementGate.DefaultLookback),
                        _settings.GetInt(CrossIndexAgreementGate.MinAgreeKey, symbol, CrossIndexAgreementGate.DefaultMinAgree)) is not null)
                {
                    Rej("CrossIndexAgreementGate");
                    continue;
                }

                // HandoffCooldownGate.
                if (!opt.DisableHandoffCooldown &&
                    Trading.Backtest.Entry.LiveGates.Has<HandoffCooldownGate>() &&
                    _settings.GetBool(
                        HandoffCooldownGate.EnableKey, symbol, false))
                {
                    var minutes = _settings.GetInt(
                        HandoffCooldownGate.MinutesKey,
                        symbol,
                        HandoffCooldownGate.DefaultMinutes);

                    if (minutes > 0 &&
                        lastExitAny is { } le &&
                        HandoffCooldownGate.Evaluate(
                            signalType,
                            le.Symbol,
                            le.Utc + SessionClock.IstOffset,
                            le.Reason,
                            nowIst,
                            minutes) is not null)
                    {
                        Rej(
                            "HandoffCooldownGate",
                            le.Utc + TimeSpan.FromMinutes(minutes));

                        continue;
                    }
                }

                // Injected rejection for tests.
                if (opt.RejectEntry?.Invoke(p) == true)
                {
                    rejectedAt[key] = p.TimeUtc;
                    Rej("OrderRejected");
                    continue;
                }

                // Deterministic thinning.
                if (opt.KeepEveryNth is { } nth &&
                    nth > 1 &&
                    validEntrySeen++ % nth != 0)
                {
                    Rej("KeepEveryNth");
                    continue;
                }

                var trade = Execute(p, d, opt, side, verdict.Path);

                if (trade is null)
                {
                    Rej("NoPathAfterEntry");
                    continue;
                }

                result.Trades.Add(trade);

                var exitDay = (trade.ExitUtc + SessionClock.IstOffset).Date;
                if (!closedByIstDay.TryGetValue(exitDay, out var dayList))
                    closedByIstDay[exitDay] = dayList = [];
                dayList.Add(trade);

                if (opt.LogSignals)
                {
                    result.Log.Add(new SignalLogRow(
                        p.TimeIst,
                        symbol,
                        side.ToString().ToUpperInvariant(),
                        verdict.Path,
                        "ENTERED",
                        "",
                        null,
                        trade.ExitUtc + SessionClock.IstOffset,
                        trade.ExitReason,
                        trade.PnlRs,
                        trade.CostRs
                    ));
                }

                tradesPerDay[p.TimeIst.Date] = tradesPerDay.GetValueOrDefault(p.TimeIst.Date) + 1;

                tradesPerSymbolDay[(symbol, p.TimeIst.Date)] =
                    tradesPerSymbolDay.GetValueOrDefault(
                        (symbol, p.TimeIst.Date)) + 1;

                open.Add((trade.ExitUtc, symbol));

                lastExitAny = (
                    trade.ExitUtc,
                    symbol,
                    trade.ExitReason);

                lastExitSameSide[key] = trade.ExitUtc;
            }

        return result;
    }

    /// <summary>Trades of the decision's IST day that were already closed at the decision time.</summary>
    private static List<Trade>? ClosedToday(Dictionary<DateTime, List<Trade>> byDay, MarketPoint p) =>
        byDay.TryGetValue(p.TimeIst.Date, out var list)
            ? list.Where(t => t.ExitUtc <= p.TimeUtc).ToList()
            : null;

    private static void Block(SimulationResult r, string gate)
    {
        r.BlockedBy[gate] =
            r.BlockedBy.GetValueOrDefault(gate) + 1;
    }

    /// <summary>
    /// One trade entered at <paramref name="p"/> with the same exit replay Run uses (live stop ladder, option-minute prices
    /// where stored, else index move x average delta), ignoring every queueing gate. Used by the signal-parity report to put
    /// a P&amp;L on a single entry minute. Gross: no costs.
    /// </summary>
    public Trade? ExecuteAt(MarketPoint p, SymbolData d, TradeSide side, string entryPath,
        StopModel stopModel = StopModel.Live, PremiumMode premiumMode = PremiumMode.OptionHistoryWhereAvailable) =>
        Execute(p, d, new SimulationOptions(side, stopModel, premiumMode, null, StopFillAtClose: StopFillAtClose, StopTouchLow: StopTouchLow), side, entryPath);

    private Trade? Execute(
        MarketPoint p,
        SymbolData d,
        SimulationOptions opt,
        TradeSide side,
        string entryPath)
    {
        var sign = side == TradeSide.Call ? 1.0 : -1.0;

        var cfg = _exit.Symbols[p.Symbol];

        var endUtc = p.TimeUtc.Date + SessionClock.EntryEndUtc;

        var indexMoves = new List<double>();
        var favorableMoves = new List<double>(); // largest index move in favour of the position inside each minute (>= 0)
        var adverseMoves = new List<double>();   // largest index move against the position inside each minute (>= 0)
        var closeTimes = new List<DateTime>();

        for (var q = p.NextBarIndex; q < d.Bars.Length; q++)
        {
            var bar = d.Bars[q];

            if (bar.OpenUtc.Date != p.TimeUtc.Date ||
                bar.OpenUtc >= endUtc)
            {
                break;
            }

            indexMoves.Add(sign * (bar.Close - p.Ltp));
            favorableMoves.Add(side == TradeSide.Call ? Math.Max(0, bar.High - bar.Close) : Math.Max(0, bar.Close - bar.Low));
            adverseMoves.Add(side == TradeSide.Call ? Math.Max(0, bar.Close - bar.Low) : Math.Max(0, bar.High - bar.Close));
            closeTimes.Add(bar.OpenUtc.AddMinutes(1));
        }

        if (indexMoves.Count == 0)
            return null;

        var source = PremiumSource.IndexDeltaModel;
        var delta = cfg.Delta;
        var entryPremium = cfg.EntryPremium;

        double[] path = indexMoves
            .Select(m => m * delta)
            .ToArray();

        if (opt.PremiumMode ==
                PremiumMode.OptionHistoryWhereAvailable &&
            _options is not null)
        {
            var real = _options.TryPath(
                p.Symbol,
                side,
                p.TimeIst,
                closeTimes
                    .Select(c => c + SessionClock.IstOffset)
                    .ToList());

            if (real is not null)
            {
                source = PremiumSource.OptionMinuteHistory;
                delta = real.Delta > 0 ? real.Delta : delta;
                entryPremium = real.EntryPremium;
                path = real.Moves;
            }
        }

        // No minute history: price the entry with the real quote the live engine stored at that minute (Signals /
        // IndicatorSnapshots), instead of the all-time average premium and delta.
        if (source == PremiumSource.IndexDeltaModel &&
            opt.PremiumMode == PremiumMode.OptionHistoryWhereAvailable &&
            _quotes?.AtOrBefore(p.Symbol, side, p.TimeIst) is { Ltp: > 0, Delta: > 0 } quote)
        {
            source = PremiumSource.DbEntryQuoteDeltaModel;
            delta = quote.Delta;
            entryPremium = quote.Ltp;
            path = indexMoves.Select(m => m * delta).ToArray();
        }

        var indexStopPoints = _exit.IndexStopPoints(p, cfg);
        var r = indexStopPoints * delta;

        // Live held this option: replay its exit on the premiums ExitWorker acted on, every second, from the live fill, then on the
        // minute path after the last recorded tick (only reached when the replay is still open where live had already exited).
        TickRegion? tickRegion = null;
        IReadOnlyList<DateTime> stepTimesUtc = closeTimes;
        if (Ticks is not null && FixedBracketPoints is null && opt.StopModel == StopModel.Live &&
            Ticks.Find(p.Symbol, side, p.TimeIst) is { } tp)
        {
            var built = BuildTickPath(tp, p, sign, path, closeTimes, source == PremiumSource.OptionMinuteHistory ? entryPremium : (double?)null);
            path = built.Path;
            stepTimesUtc = built.TimesUtc;
            entryPremium = tp.EntryPremium;
            tickRegion = new TickRegion(built.TickSteps, built.IndexMoves, indexStopPoints, indexStopPoints * _exit.T1Mult / _exit.StopMult);
        }

        var local = cfg with
        {
            Delta = delta,
            EntryPremium = entryPremium
        };

        var touchLow = tickRegion is null && (opt.StopTouchLow || StopTouchLow);
        var replay = FixedBracketPoints is { } bracket
            ? ExitReplay.RunFixedBracket(path, bracket, cfg.Lots ?? _exit.Lots, FixedTargetPoints)
            : ExitReplay.Run(
                path,
                r,
                p.Atr,
                local,
                _exit,
                opt.StopModel,
                side == TradeSide.Call,
                opt.StopFillAtClose,
                touchLow ? path.Select((m, i) => m - delta * adverseMoves[i]).ToArray() : null,
                touchLow ? path.Select((m, i) => m + delta * favorableMoves[i]).ToArray() : null,
                tickRegion);

        var exitSource = tickRegion is null ? ExitSources.Minute
            : replay.ExitStep < tickRegion.Steps ? ExitSources.Tick
            : ExitSources.TickThenMinute;

        var pnl = replay.PnlPoints * cfg.LotSize;

        double? cost = opt.Costs is { } c
            ? c.Cost(replay.Orders, cfg.LotSize, cfg.Lots ?? _exit.Lots)
            : null;

        var exitUtc = stepTimesUtc[
            Math.Min(replay.ExitStep, stepTimesUtc.Count - 1)];

        return new Trade(
            p.Symbol,
            side,
            p.TimeUtc,
            exitUtc,
            entryPath,
            source,
            entryPremium,
            r,
            pnl,
            cost,
            replay.ExitReason,
            replay.Orders,
            replay.ReachedT1,
            replay.ReachedMid,
            replay.ReachedFinal,
            Entry: new EntryContext(
                p.Rsi1m,
                p.Rsi5m,
                p.Pcr,
                p.AtrPct,
                p.OpenGapPct,
                p.DayChangePct,
                StretchAtr: p.Atr > 0 && p.Ema20 > 0
                    ? (side == TradeSide.Call ? 1.0 : -1.0) *
                      (p.Ltp - p.Ema20) / p.Atr
                    : 0,
                Efficiency: p.DayHigh - p.DayLow > 0 &&
                            p.SessionOpen > 0
                    ? Math.Abs(p.Ltp - p.SessionOpen) /
                      (p.DayHigh - p.DayLow)
                    : null),
            ExitSource: exitSource);
    }

    internal sealed record TickPathBuild(double[] Path, DateTime[] TimesUtc, int TickSteps, double[] IndexMoves);

    /// <summary>
    /// Tick steps first (premium move from the live fill, underlying move in favour from the replay's entry index level), then the
    /// minute steps that close after the last tick. <paramref name="minuteEntryPremium"/> is the absolute premium the minute path is
    /// measured from (OptionMinuteHistory); null = the minute path is a delta model and is used as a move from entry unchanged.
    /// </summary>
    internal static TickPathBuild BuildTickPath(
        TickPath tp, MarketPoint p, double sign, IReadOnlyList<double> minutePath, IReadOnlyList<DateTime> minuteCloseUtc, double? minuteEntryPremium)
    {
        var path = new List<double>(tp.OptionLtp.Length + minutePath.Count);
        var times = new List<DateTime>(path.Capacity);
        var index = new List<double>(tp.OptionLtp.Length);
        var lastTickUtc = DateTime.MinValue;

        for (var i = 0; i < tp.OptionLtp.Length; i++)
        {
            var tUtc = DateTime.SpecifyKind(tp.TimesIst[i] - SessionClock.IstOffset, DateTimeKind.Utc);
            if (tUtc < p.TimeUtc)
                continue;   // never before the replay's own entry minute
            path.Add(tp.OptionLtp[i] - tp.EntryPremium);
            // No underlying on a tick: no index level can trigger on it (0 is neither T1 nor the stop).
            index.Add(tp.UnderlyingLtp[i] > 0 ? sign * (tp.UnderlyingLtp[i] - p.Ltp) : 0);
            times.Add(tUtc);
            lastTickUtc = tUtc;
        }

        var tickSteps = path.Count;
        var shift = minuteEntryPremium is { } m ? m - tp.EntryPremium : 0.0;
        for (var q = 0; q < minutePath.Count; q++)
        {
            if (minuteCloseUtc[q] <= lastTickUtc)
                continue;
            path.Add(minutePath[q] + shift);
            times.Add(minuteCloseUtc[q]);
        }

        return new TickPathBuild(path.ToArray(), times.ToArray(), tickSteps, index.ToArray());
    }
}

/// <summary>What decided a simulated exit: per-second live ticks, minute data, or minute data after the ticks ran out.</summary>
public static class ExitSources
{
    public const string Minute = "Minute";
    public const string Tick = "Tick";
    public const string TickThenMinute = "TickThenMinute";
}
