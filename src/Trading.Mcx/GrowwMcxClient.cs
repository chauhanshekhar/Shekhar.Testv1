using System.Net;
using System.Net.Http.Headers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Trading.Mcx;

/// <summary>
/// Minimal read-only Groww GET client for MCX data. Logs status/latency/retry on every call and never
/// logs the token. Token comes from Mcx:AccessToken, else a read-only SELECT of SystemSettings.GrowwAccessToken.
/// </summary>
public sealed class GrowwMcxClient(IOptions<McxSettings> options, IConfiguration config, ILogger<GrowwMcxClient> log)
{
    private string ConnectionString =>
        !string.IsNullOrWhiteSpace(options.Value.ConnectionString) ? options.Value.ConnectionString : config.GetConnectionString("DefaultConnection") ?? "";

    private readonly McxSettings _s = options.Value;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private string _token = "";
    private DateTime _tokenAt = DateTime.MinValue;

    private async Task<string> TokenAsync(bool force, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_s.AccessToken)) return _s.AccessToken;
        if (!force && _token.Length > 0 && DateTime.UtcNow - _tokenAt < TimeSpan.FromMinutes(10)) return _token;
        if (string.IsNullOrWhiteSpace(ConnectionString))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection (or Mcx:AccessToken) not configured");

        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT [Value] FROM SystemSettings WHERE [Key] = @k", conn);
        cmd.Parameters.AddWithValue("@k", "GrowwAccessToken");
        _token = (await cmd.ExecuteScalarAsync(ct)) as string ?? "";
        _tokenAt = DateTime.UtcNow;
        return _token;
    }

    /// <summary>GET returning body text, or null on persistent failure. Retries 429 with backoff and 401 once with a fresh token.</summary>
    public async Task<string?> GetAsync(string pathAndQuery, string label, CancellationToken ct)
    {
        var refreshed = false;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _s.GrowwBaseUrl.TrimEnd('/') + pathAndQuery);
                req.Headers.TryAddWithoutValidation("X-API-VERSION", "1.0");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(refreshed, ct));
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                log.LogDebug("Groww GET {Label} {Status} {Ms}ms attempt={Attempt}", label, (int)resp.StatusCode, sw.ElapsedMilliseconds, attempt);

                if (resp.StatusCode == HttpStatusCode.OK) return body;
                if (resp.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)), ct); continue; }
                if (resp.StatusCode == HttpStatusCode.Unauthorized && !refreshed) { refreshed = true; continue; }

                log.LogWarning("Groww GET {Label} failed {Status} {Ms}ms attempt={Attempt} body={Body}",
                    label, (int)resp.StatusCode, sw.ElapsedMilliseconds, attempt, body.Length > 300 ? body[..300] : body);
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Groww GET {Label} exception {Ms}ms attempt={Attempt}", label, sw.ElapsedMilliseconds, attempt);
                await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct);
            }
        }
        return null;
    }
}
