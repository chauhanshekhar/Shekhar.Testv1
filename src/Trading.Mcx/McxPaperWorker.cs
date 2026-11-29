using Microsoft.Extensions.Options;

namespace Trading.Mcx;

/// <summary>
/// Independent MCX paper-trading worker (CRUDEOIL, GOLD). Skeleton only: no broker order
/// placement exists in this project, so live MCX orders are impossible by construction.
/// Strategy is intentionally absent until backtest evidence is approved.
/// </summary>
public sealed class McxPaperWorker(IOptions<McxSettings> options, ILogger<McxPaperWorker> log) : BackgroundService
{
    private readonly McxSettings _s = options.Value;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_s.Enabled)
        {
            log.LogInformation("MCX paper worker disabled (Mcx:Enabled=false). Symbols={Symbols}", string.Join(",", _s.Symbols));
            return;
        }

        log.LogInformation("MCX paper worker started. PAPER ONLY. Symbols={Symbols}", string.Join(",", _s.Symbols));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // TODO(after backtest approval): fetch MCX candles, evaluate, record paper trades.
                await Task.Delay(TimeSpan.FromSeconds(_s.LoopSeconds), ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log.LogError(ex, "MCX paper loop error"); }
        }
    }
}
