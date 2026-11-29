using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Trading.Domain;

namespace Trading.Mcx;

/// <summary>
/// Forward data recorder for MCX CRUDEOIL / GOLD. Groww serves no MCX option chain and no candles for
/// expired contracts, so history must be captured as it happens. READ-ONLY toward Groww and the DB
/// (token SELECT only); writes only local files under Mcx:DataDir:
///   ticks-{UND}-{date}.jsonl   one LTP line per contract per snapshot (future + options around ATM)
///   quotes-{UND}-{date}.jsonl  raw Groww quote payload for the future and ATM options (depth, OHLC, circuits...)
///   candles-{UND}.csv          5-minute future candles (epoch,symbol,o,h,l,c,volume), de-duplicated
/// </summary>
public sealed class McxRecorderWorker(
    IOptions<McxSettings> options,
    GrowwMcxClient groww,
    McxInstrumentCatalog catalog,
    McxDbSink db,
    ILogger<McxRecorderWorker> log) : BackgroundService
{
    private readonly McxSettings _s = options.Value;
    private readonly Dictionary<string, decimal> _spot = new();
    private DateOnly _candlesSyncedFor;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_s.RecordEnabled)
        {
            log.LogInformation("MCX recorder disabled (Mcx:RecordEnabled=false)");
            return;
        }

        Directory.CreateDirectory(_s.DataDir);
        log.LogInformation("MCX recorder started. READ-ONLY. Symbols={Symbols} every {Sec}s, dir={Dir}",
            string.Join(",", _s.Symbols), _s.SnapshotSeconds, Path.GetFullPath(_s.DataDir));

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await catalog.EnsureLoadedAsync(ct);
                var now = IstClock.Now;

                if (InSession(now))
                    foreach (var und in _s.Symbols) await SnapshotAsync(und, now, ct);
                else if (now.TimeOfDay > _s.SessionClose.Add(TimeSpan.FromMinutes(5)) || _candlesSyncedFor == default)
                    await SyncCandlesAsync(DateOnly.FromDateTime(now), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "MCX recorder loop error"); }

            try { await Task.Delay(TimeSpan.FromSeconds(_s.SnapshotSeconds), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private bool InSession(DateTime ist) =>
        ist.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
        ist.TimeOfDay >= _s.SessionOpen && ist.TimeOfDay < _s.SessionClose;

    private async Task SnapshotAsync(string und, DateTime now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now);
        var fut = catalog.FrontFuture(und, today);
        if (fut is null) { log.LogWarning("No front future for {Und}", und); return; }

        // 1) future LTP first, so the option window follows the current spot.
        var futLtp = await LtpAsync([fut.Value.Symbol], $"{und} fut ltp", ct);
        if (futLtp.TryGetValue(fut.Value.Symbol, out var spot) && spot > 0) _spot[und] = spot;
        if (!_spot.TryGetValue(und, out var s)) return;

        var opts = catalog.OptionsAround(und, today, s, _s.StrikesEachSide, out var atm);
        var ticks = new StringBuilder();
        var stamp = now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var tickRows = new List<(McxContract C, decimal Ltp)>();
        AppendTick(ticks, stamp, fut.Value.Symbol, spot);
        tickRows.Add((fut.Value, spot));

        foreach (var chunk in opts.Select(o => o.Symbol).Chunk(50))
        {
            var map = await LtpAsync(chunk, $"{und} option ltp", ct);
            foreach (var kv in map)
            {
                AppendTick(ticks, stamp, kv.Key, kv.Value);
                if (catalog.Find(kv.Key) is { } contract) tickRows.Add((contract, kv.Value));
            }
        }
        File.AppendAllText(Path.Combine(_s.DataDir, $"ticks-{und}-{now:yyyyMMdd}.jsonl"), ticks.ToString());
        await db.WriteTicksAsync(now, tickRows, ct);

        // 2) full quote (depth/OHLC/circuits/...) for the future and the options nearest ATM.
        var quoteSyms = new List<string> { fut.Value.Symbol };
        quoteSyms.AddRange(opts.Where(o => atm == 0 || Math.Abs(o.Strike - atm) <= StrikeStep(opts) * _s.QuoteStrikesEachSide).Select(o => o.Symbol));
        var q = new StringBuilder();
        var quoteRows = new List<(string Symbol, string Underlying, string Json)>();
        foreach (var sym in quoteSyms)
        {
            var body = await groww.GetAsync($"/v1/live-data/quote?exchange=MCX&segment=COMMODITY&trading_symbol={Uri.EscapeDataString(sym)}", $"quote {sym}", ct);
            if (body is null) continue;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("payload", out var p))
                {
                    quoteRows.Add((sym, und, p.GetRawText()));
                    q.Append("{\"t\":\"").Append(stamp).Append("\",\"sym\":\"").Append(sym).Append("\",\"q\":").Append(p.GetRawText()).Append("}\n");
                }
            }
            catch (JsonException ex) { log.LogWarning(ex, "Quote JSON parse failed for {Sym}", sym); }
            await Task.Delay(250, ct);
        }
        File.AppendAllText(Path.Combine(_s.DataDir, $"quotes-{und}-{now:yyyyMMdd}.jsonl"), q.ToString());
        await db.WriteQuotesAsync(now, quoteRows, ct);
        log.LogInformation("{Und} snapshot {Stamp}: spot={Spot} atm={Atm} ticks={Ticks} quotes={Quotes}", und, stamp, s, atm, opts.Count + 1, quoteSyms.Count);
    }

    private static decimal StrikeStep(List<McxContract> opts)
    {
        var st = opts.Select(o => o.Strike).Distinct().OrderBy(x => x).ToList();
        return st.Count < 2 ? 1 : st.Zip(st.Skip(1), (a, b) => b - a).Min();
    }

    private static void AppendTick(StringBuilder sb, string stamp, string sym, decimal ltp) =>
        sb.Append("{\"t\":\"").Append(stamp).Append("\",\"sym\":\"").Append(sym).Append("\",\"ltp\":")
          .Append(ltp.ToString(CultureInfo.InvariantCulture)).Append("}\n");

    private async Task<Dictionary<string, decimal>> LtpAsync(IEnumerable<string> symbols, string label, CancellationToken ct)
    {
        var res = new Dictionary<string, decimal>();
        var q = string.Join("&", symbols.Select(s => "exchange_symbols=" + Uri.EscapeDataString("MCX_" + s)));
        var body = await groww.GetAsync($"/v1/live-data/ltp?segment=COMMODITY&{q}", label, ct);
        if (body is null) return res;
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object)
            foreach (var e in p.EnumerateObject())
                if (e.Value.ValueKind == JsonValueKind.Number)
                    res[e.Name.StartsWith("MCX_", StringComparison.Ordinal) ? e.Name[4..] : e.Name] = e.Value.GetDecimal();
        return res;
    }

    /// <summary>Backfill (first run) and daily top-up of 5-minute candles for the front future, merged by timestamp.</summary>
    private async Task SyncCandlesAsync(DateOnly today, CancellationToken ct)
    {
        if (_candlesSyncedFor == today) return;
        foreach (var und in _s.Symbols)
        {
            var fut = catalog.FrontFuture(und, today);
            if (fut is null) continue;

            var file = Path.Combine(_s.DataDir, $"candles-{und}.csv");
            var seen = new HashSet<string>();
            if (File.Exists(file)) foreach (var l in File.ReadLines(file)) { var c = l.Split(','); if (c.Length > 1) seen.Add(c[0] + "," + c[1]); }

            var added = 0;
            var dbRows = new List<(string Symbol, long Epoch, decimal O, decimal H, decimal L, decimal C, decimal V)>();
            var end = today.AddDays(1);
            for (var from = end.AddDays(-_s.CandleBackfillDays); from < end; from = from.AddDays(3))
            {
                var to = from.AddDays(3) > end ? end : from.AddDays(3);
                var url = "/v1/historical/candle/range?exchange=MCX&segment=COMMODITY" +
                          $"&trading_symbol={Uri.EscapeDataString(fut.Value.Symbol)}" +
                          $"&start_time={Uri.EscapeDataString(from.ToString("yyyy-MM-dd") + " 00:00:00")}" +
                          $"&end_time={Uri.EscapeDataString(to.ToString("yyyy-MM-dd") + " 00:00:00")}&interval_in_minutes=5";
                var body = await groww.GetAsync(url, $"candles {fut.Value.Symbol} {from:MM-dd}", ct);
                if (body is null) continue;
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("payload", out var p) || !p.TryGetProperty("candles", out var arr)) continue;

                var sb = new StringBuilder();
                foreach (var r in arr.EnumerateArray())
                {
                    if (r.GetArrayLength() < 6) continue;
                    var epoch = r[0].GetInt64();
                    dbRows.Add((fut.Value.Symbol, epoch, r[1].GetDecimal(), r[2].GetDecimal(), r[3].GetDecimal(), r[4].GetDecimal(), r[5].GetDecimal()));
                    if (!seen.Add(epoch + "," + fut.Value.Symbol)) continue;
                    sb.Append(epoch).Append(',').Append(fut.Value.Symbol);
                    for (var i = 1; i <= 5; i++) sb.Append(',').Append(r[i].GetDecimal().ToString(CultureInfo.InvariantCulture));
                    sb.Append('\n');
                    added++;
                }
                File.AppendAllText(file, sb.ToString());
                await Task.Delay(800, ct);
            }
            await db.WriteCandlesAsync(und, dbRows, ct);
            log.LogInformation("{Und} candles synced for {Sym}: +{Added} new 5m rows -> {File}", und, fut.Value.Symbol, added, file);
        }
        _candlesSyncedFor = today;
    }
}
