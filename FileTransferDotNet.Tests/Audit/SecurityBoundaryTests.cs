using System.Net;
using Xunit;

namespace FileTransferDotNet.Tests.Audit;

/// <summary>
/// 安全边界审计：跨房间越权、非法输入、超大/越界分片、不存在的会话、基线安全响应头。
/// 价值不在"成功路径"，而在确认信任边界（URL/表单）上的每个口子都有人守。
/// </summary>
public class SecurityBoundaryTests : IClassFixture<TestApp>
{
    private readonly TestApp _app;

    public SecurityBoundaryTests(TestApp app) => _app = app;

    private static Task<HttpResponseMessage> UploadWholeAsync(HttpClient client, string roomCode, string fileName, byte[] content) =>
        client.PostAsync("/api/files/upload", TestData.FileForm("file", fileName, content, ("roomCode", roomCode)));

    private static string[] ChunkFiles(TestApp app, string roomCode, string fileId)
    {
        var directory = Path.Combine(app.TempDir, "chunks", roomCode, fileId);
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            : Array.Empty<string>();
    }

    [Fact]
    public async Task FilesInOneRoom_AreNotReachableFromAnotherRoom()
    {
        using var client = _app.CreateClient();
        var roomA = _app.SeedRoom();
        var roomB = _app.SeedRoom();

        var uploaded = await TestData.ReadJsonAsync<UploadDto>(
            await UploadWholeAsync(client, roomA, "secret.bin", TestData.Bytes(4096, seed: 51)));
        Assert.True(uploaded.Success);
        var fileId = uploaded.FileId!;

        var listB = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={roomB}"));
        Assert.Equal(0, listB.TotalCount);

        // 拿 B 的取件码 + A 的 fileId：既不能读到，也不能删掉
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/files/download/{fileId}?roomCode={roomB}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/files/delete/{fileId}?roomCode={roomB}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/files/download/{fileId}?roomCode={roomA}")).StatusCode);

        // 分片会话同样按房间隔离
        var session = await TestChunks.StartAsync(client, roomA, "chunked.bin", TestChunks.ChunkSize * 2);
        var crossRoomChunk = await TestChunks.UploadRawAsync(client, roomB, session.FileId, session.FileName,
            TestData.Bytes(TestChunks.ChunkSize, seed: 54), 0, session.TotalChunks, TestChunks.ChunkSize, session.TotalSize);
        Assert.Equal(HttpStatusCode.BadRequest, crossRoomChunk.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/files/upload-status?roomCode={roomB}&fileId={session.FileId}")).StatusCode);
        Assert.Empty(ChunkFiles(_app, roomA, session.FileId));
    }

    [Fact]
    public async Task ChunkUpload_RejectsOutOfRangeOversizedAndUnknownSession()
    {
        using var client = _app.CreateClient();
        var room = _app.SeedRoom();
        var content = TestData.Bytes(TestChunks.ChunkSize + 100, seed: 52);
        var session = await TestChunks.StartAsync(client, room, "bounds.bin", content.Length);
        Assert.Equal(2, session.TotalChunks);

        var firstChunk = content[..TestChunks.ChunkSize];

        // 索引越界：会话只声明 2 片
        Assert.Equal(HttpStatusCode.BadRequest, (await TestChunks.UploadRawAsync(client, room, session.FileId, session.FileName,
            firstChunk, 2, session.TotalChunks, TestChunks.ChunkSize, content.Length)).StatusCode);

        // 分片比会话边界大：用小 totalSize 开会话、每片塞大块能合并出超限文件，必须拒绝
        Assert.Equal(HttpStatusCode.BadRequest, (await TestChunks.UploadRawAsync(client, room, session.FileId, session.FileName,
            TestData.Bytes(TestChunks.ChunkSize * 2, seed: 53), 0, session.TotalChunks, TestChunks.ChunkSize, content.Length)).StatusCode);

        // 分片哈希不符：拒绝，且不能把分片留在临时目录
        Assert.Equal(HttpStatusCode.BadRequest, (await TestChunks.UploadRawAsync(client, room, session.FileId, session.FileName,
            firstChunk, 0, session.TotalChunks, TestChunks.ChunkSize, content.Length, chunkHash: new string('0', 32))).StatusCode);

        // 未知会话
        Assert.Equal(HttpStatusCode.BadRequest, (await TestChunks.UploadRawAsync(client, room, Guid.NewGuid().ToString("N"), "x.bin",
            firstChunk, 0, session.TotalChunks, TestChunks.ChunkSize, content.Length)).StatusCode);

        // 状态查询/清理的非法参数与未知会话
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.GetAsync($"/api/files/upload-status?roomCode={room}&fileId=..%5Cappsettings.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/files/upload-status?roomCode={room}&fileId={Guid.NewGuid():N}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.DeleteAsync($"/api/files/cleanup-upload/..%5Cappsettings.json?roomCode={room}")).StatusCode);

        // 被拒绝的分片一个都不能落盘
        Assert.Empty(ChunkFiles(_app, room, session.FileId));
    }

    [Fact]
    public async Task StartChunkUpload_RejectsInvalidSizeHashAndRoom()
    {
        using var client = _app.CreateClient();
        var room = _app.SeedRoom();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", TestChunks.StartForm(room, "a.bin", 0))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", TestChunks.StartForm(room, "a.bin", -5))).StatusCode);
        // 测试宿主把上限压到 2MB
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", TestChunks.StartForm(room, "a.bin", 3 * 1024 * 1024))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", TestChunks.StartForm(room, "a.bin", 1024, fileHash: "not-a-md5"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/files/start-chunk-upload", TestChunks.StartForm("bad room", "a.bin", 1024))).StatusCode);
    }

    [Fact]
    public async Task TextRoomCheck_InvalidAndUnknownCodes_AreRejectedWithoutServerError()
    {
        using var client = _app.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/text/room/check?code=")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/text/room/check?code=..%2Fx")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/text/room/check?code={TestData.NewCode(10)}")).StatusCode);
    }

    [Fact]
    public async Task Responses_CarryBaselineSecurityHeaders()
    {
        using var client = _app.CreateClient();

        var response = await client.GetAsync("/api/config/room");

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("SAMEORIGIN", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }
}
