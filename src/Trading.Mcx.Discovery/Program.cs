if (args.Contains("probe4")) { await Probe4.RunAsync("E:/Shekhar.Testv1/Shekhar.Testv1/src/Trading.Worker/appsettings.json"); return; }
if (args.Contains("probe3")) { await Probe3.RunAsync("E:/Shekhar.Testv1/Shekhar.Testv1/src/Trading.Worker/appsettings.json"); return; }
if (args.Contains("probe2")) { await Probe2.RunAsync("E:/Shekhar.Testv1/Shekhar.Testv1/src/Trading.Worker/appsettings.json"); return; }
if (args.Contains("probe")) { await Probe.RunAsync(Path.Combine(args[0], "instrument.csv"), "E:/Shekhar.Testv1/Shekhar.Testv1/src/Trading.Worker/appsettings.json"); return; }
// Read-only MCX discovery: resumable download of Groww's public instrument.csv, then lists
// MCX CRUDEOIL / GOLD contracts. No credentials, no DB, no orders. Standalone project.
const string Url = "https://growwapi-assets.groww.in/instruments/instrument.csv";
var dir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "mcx-discovery");
Directory.CreateDirectory(dir);
var file = Path.Combine(dir, "instrument.csv");

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
for (var attempt = 1; attempt <= 40; attempt++)
{
    long have = File.Exists(file) ? new FileInfo(file).Length : 0;
    try
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Url);
        if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        if ((int)resp.StatusCode == 416) break; // already complete
        resp.EnsureSuccessStatusCode();
        var append = (int)resp.StatusCode == 206;
        await using var fs = new FileStream(file, append ? FileMode.Append : FileMode.Create);
        await using var s = await resp.Content.ReadAsStreamAsync();
        await s.CopyToAsync(fs);
        break; // completed
    }
    catch (Exception ex)
    {
        Console.WriteLine($"attempt {attempt}: {ex.GetType().Name}, have {new FileInfo(file).Length:N0} bytes, retrying");
    }
}

var mcx = File.ReadLines(file).Where(l => l.StartsWith("MCX,", StringComparison.Ordinal)).ToList();
Console.WriteLine($"Bytes={new FileInfo(file).Length:N0}  MCX rows={mcx.Count}");
foreach (var l in mcx.Where(l => l.Contains("CRUDEOIL") || l.Contains("GOLD")).Take(15))
    Console.WriteLine(l);
var types = mcx.Select(l => l.Split(',')).Where(c => c.Length > 6).GroupBy(c => c[5] + "/" + c[6]).Select(g => $"{g.Key}={g.Count()}");
Console.WriteLine("MCX instrument_type/segment: " + string.Join("  ", types));
