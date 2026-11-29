using System.Text.Json;

// Read-only: (1) option-chain name variants, (2) historical contracts + candle depth on expired contracts.
internal static class Probe2
{
    public static async Task RunAsync(string settingsPath)
    {
        using var cfg = JsonDocument.Parse(File.ReadAllText(settingsPath));
        var cs = cfg.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
        string token;
        await using (var conn = new Microsoft.Data.SqlClient.SqlConnection(cs))
        {
            await conn.OpenAsync();
            await using var cmd = new Microsoft.Data.SqlClient.SqlCommand("SELECT [Value] FROM SystemSettings WHERE [Key] = @k", conn);
            cmd.Parameters.AddWithValue("@k", "GrowwAccessToken");
            token = (await cmd.ExecuteScalarAsync()) as string ?? "";
        }
        using var http = new HttpClient { BaseAddress = new Uri(cfg.RootElement.GetProperty("Groww").GetProperty("BaseUrl").GetString()!), Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-VERSION", "1.0");
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);

        async Task<(int, string)> Get(string url)
        {
            try { using var r = await http.GetAsync(url); return ((int)r.StatusCode, await r.Content.ReadAsStringAsync()); }
            catch (Exception ex) { return (0, ex.GetType().Name); }
        }
        static string Cut(string s, int n = 260) => s.Length > n ? s[..n] + "..." : s;

        Console.WriteLine("== 1. Option chain variants");
        foreach (var (exch, und, exp) in System.Array.Empty<(string,string,string)>().Concat(new (string,string,string)[0]).Take(0)) { } foreach (var (exch, und, exp) in new (string,string,string)[0]) { } foreach (var (exch, und, exp) in new[] {
            ("MCX","CRUDEOIL","2026-12-16"), ("MCX","CRUDEOILM","2026-12-16"), ("MCX","CRUDEOIL18DEC26FUT","2026-12-16"),
            ("MCX","GOLD","2026-12-31"), ("MCX","GOLDM","2026-12-31"), ("NSE","NIFTY","2026-12-01") })
        {
            var (c, b) = await Get($"/v1/option-chain/exchange/{exch}/underlying/{und}?expiry_date={exp}");
            Console.WriteLine($"  {exch}/{und}/{exp} -> {c} {Cut(b, 160)}");
        }

        Console.WriteLine("== 2. Historical contracts: CRUDEOIL past dates");
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
        var hits = new List<(DateOnly d, string first, int n)>();
        for (var d = today.AddDays(-300); d < today; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || d.Day < 14 || d.Day > 22) continue; await Task.Delay(700);
            var (c, b) = await Get($"/v1/historical/contracts?exchange=MCX&underlying_symbol=CRUDEOIL&expiry_date={d:yyyy-MM-dd}");
            if (c == 200 && b.Contains("\"contracts\":[\"")) { var n = b.Split("\",\"").Length; hits.Add((d, Cut(b, 150), n)); }
            else if (c == 429) { Console.WriteLine($"  {d} rate limited, backing off"); await Task.Delay(15000); d = d.AddDays(-1); }
        }
        Console.WriteLine($"  expiry dates with contracts: {hits.Count}");
        foreach (var h in hits.Take(14)) Console.WriteLine($"  {h.d} n~{h.n} {h.first}");
        if (hits.Count == 0) return;

        Console.WriteLine("== 3. Candle depth on earliest expired FUT");
        var first = hits.OrderBy(h => h.d).First();
        var sym = $"CRUDEOIL{first.d:ddMMMyy}FUT".ToUpperInvariant();
        foreach (var h in hits.OrderBy(h => h.d).Take(3))
        {
            var s = $"CRUDEOIL{h.d:ddMMMyy}FUT".ToUpperInvariant();
            var st = h.d.AddDays(-5).ToString("yyyy-MM-dd") + " 09:00:00"; var en = h.d.AddDays(-3).ToString("yyyy-MM-dd") + " 23:30:00";
            var (c, b) = await Get($"/v1/historical/candle/range?exchange=MCX&segment=COMMODITY&trading_symbol={s}&start_time={Uri.EscapeDataString(st)}&end_time={Uri.EscapeDataString(en)}&interval_in_minutes=5");
            Console.WriteLine($"  {s} {st}..{en} -> {c} candles={(b.Split("],[").Length)} {Cut(b, 140)}");
        }
    }
}
