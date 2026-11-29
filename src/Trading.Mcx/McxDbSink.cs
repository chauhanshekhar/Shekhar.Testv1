using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Trading.Mcx;

/// <summary>
/// Optional DB sink (Mcx:WriteToDb=true). INSERT-only into the dedicated Mcx* tables created by
/// docs/create-mcx-tables.sql. Never alters schema and never touches trading tables. A DB failure is
/// logged and swallowed so it can never stop the recorder (local files remain the safety copy).
/// </summary>
public sealed class McxDbSink(IOptions<McxSettings> options, IConfiguration config, ILogger<McxDbSink> log)
{
    private readonly McxSettings _s = options.Value;

    public bool Enabled => _s.WriteToDb;

    /// <summary>Mcx:ConnectionString, else the app's standard ConnectionStrings:DefaultConnection.</summary>
    public string ConnectionString =>
        !string.IsNullOrWhiteSpace(_s.ConnectionString) ? _s.ConnectionString : config.GetConnectionString("DefaultConnection") ?? "";

    public async Task WriteTicksAsync(DateTime istTime, IEnumerable<(McxContract C, decimal Ltp)> rows, CancellationToken ct)
    {
        if (!Enabled) return;
        var t = new DataTable();
        t.Columns.Add("TickTime", typeof(DateTime)); t.Columns.Add("Symbol", typeof(string)); t.Columns.Add("Underlying", typeof(string));
        t.Columns.Add("InstrumentType", typeof(string)); t.Columns.Add("Strike", typeof(decimal)); t.Columns.Add("Expiry", typeof(DateTime));
        t.Columns.Add("Ltp", typeof(decimal));
        foreach (var (c, ltp) in rows)
            t.Rows.Add(istTime, c.Symbol, c.Underlying, c.Type,
                c.Type == "FUT" ? DBNull.Value : c.Strike, c.Expiry.ToDateTime(TimeOnly.MinValue), ltp);
        await BulkAsync("dbo.McxTicks", t, ct);
    }

    public async Task WriteQuotesAsync(DateTime istTime, IEnumerable<(string Symbol, string Underlying, string Json)> rows, CancellationToken ct)
    {
        if (!Enabled) return;
        var t = new DataTable();
        t.Columns.Add("QuoteTime", typeof(DateTime)); t.Columns.Add("Symbol", typeof(string));
        t.Columns.Add("Underlying", typeof(string)); t.Columns.Add("RawJson", typeof(string));
        foreach (var r in rows) t.Rows.Add(istTime, r.Symbol, r.Underlying, r.Json);
        await BulkAsync("dbo.McxQuotes", t, ct);
    }

    /// <summary>Inserts candles that are not already present (PK Symbol + CandleTimeUtc).</summary>
    public async Task WriteCandlesAsync(string underlying, IEnumerable<(string Symbol, long Epoch, decimal O, decimal H, decimal L, decimal C, decimal V)> rows, CancellationToken ct)
    {
        if (!Enabled) return;
        var t = new DataTable();
        t.Columns.Add("Symbol", typeof(string)); t.Columns.Add("CandleTimeUtc", typeof(DateTime)); t.Columns.Add("Underlying", typeof(string));
        t.Columns.Add("Open", typeof(decimal)); t.Columns.Add("High", typeof(decimal)); t.Columns.Add("Low", typeof(decimal));
        t.Columns.Add("Close", typeof(decimal)); t.Columns.Add("Volume", typeof(decimal));
        foreach (var r in rows)
            t.Rows.Add(r.Symbol, DateTimeOffset.FromUnixTimeSeconds(r.Epoch).UtcDateTime, underlying, r.O, r.H, r.L, r.C, r.V);
        if (t.Rows.Count == 0) return;

        try
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync(ct);
            await using (var create = new SqlCommand(
                "CREATE TABLE #McxCandleStage (Symbol nvarchar(60), CandleTimeUtc datetime2(0), Underlying nvarchar(20), [Open] decimal(18,4), High decimal(18,4), Low decimal(18,4), [Close] decimal(18,4), Volume decimal(18,2));", conn))
                await create.ExecuteNonQueryAsync(ct);
            using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#McxCandleStage" })
                await bulk.WriteToServerAsync(t, ct);
            await using var ins = new SqlCommand(
                @"INSERT INTO dbo.McxCandles5m (Symbol, CandleTimeUtc, Underlying, [Open], High, Low, [Close], Volume)
                  SELECT DISTINCT s.Symbol, s.CandleTimeUtc, s.Underlying, s.[Open], s.High, s.Low, s.[Close], s.Volume
                  FROM #McxCandleStage s
                  WHERE NOT EXISTS (SELECT 1 FROM dbo.McxCandles5m c WHERE c.Symbol = s.Symbol AND c.CandleTimeUtc = s.CandleTimeUtc);", conn);
            var n = await ins.ExecuteNonQueryAsync(ct);
            log.LogInformation("McxCandles5m: inserted {Rows} new rows for {Und}", n, underlying);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "McxCandles5m insert failed (tables created? run docs/create-mcx-tables.sql). Files remain the backup.");
        }
    }

    private async Task BulkAsync(string table, DataTable t, CancellationToken ct)
    {
        if (t.Rows.Count == 0) return;
        try
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync(ct);
            using var bulk = new SqlBulkCopy(conn) { DestinationTableName = table };
            foreach (DataColumn c in t.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            await bulk.WriteToServerAsync(t, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "{Table} insert failed (tables created? run docs/create-mcx-tables.sql). Files remain the backup.", table);
        }
    }
}
