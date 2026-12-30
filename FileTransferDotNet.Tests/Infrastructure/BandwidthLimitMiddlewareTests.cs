using System.Diagnostics;
using FileTransferDotNet.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FileTransferDotNet.Tests.Infrastructure;

/// <summary>
/// 带宽限速中间件：只接管下载/上传两条路径，其余请求必须原样透传。
/// </summary>
public class BandwidthLimitMiddlewareTests
{
    private static BandwidthLimitMiddleware Create(long downloadKbps = 0, long uploadKbps = 0)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TransferSettings:DownloadLimitKBps"] = downloadKbps.ToString(),
                ["TransferSettings:UploadLimitKBps"] = uploadKbps.ToString()
            })
            .Build();

        return new BandwidthLimitMiddleware(_ => Task.CompletedTask, configuration);
    }

    private static (DefaultHttpContext Context, MemoryStream Body) CreateContext(string method, string path, byte[]? requestBody = null)
    {
        var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Body = new MemoryStream(requestBody ?? Array.Empty<byte>());
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(responseBody));
        return (context, responseBody);
    }

    [Fact]
    public async Task DownloadPath_WrapsResponseBody_AndPacesWrites()
    {
        var (context, body) = CreateContext(HttpMethods.Get, "/api/files/download/abc?roomCode=ABCD1234");
        await Create(downloadKbps: 100).InvokeAsync(context);

        var feature = context.Features.Get<IHttpResponseBodyFeature>()!;
        Assert.IsType<ThrottledResponseBodyFeature>(feature);

        var payload = TestData.Bytes(4 * 1024);
        var clock = Stopwatch.StartNew();
        await feature.Stream.WriteAsync(payload);
        await feature.Stream.FlushAsync();
        clock.Stop();

        Assert.Equal(payload, body.ToArray());
        Assert.True(clock.ElapsedMilliseconds >= 20, $"下载限速未生效，仅耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task UploadPath_WrapsRequestBody_AndPacesReads()
    {
        var payload = TestData.Bytes(8 * 1024);
        var (context, _) = CreateContext(HttpMethods.Post, "/api/files/upload-chunk", payload);
        await Create(uploadKbps: 50).InvokeAsync(context);

        var buffer = new byte[payload.Length];
        var total = 0;
        var clock = Stopwatch.StartNew();
        int read;
        while (total < buffer.Length && (read = await context.Request.Body.ReadAsync(buffer.AsMemory(total))) > 0)
        {
            total += read;
        }
        clock.Stop();

        Assert.Equal(payload.Length, total);
        Assert.Equal(payload, buffer);
        Assert.True(clock.ElapsedMilliseconds >= 100, $"上传限速未生效，仅耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task OtherPaths_AreNotWrapped()
    {
        var (context, _) = CreateContext(HttpMethods.Get, "/api/room-info?code=ABCD1234");
        var originalFeature = context.Features.Get<IHttpResponseBodyFeature>();
        var originalBody = context.Request.Body;

        await Create(downloadKbps: 100, uploadKbps: 100).InvokeAsync(context);

        Assert.Same(originalFeature, context.Features.Get<IHttpResponseBodyFeature>());
        Assert.Same(originalBody, context.Request.Body);
    }

    [Fact]
    public async Task ZeroLimit_DisablesThrottling()
    {
        var (context, _) = CreateContext(HttpMethods.Get, "/api/files/download/abc");
        var originalFeature = context.Features.Get<IHttpResponseBodyFeature>();

        await Create(downloadKbps: 0, uploadKbps: 0).InvokeAsync(context);

        Assert.Same(originalFeature, context.Features.Get<IHttpResponseBodyFeature>());
    }
}
