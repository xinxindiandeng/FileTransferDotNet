using FileTransferDotNet.Services;

namespace FileTransferDotNet.BackgroundServices;

/// <summary>
/// 分片上传清理后台服务
/// </summary>
public class ChunkUploadCleanupService : BackgroundService
{
    private readonly ILogger<ChunkUploadCleanupService> _logger;
    private readonly IServiceProvider _serviceProvider;
    
    // 清理间隔时间（每小时清理一次）
    private readonly TimeSpan _cleanupInterval = TimeSpan.FromHours(1);

    public ChunkUploadCleanupService(ILogger<ChunkUploadCleanupService> logger, IServiceProvider serviceProvider)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("分片上传清理服务已启动");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_cleanupInterval, stoppingToken);

                using var scope = _serviceProvider.CreateScope();
                var chunkUploadService = scope.ServiceProvider.GetRequiredService<IChunkUploadService>();
                
                _logger.LogInformation("开始清理过期的分片上传会话");
                await chunkUploadService.CleanupExpiredSessionsAsync();
                _logger.LogInformation("过期会话清理完成");
            }
            catch (OperationCanceledException)
            {
                // 正常停止
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "清理过期会话时发生错误");
                // 继续运行，不要因为一次错误就停止服务
            }
        }

        _logger.LogInformation("分片上传清理服务已停止");
    }
}