using AIMRAN_Data_Science_Lab.Services;
using AimranDataScienceLab.Engine;

// Never start an unmanaged interpreter from a web request.
internal sealed class IsolatedRuntimeHost(IEngineManager manager,ILogger<IsolatedRuntimeHost> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if(!OperatingSystem.IsWindows() || !RuntimeMonitor.Isolated)return;
        await Task.WhenAll(Enum.GetValues<ExternalEngine>().Select(async engine=>{
            try{
                if(!await manager.StartEngineAsync(engine,stoppingToken))
                    log.LogWarning("{Engine} did not confirm readiness",engine);
            }catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){}
        }));
    }
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await manager.ShutdownAllAsync();
    }
}
