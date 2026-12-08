using HydraulicMonitor.Curing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HydraulicMonitor.Web.Services;

/// <summary>养护采集托管服务：每 2 秒推进一帧模拟/真实数据。</summary>
public sealed class CuringHostedService : BackgroundService
{
    private readonly CuringMonitorService _service;
    private readonly ILogger<CuringHostedService> _logger;

    public CuringHostedService(CuringMonitorService service, ILogger<CuringHostedService> logger)
    {
        _service = service;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _service.InitializeAsync(stoppingToken);
        }
        catch (Exception ex)
        {
            // 初始化失败不退出进程：后续轮询会持续重试并刷新离线状态。
            _logger.LogError(ex, "养护服务初始化失败，进入重试模式");
        }
        _logger.LogInformation("养护采集托管服务启动，周期=2s");

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (_service.Chambers.Count == 0)
                    {
                        await _service.InitializeAsync(stoppingToken);
                        if (_service.Chambers.Count == 0) continue;
                    }
                    await _service.PollOnceAsync(2, stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "养护轮询失败");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机
        }
    }
}
