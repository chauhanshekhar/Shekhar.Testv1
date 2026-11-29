using System.Text.Json;
internal static class Probe3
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
        using var http = new HttpClient { BaseAddress = new Uri(cfg.RootElement.GetProperty("Groww").GetProperty("BaseUrl").GetString()!) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-VERSION", "1.0");
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        foreach (var (p, v) in new[] { ("trading_symbol", "MCX-CRUDEOIL-19Mar26-FUT"), ("groww_symbol", "MCX-CRUDEOIL-19Mar26-FUT"), ("trading_symbol", "CRUDEOIL19MAR26FUT") })
        foreach (var (s, e) in new[] { ("2026-03-10 09:00:00", "2026-03-12 23:30:00"), ("2026-03-02 09:00:00", "2026-03-04 23:30:00") })
        {
            using var r = await http.GetAsync($"/v1/historical/candle/range?exchange=MCX&segment=COMMODITY&{p}={v}&start_time={Uri.EscapeDataString(s)}&end_time={Uri.EscapeDataString(e)}&interval_in_minutes=5");
            var b = await r.Content.ReadAsStringAsync();
            Console.WriteLine($"{p}={v} {s[..10]} -> {(int)r.StatusCode} {(b.Length > 170 ? b[..170] : b)}");
            await Task.Delay(800);
        }
    }
}
