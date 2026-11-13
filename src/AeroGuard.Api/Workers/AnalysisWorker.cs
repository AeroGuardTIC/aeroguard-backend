using AeroGuard.DataAccess.Services;

namespace AeroGuard.Api.Workers;

/// <summary>D31 single background AI worker over the durable SQL queue. Never started by upload, only by queued jobs.</summary>
public class AnalysisWorker(IServiceScopeFactory scopes, IConfiguration config, ILogger<AnalysisWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("AiInference:WorkerEnabled", true))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<AnalysisProcessor>();
                while ((await processor.ProcessNextAsync(stoppingToken)).Outcome != AnalysisOutcome.NothingToDo)
                {
                    // keep draining the queue
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "AI analysis worker iteration failed");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
