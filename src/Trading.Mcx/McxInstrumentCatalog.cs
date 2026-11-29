using Microsoft.Extensions.Options;
using Trading.Domain;

namespace Trading.Mcx;

public readonly record struct McxContract(string Symbol, string Type, string Underlying, DateOnly Expiry, decimal Strike, int LotSize, decimal Tick);

/// <summary>MCX contracts for the configured underlyings, parsed from Groww's public instrument.csv (cached on disk, refreshed daily).</summary>
public sealed class McxInstrumentCatalog(IOptions<McxSettings> options, ILogger<McxInstrumentCatalog> log)
{
    private const string Url = "https://growwapi-assets.groww.in/instruments/instrument.csv";
    private readonly McxSettings _s = options.Value;
    private List<McxContract> _all = [];
    private DateOnly _loaded;
    private Dictionary<string, McxContract> _bySymbol = new();

    public McxContract? Find(string symbol) => _bySymbol.TryGetValue(symbol, out var c) ? c : null;

    public async Task EnsureLoadedAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(IstClock.Today);
        if (_loaded == today && _all.Count > 0) return;

        Directory.CreateDirectory(_s.DataDir);
        var file = Path.Combine(_s.DataDir, $"instrument-{today:yyyyMMdd}.csv");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        for (var attempt = 1; attempt <= 40 && !ct.IsCancellationRequested; attempt++)
        {
            var have = File.Exists(file) ? new FileInfo(file).Length : 0;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, Url);
                if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode == 416) break;
                resp.EnsureSuccessStatusCode();
                await using var fs = new FileStream(file, (int)resp.StatusCode == 206 ? FileMode.Append : FileMode.Create);
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                await s.CopyToAsync(fs, ct);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("instrument.csv download attempt {Attempt} failed ({Type}); have {Bytes} bytes, retrying", attempt, ex.GetType().Name, have);
            }
        }

        var und = new HashSet<string>(_s.Symbols, StringComparer.Ordinal);
        var list = new List<McxContract>();
        foreach (var line in File.ReadLines(file))
        {
            if (!line.StartsWith("MCX,", StringComparison.Ordinal)) continue;
            var c = line.Split(',');
            if (c.Length < 15 || !und.Contains(c[9])) continue;
            if (!DateOnly.TryParse(c[11], out var exp)) continue;
            _ = decimal.TryParse(c[12], out var strike);
            _ = int.TryParse(c[13], out var lot);
            _ = decimal.TryParse(c[14], out var tick);
            list.Add(new McxContract(c[2], c[5], c[9], exp, strike, lot, tick));
        }
        if (list.Count == 0) { log.LogError("No MCX contracts parsed for {Symbols}; file may be incomplete", string.Join(",", _s.Symbols)); return; }
        _all = list; _loaded = today;
        _bySymbol = list.GroupBy(c => c.Symbol).ToDictionary(g => g.Key, g => g.First());
        log.LogInformation("Instrument catalog loaded: {Count} MCX contracts for {Symbols}", list.Count, string.Join(",", _s.Symbols));
    }

    public McxContract? FrontFuture(string underlying, DateOnly today)
    {
        var f = _all.Where(c => c.Type == "FUT" && c.Underlying == underlying && c.Expiry >= today).OrderBy(c => c.Expiry).ToList();
        return f.Count == 0 ? null : f[0];
    }

    /// <summary>CE+PE contracts of the nearest option expiry, strikes within +-each of the strike nearest to spot.</summary>
    public List<McxContract> OptionsAround(string underlying, DateOnly today, decimal spot, int each, out decimal atm)
    {
        atm = 0;
        var opts = _all.Where(c => (c.Type == "CE" || c.Type == "PE") && c.Underlying == underlying && c.Expiry >= today).ToList();
        if (opts.Count == 0) return [];
        var exp = opts.Min(c => c.Expiry);
        var inExp = opts.Where(c => c.Expiry == exp).ToList();
        var strikes = inExp.Select(c => c.Strike).Distinct().OrderBy(x => x).ToList();
        var atmIdx = 0; var best = decimal.MaxValue;
        for (var i = 0; i < strikes.Count; i++) { var d = Math.Abs(strikes[i] - spot); if (d < best) { best = d; atmIdx = i; } }
        atm = strikes[atmIdx];
        var lo = Math.Max(0, atmIdx - each); var hi = Math.Min(strikes.Count - 1, atmIdx + each);
        var keep = strikes.Skip(lo).Take(hi - lo + 1).ToHashSet();
        return inExp.Where(c => keep.Contains(c.Strike)).OrderBy(c => c.Strike).ThenBy(c => c.Type).ToList();
    }
}
