using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FileTransferDotNet.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FileTransferDotNet.Tests;

/// <summary>
/// 测试宿主：跑真实的 Program 管道（中间件、路由、SignalR、服务），
/// 只把上传/临时目录指到临时路径，避免污染仓库与并行用例。
/// </summary>
public class TestApp : WebApplicationFactory<Program>
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ft-tests", Guid.NewGuid().ToString("N"));

    public string UploadsDir => Path.Combine(Root, "uploads");

    public string TempDir => Path.Combine(Root, "temp");

    /// <summary>
    /// 直接通过 DI 建房间，用于给非房间用例准备现场：
    /// create-room 接口本身有限流（10 次/分钟/IP），测试里大量依赖它会被自己的限流挡住。
    /// </summary>
    public string SeedRoom()
    {
        var code = TestData.NewCode();
        Services.GetRequiredService<FileTransferDotNet.Services.IWebRTCService>().CreateRoom(code);
        return code;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            // 跳过"未标注 [AllowAnonymous] 一律要求登录"的回退策略：
            // 业务用例不必每个请求先走一遍登录；鉴权本身由 AuthTests 用未覆盖的宿主单独验证。
            services.AddAuthorization(options => options.FallbackPolicy = null);

            services.PostConfigure<FileUploadConfiguration>(config =>
            {
                config.UploadsDirectory = UploadsDir;
                config.TempDirectory = TempDir;
                // 压小上限，让"文件过大"这条分支不用真传几百 MB
                config.MaxFileSizeMB = 2;
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, true);
            }
        }
        catch (IOException)
        {
            // 句柄还没释放完，临时目录留给系统清理
        }
    }
}

internal static class TestData
{
    private const string CodeChars = "123456789ABCDEFGHIJKLMNPQRSTUVWXYZ";

    /// <summary>生成合法取件码（合法字符集，长度可指定）。</summary>
    public static string NewCode(int length = 8) =>
        new(Enumerable.Range(0, length).Select(_ => CodeChars[Random.Shared.Next(CodeChars.Length)]).ToArray());

    public static byte[] Bytes(int size, int seed = 0)
    {
        var buffer = new byte[size];
        new Random(seed).NextBytes(buffer);
        return buffer;
    }

    public static string Md5(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));

    public static MultipartFormDataContent FileForm(
        string field,
        string fileName,
        byte[] content,
        params (string Key, string? Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        foreach (var (key, value) in fields)
        {
            if (value is not null)
            {
                form.Add(new StringContent(value), key);
            }
        }

        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, field, fileName);
        return form;
    }

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        var value = JsonSerializer.Deserialize<T>(json, JsonOptions);
        if (value is null)
        {
            throw new InvalidOperationException($"响应不是预期的 JSON: {json}");
        }

        return value;
    }
}

internal sealed record CreateRoomDto(bool Success, string RoomCode, int ExpirationHours, string? Message);

internal sealed record RoomStatusDto(bool Success, bool Exists, string? Code, bool SenderOnline, bool ReceiverOnline);

internal sealed record FileItemDto(string FileId, string FileName, string RelativePath, long FileSize);

internal sealed record FileListDto(bool Success, string RoomCode, List<FileItemDto> Files, int TotalCount);

internal sealed record UploadDto(bool Success, string? Message, string? FileId, string? FileName, long FileSize);

internal sealed record ChunkUploadDto(bool Success, string FileId, int UploadedChunks, double Progress, bool IsCompleted);

internal sealed record ChunkSessionDto(string FileId, string FileName, long TotalSize, int TotalChunks, long ChunkSize);

internal sealed record UploadStatusDto(bool Success, string FileId, bool IsCompleted, double Progress, List<int> UploadedChunkIndexes, List<int> MissingChunkIndexes);

/// <summary>
/// 分片上传的请求构造，多个测试类共用。
/// </summary>
internal static class TestChunks
{
    /// <summary>测试统一用最小分片尺寸：分片越小请求越多，越容易压出并发问题。</summary>
    public const int ChunkSize = 64 * 1024;

    public static async Task<ChunkSessionDto> StartAsync(HttpClient client, string roomCode, string fileName, long totalSize)
    {
        var response = await client.PostAsync("/api/files/start-chunk-upload", StartForm(roomCode, fileName, totalSize));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestData.ReadJsonAsync<ChunkSessionDto>(response);
    }

    public static MultipartFormDataContent StartForm(string roomCode, string fileName, long totalSize, string? fileHash = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(roomCode), "roomCode" },
            { new StringContent(fileName), "fileName" },
            { new StringContent(totalSize.ToString()), "totalSize" },
            { new StringContent(ChunkSize.ToString()), "chunkSize" }
        };

        if (fileHash is not null)
        {
            form.Add(new StringContent(fileHash), "fileHash");
        }

        return form;
    }

    /// <summary>传第 index 片，内容从 content 里切。</summary>
    public static Task<HttpResponseMessage> UploadAsync(
        HttpClient client,
        string roomCode,
        ChunkSessionDto session,
        byte[] content,
        int index,
        string? chunkHash = null,
        string? fileHash = null)
    {
        var offset = index * ChunkSize;
        var slice = content[offset..Math.Min(offset + ChunkSize, content.Length)];
        return UploadRawAsync(client, roomCode, session.FileId, session.FileName, slice, index, session.TotalChunks, ChunkSize, content.Length, chunkHash, fileHash);
    }

    /// <summary>任意分片内容：越界索引、超大分片、哈希不符这些用例要自己控制字节。</summary>
    public static Task<HttpResponseMessage> UploadRawAsync(
        HttpClient client,
        string roomCode,
        string fileId,
        string fileName,
        byte[] slice,
        int index,
        int totalChunks,
        long chunkSize,
        long totalSize,
        string? chunkHash = null,
        string? fileHash = null) =>
        client.PostAsync("/api/files/upload-chunk", TestData.FileForm(
            "chunk",
            "chunk.bin",
            slice,
            ("roomCode", roomCode),
            ("fileId", fileId),
            ("fileName", fileName),
            ("chunkIndex", index.ToString()),
            ("totalChunks", totalChunks.ToString()),
            ("chunkSize", chunkSize.ToString()),
            ("totalSize", totalSize.ToString()),
            ("chunkHash", chunkHash),
            ("fileHash", fileHash)));
}
