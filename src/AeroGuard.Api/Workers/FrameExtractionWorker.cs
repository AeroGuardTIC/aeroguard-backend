using AeroGuard.DataAccess.Services;

namespace AeroGuard.Api.Workers;

/// <summary>Background post-upload frame extraction. Runs only after upload, never during flight.</summary>
public class FrameExtractionWorker(IServiceScopeFactory scopes, IConfiguration config, ILogger<FrameExtractionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("FrameExtraction:WorkerEnabled", true))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<FrameExtractionProcessor>();
                while ((await processor.ProcessNextAsync(stoppingToken)).Outcome != ExtractionOutcome.NothingToDo)
                {
                    // keep draining the queue
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Frame extraction worker iteration failed");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
