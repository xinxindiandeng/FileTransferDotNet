using Microsoft.AspNetCore.Http.Features;

namespace FileTransferDotNet.Infrastructure;

/// <summary>
/// 上传/下载带宽限速中间件。
/// 配置为 0 表示不限制；按单连接限速，不维护全局计数，避免引入跨请求锁。
/// </summary>
public sealed class BandwidthLimitMiddleware
{
    private const string DownloadPathPrefix = "/api/files/download";

    private readonly RequestDelegate _next;
    private readonly long _downloadBytesPerSecond;
    private readonly long _uploadBytesPerSecond;

    public BandwidthLimitMiddleware(RequestDelegate next, IConfiguration configuration)
    {
        _next = next;
        _downloadBytesPerSecond = ReadBytesPerSecond(configuration, "TransferSettings:DownloadLimitKBps");
        _uploadBytesPerSecond = ReadBytesPerSecond(configuration, "TransferSettings:UploadLimitKBps");
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;

        if (_downloadBytesPerSecond > 0 && path.StartsWithSegments(DownloadPathPrefix))
        {
            var feature = context.Features.Get<IHttpResponseBodyFeature>();
            if (feature != null)
            {
                context.Features.Set<IHttpResponseBodyFeature>(
                    new ThrottledResponseBodyFeature(feature, _downloadBytesPerSecond));
            }
        }
        else if (_uploadBytesPerSecond > 0 && IsUploadRequest(context))
        {
            context.Request.Body = new ThrottledStream(
                context.Request.Body,
                _uploadBytesPerSecond,
                canRead: true,
                canWrite: false);
        }

        await _next(context);
    }

    private static bool IsUploadRequest(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method)) return false;

        var value = context.Request.Path.Value;
        return string.Equals(value, "/api/files/upload", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "/api/files/upload-chunk", StringComparison.OrdinalIgnoreCase);
    }

    private static long ReadBytesPerSecond(IConfiguration configuration, string key)
    {
        var kbps = configuration.GetValue<long>(key, 0);
        return kbps <= 0 ? 0 : kbps * 1024;
    }
}
