using System.Text.Json;
internal static class Probe4
{
    // Read-only: confirms the Mcx* tables exist and counts rows. No writes.
    public static async Task RunAsync(string settingsPath)
    {
        using var cfg = JsonDocument.Parse(File.ReadAllText(settingsPath));
        var cs = cfg.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
            "SELECT DB_NAME(), t.name, SUM(p.rows) FROM sys.tables t JOIN sys.partitions p ON p.object_id=t.object_id AND p.index_id IN (0,1) WHERE t.name IN ('McxTicks','McxQuotes','McxCandles5m') GROUP BY t.name", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        Console.WriteLine("connected db: " + conn.Database); var n = 0;
        while (await r.ReadAsync()) { Console.WriteLine($"{r.GetString(0)}  {r.GetString(1)}  rows={r.GetInt64(2)}"); n++; }
        Console.WriteLine($"tables found: {n}/3");
    }
}
