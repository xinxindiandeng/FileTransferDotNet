using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FileTransferDotNet.Tests.Api;

/// <summary>
/// 文件链路：整文件上传/列表/下载/删除、目录上传、断点续传、打包下载、分片上传。
/// </summary>
public class FileApiTests : IClassFixture<TestApp>
{
    private const int ChunkSize = 64 * 1024;

    private readonly TestApp _app;

    public FileApiTests(TestApp app) => _app = app;

    private (HttpClient Client, string Code) CreateRoom()
    {
        var client = _app.CreateClient();
        return (client, _app.SeedRoom());
    }

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, string code, string fileName, byte[] content, string? relativePath = null) =>
        client.PostAsync("/api/files/upload", TestData.FileForm(
            "file",
            fileName,
            content,
            ("roomCode", code),
            ("relativePath", relativePath)));

    private static string RoomDir(TestApp app, string code) => Path.Combine(app.UploadsDir, code);

    [Fact]
    public async Task Upload_List_Download_Roundtrip()
    {
        var (client, code) = CreateRoom();
        using var _ = client;
        var content = TestData.Bytes(128 * 1024, seed: 11);

        var uploaded = await TestData.ReadJsonAsync<UploadDto>(await UploadAsync(client, code, "报告.bin", content));
        Assert.True(uploaded.Success);
        Assert.Equal("报告.bin", uploaded.FileName);
        Assert.Equal(content.Length, uploaded.FileSize);

        var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"));
        Assert.Equal(1, list.TotalCount);
        var item = Assert.Single(list.Files);
        Assert.Equal("报告.bin", item.FileName);
        Assert.Equal(string.Empty, item.RelativePath);

        var download = await client.GetAsync($"/api/files/download/{Uri.EscapeDataString(item.FileId)}?roomCode={code}");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(content, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Upload_WithRangeRequest_SupportsResume()
    {
        var (client, code) = CreateRoom();
        using var _ = client;
        var content = TestData.Bytes(4096, seed: 12);
        var uploaded = await TestData.ReadJsonAsync<UploadDto>(await UploadAsync(client, code, "range.bin", content));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/files/download/{uploaded.FileId}?roomCode={code}");
        request.Headers.Range = new RangeHeaderValue(0, 9);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(content[..10], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Upload_DirectoryMode_KeepsRelativePath()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        await UploadAsync(client, code, "a.jpg", TestData.Bytes(1024, seed: 13), "photos/2024/a.jpg");

        var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"));
        Assert.Equal("photos/2024", Assert.Single(list.Files).RelativePath);
    }

    [Fact]
    public async Task Upload_TraversalFileName_IsFlattenedIntoSingleFile()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        var uploaded = await TestData.ReadJsonAsync<UploadDto>(await UploadAsync(client, code, "../../evil.txt", TestData.Bytes(512, seed: 14)));

        Assert.Equal("evil.txt", uploaded.FileName);
        var roomDir = RoomDir(_app, code);
        var saved = Assert.Single(Directory.GetFiles(roomDir));
        Assert.EndsWith("_evil.txt", saved);
        // 不能有文件被写到房间目录之外
        Assert.Empty(Directory.GetFiles(_app.UploadsDir, "evil.txt"));
        Assert.False(File.Exists(Path.Combine(_app.Root, "evil.txt")));
    }

    [Fact]
    public async Task Upload_EmptyOrMissingRoom_IsRejected()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(client, code, "empty.bin", Array.Empty<byte>())).StatusCode);

        var noRoom = await client.PostAsync("/api/files/upload", TestData.FileForm("file", "a.bin", TestData.Bytes(16), ("roomCode", null)));
        Assert.Equal(HttpStatusCode.BadRequest, noRoom.StatusCode);

        var badRoom = await UploadAsync(client, "bad code", "a.bin", TestData.Bytes(16));
        Assert.Equal(HttpStatusCode.BadRequest, badRoom.StatusCode);
    }

    [Fact]
    public async Task Upload_TooLarge_IsRejected()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        // 测试宿主把上限压到 2MB
        var response = await UploadAsync(client, code, "big.bin", TestData.Bytes(3 * 1024 * 1024));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upload_SameContentTwice_HitsDeduplication()
    {
        var (client, code) = CreateRoom();
        using var _ = client;
        var content = TestData.Bytes(2048, seed: 15);

        var first = await TestData.ReadJsonAsync<UploadDto>(await UploadAsync(client, code, "dup.bin", content));
        var second = await TestData.ReadJsonAsync<UploadDto>(await UploadAsync(client, code, "dup.bin", content));

        Assert.Equal(first.FileId, second.FileId);
        Assert.Contains("秒传", second.Message);
        Assert.Single(Directory.GetFiles(RoomDir(_app, code)));
    }

    [Fact]
    public async Task Download_UnknownOrTraversal_IsRejected()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/files/download/{Guid.NewGuid():N}?roomCode={code}")).StatusCode);

        // 反斜杠不会被路由吃掉，能直达控制器的路径校验
        var traversal = Uri.EscapeDataString("..\\..\\appsettings.json");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/files/download/{traversal}?roomCode={code}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/files/download/{traversal}")).StatusCode);
    }

    [Fact]
    public async Task Delete_RemovesFile_AndFreesIndexEntry()
    {
        var (client, code) = CreateRoom();
        using var _ = client;
        var uploaded = await TestData.ReadJsonAsync<UploadDto>(await UploadAsync(client, code, "gone.bin", TestData.Bytes(300, seed: 16), "dir/gone.bin"));

        var deleted = await client.DeleteAsync($"/api/files/delete/{uploaded.FileId}?roomCode={code}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        Assert.Empty(Directory.GetFiles(RoomDir(_app, code)));
        var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"));
        Assert.Equal(0, list.TotalCount);
    }

    [Fact]
    public async Task Delete_MissingOrTraversal_IsRejected()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/files/delete/{Guid.NewGuid():N}?roomCode={code}")).StatusCode);

        var traversal = Uri.EscapeDataString("..\\..\\appsettings.json");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync($"/api/files/delete/{traversal}?roomCode={code}")).StatusCode);
    }

    [Fact]
    public async Task List_InvalidRoomCode_IsRejected()
    {
        using var client = _app.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/files/list?roomCode=..%2Fx")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/files/list")).StatusCode);
    }

    [Fact]
    public async Task List_UnknownRoom_Returns404_AndDoesNotCreateRoom()
    {
        using var client = _app.CreateClient();
        var code = TestData.NewCode();

        var response = await client.GetAsync($"/api/files/list?roomCode={code}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        // GET 只读：顺手建房会绕过 create-room 的限流，把房间数量刷到上限
        var rooms = _app.Services.GetRequiredService<FileTransferDotNet.Services.IWebRTCService>();
        Assert.False(rooms.IsRoomValid(code));
    }

    [Fact]
    public async Task List_IgnoresPartFiles()
    {
        var (client, code) = CreateRoom();
        using var _ = client;
        await UploadAsync(client, code, "real.bin", TestData.Bytes(128, seed: 17));
        // 合并中的临时文件不能被列表/下载提前暴露
        await File.WriteAllTextAsync(Path.Combine(RoomDir(_app, code), "merging.bin.part"), "half");

        var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"));

        Assert.Equal(1, list.TotalCount);
        Assert.DoesNotContain(list.Files, f => f.FileId.EndsWith(".part"));
    }

    [Fact]
    public async Task DownloadAll_PreservesDirectoryStructure()
    {
        var (client, code) = CreateRoom();
        using var _ = client;
        await UploadAsync(client, code, "a.jpg", TestData.Bytes(256, seed: 18), "photos/2024/a.jpg");
        await UploadAsync(client, code, "b.txt", TestData.Bytes(128, seed: 19), "docs/b.txt");

        var response = await client.GetAsync($"/api/files/download-all?roomCode={code}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
        var names = zip.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "docs/b.txt", "photos/2024/a.jpg" }, names);
    }

    [Fact]
    public async Task DownloadAll_EmptyOrInvalidRoom_IsRejected()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/files/download-all?roomCode={code}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/files/download-all?roomCode=..%2Fx")).StatusCode);
    }

    [Fact]
    public async Task ChunkUpload_FullFlow_CompletesAndIsDownloadable()
    {
        var (client, code) = CreateRoom();
        using var _ = client;
        var content = TestData.Bytes(ChunkSize * 3 + 512, seed: 20);
        var totalChunks = (int)Math.Ceiling(content.Length / (double)ChunkSize);

        var startForm = new MultipartFormDataContent
        {
            { new StringContent(code), "roomCode" },
            { new StringContent("payload.bin"), "fileName" },
            { new StringContent(content.Length.ToString()), "totalSize" },
            { new StringContent(ChunkSize.ToString()), "chunkSize" }
        };
        var start = await client.PostAsync("/api/files/start-chunk-upload", startForm);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var session = await TestData.ReadJsonAsync<ChunkSessionDto>(start);
        Assert.Equal(totalChunks, session.TotalChunks);

        var fileId = session.FileId;

        for (var i = 0; i < totalChunks; i++)
        {
            var offset = i * ChunkSize;
            var slice = content[offset..Math.Min(offset + ChunkSize, content.Length)];
            var chunkForm = TestData.FileForm("chunk", "chunk.bin", slice,
                ("roomCode", code),
                ("fileId", fileId),
                ("fileName", "payload.bin"),
                ("chunkIndex", i.ToString()),
                ("totalChunks", totalChunks.ToString()),
                ("chunkSize", ChunkSize.ToString()),
                ("totalSize", content.Length.ToString()));

            var chunkResponse = await client.PostAsync("/api/files/upload-chunk", chunkForm);
            Assert.Equal(HttpStatusCode.OK, chunkResponse.StatusCode);
        }

        var status = await TestData.ReadJsonAsync<UploadStatusDto>(await client.GetAsync($"/api/files/upload-status?roomCode={code}&fileId={fileId}"));
        Assert.True(status.IsCompleted);
        Assert.Equal(100, status.Progress);
        Assert.Empty(status.MissingChunkIndexes);
        Assert.Equal(totalChunks, status.UploadedChunkIndexes.Count);

        var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"));
        var merged = Assert.Single(list.Files);
        Assert.Equal($"{fileId}_payload.bin", merged.FileId);

        var download = await client.GetAsync($"/api/files/download/{merged.FileId}?roomCode={code}");
        Assert.Equal(content, await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task ChunkUpload_InvalidParameters_AreRejected()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        var zeroSize = new MultipartFormDataContent
        {
            { new StringContent(code), "roomCode" },
            { new StringContent("a.bin"), "fileName" },
            { new StringContent("0"), "totalSize" }
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", zeroSize)).StatusCode);

        var badRoom = new MultipartFormDataContent
        {
            { new StringContent("bad code"), "roomCode" },
            { new StringContent("a.bin"), "fileName" },
            { new StringContent("1024"), "totalSize" }
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", badRoom)).StatusCode);

        var tooLarge = new MultipartFormDataContent
        {
            { new StringContent(code), "roomCode" },
            { new StringContent("a.bin"), "fileName" },
            { new StringContent((3 * 1024 * 1024).ToString()), "totalSize" }
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", tooLarge)).StatusCode);
    }

    [Fact]
    public async Task ChunkUpload_UnknownSessionStatus_ReturnsNotFound()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        var response = await client.GetAsync($"/api/files/upload-status?roomCode={code}&fileId={Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ChunkUpload_Cleanup_RemovesSession()
    {
        var (client, code) = CreateRoom();
        using var _ = client;

        var startForm = new MultipartFormDataContent
        {
            { new StringContent(code), "roomCode" },
            { new StringContent("cleanup.bin"), "fileName" },
            { new StringContent("131072"), "totalSize" },
            { new StringContent(ChunkSize.ToString()), "chunkSize" }
        };
        var session = await TestData.ReadJsonAsync<ChunkSessionDto>(await client.PostAsync("/api/files/start-chunk-upload", startForm));
        var fileId = session.FileId;

        var cleanup = await client.DeleteAsync($"/api/files/cleanup-upload/{fileId}?roomCode={code}");

        Assert.Equal(HttpStatusCode.OK, cleanup.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/files/upload-status?roomCode={code}&fileId={fileId}")).StatusCode);
    }
}
