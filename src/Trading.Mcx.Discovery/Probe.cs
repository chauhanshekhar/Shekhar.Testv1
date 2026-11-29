using System.Text.Json;

// Read-only GET probes of Groww MCX/COMMODITY data endpoints. Token is read from the Worker
// appsettings at runtime and is never printed.
internal static class Probe
{
    public static async Task RunAsync(string csv, string workerAppSettings)
    {
        using var cfg = JsonDocument.Parse(File.ReadAllText(workerAppSettings));
        var g = cfg.RootElement.GetProperty("Groww");
        var baseUrl = g.GetProperty("BaseUrl").GetString()!;
        var token = "";
        try
        {
            var cs = cfg.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
            await using var conn = new Microsoft.Data.SqlClient.SqlConnection(cs);
            await conn.OpenAsync();
            // Read-only: one specific key. Value is held in memory only and never printed.
            await using var cmd = new Microsoft.Data.SqlClient.SqlCommand("SELECT [Value] FROM SystemSettings WHERE [Key] = @k", conn);
            cmd.Parameters.AddWithValue("@k", "GrowwAccessToken");
            token = (await cmd.ExecuteScalarAsync()) as string ?? "";
        }
        catch (Exception ex) { Console.WriteLine($"DB token read failed: {ex.GetType().Name}"); }
        Console.WriteLine($"Token read from DB: {!string.IsNullOrWhiteSpace(token)}");

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
        var rows = File.ReadLines(csv).Where(l => l.StartsWith("MCX,")).Select(l => l.Split(',')).Where(c => c.Length > 12)
            .Select(c => (Sym: c[2], Type: c[5], Und: c[9], Exp: DateOnly.TryParse(c[11], out var e) ? e : default, Strike: decimal.TryParse(c[12], out var s) ? s : 0)).ToList();

        using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-VERSION", "1.0");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);

        async Task Get(string label, string url)
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var r = await http.GetAsync(url);
                var body = await r.Content.ReadAsStringAsync();
                Console.WriteLine($"[{label}] {(int)r.StatusCode} {sw.ElapsedMilliseconds}ms  {(body.Length > 380 ? body[..380] + "..." : body)}");
            }
            catch (Exception ex) { Console.WriteLine($"[{label}] ERR {ex.GetType().Name}: {ex.Message}"); }
        }

        foreach (var und in new[] { "CRUDEOIL", "GOLD" })
        {
            var fut = rows.Where(r => r.Type == "FUT" && r.Und == und && r.Exp >= today).OrderBy(r => r.Exp).FirstOrDefault();
            var optExp = rows.Where(r => r.Type == "CE" && r.Und == und && r.Exp >= today).Select(r => r.Exp).DefaultIfEmpty().Min();
            var strikes = rows.Where(r => r.Type == "CE" && r.Und == und && r.Exp == optExp).Select(r => r.Strike).OrderBy(x => x).ToList();
            var opt = strikes.Count == 0 ? default : rows.First(r => r.Type == "CE" && r.Und == und && r.Exp == optExp && r.Strike == strikes[strikes.Count / 2]);
            Console.WriteLine($"\n== {und}: fut={fut.Sym} optExpiry={optExp} sampleOption={opt.Sym}");
            if (fut.Sym is null) continue;

            await Get($"{und} FUT ltp", $"/v1/live-data/ltp?segment=COMMODITY&exchange_symbols=MCX_{fut.Sym}");
            await Get($"{und} FUT quote", $"/v1/live-data/quote?exchange=MCX&segment=COMMODITY&trading_symbol={fut.Sym}");
            await Get($"{und} OPT quote", $"/v1/live-data/quote?exchange=MCX&segment=COMMODITY&trading_symbol={opt.Sym}");
            await Get($"{und} chain", $"/v1/option-chain/exchange/MCX/underlying/{und}?expiry_date={optExp:yyyy-MM-dd}");
            foreach (var daysBack in new[] { 3, 60, 365 })
            {
                var end = DateTime.UtcNow.AddHours(5.5).AddDays(-daysBack + 2);
                var start = end.AddDays(-2);
                await Get($"{und} FUT candles 5m ~{daysBack}d ago",
                    $"/v1/historical/candle/range?exchange=MCX&segment=COMMODITY&trading_symbol={fut.Sym}&start_time={Uri.EscapeDataString(start.ToString("yyyy-MM-dd HH:mm:ss"))}&end_time={Uri.EscapeDataString(end.ToString("yyyy-MM-dd HH:mm:ss"))}&interval_in_minutes=5");
            }
        }
    }
}
