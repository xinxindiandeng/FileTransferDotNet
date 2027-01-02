using FileTransferDotNet.Configuration;
using FileTransferDotNet.Infrastructure;
using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace FileTransferDotNet.Tests.Services;

/// <summary>
/// 分片上传：参数夹取、分片校验、合并原子性、断点续传（重启恢复）、秒传去重。
/// </summary>
public class ChunkUploadServiceTests
{
    private const int ChunkSize = 64 * 1024;

    private sealed class Harness : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ft-chunk-tests", Guid.NewGuid().ToString("N"));

        public FileUploadConfiguration FileConfig { get; }

        public WebRTCService RoomService { get; }

        public ChunkUploadService Service { get; }

        public Harness()
        {
            FileConfig = new FileUploadConfiguration
            {
                UploadsDirectory = Path.Combine(Root, "uploads"),
                TempDirectory = Path.Combine(Root, "temp"),
                MaxFileSizeMB = 2
            };

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RoomSettings:MaxRooms"] = "500",
                    ["RoomSettings:RoomExpirationHours"] = "24"
                })
                .Build();

            RoomService = new WebRTCService(
                NullLogger<WebRTCService>.Instance,
                configuration,
                Options.Create(FileConfig),
                new RoomFileIndex(NullLogger<RoomFileIndex>.Instance));

            Service = NewService();
        }

        /// <summary>模拟进程重启：同一套目录与房间服务，重新构造一个上传服务。</summary>
        public ChunkUploadService NewService() =>
            new(NullLogger<ChunkUploadService>.Instance, RoomService, Options.Create(FileConfig));

        public string ChunkDir(string code, string fileId) =>
            Path.Combine(FileConfig.GetTempDirectoryPath(), "chunks", code, fileId);

        public void Dispose()
        {
            RoomService.Dispose();
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static ChunkUploadRequest Request(string code, string fileId, string fileName, int index, int totalChunks, byte[] data, string chunkHash = "", string? fileHash = null) => new()
    {
        Chunk = new FormFile(new MemoryStream(data), 0, data.Length, "chunk", "chunk.bin"),
        RoomCode = code,
        FileId = fileId,
        FileName = fileName,
        ChunkIndex = index,
        TotalChunks = totalChunks,
        ChunkSize = data.Length,
        TotalSize = (long)data.Length * totalChunks,
        ChunkHash = chunkHash,
        FileHash = fileHash
    };

    [Fact]
    public async Task Start_ClampsChunkSize_AndComputesChunkCount()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();

        var tooSmall = await harness.Service.StartUploadSessionAsync(code, "a.bin", 300 * 1024, 0, 1);
        Assert.Equal(ChunkSize, tooSmall.ChunkSize);
        Assert.Equal(5, tooSmall.TotalChunks);

        var tooBig = await harness.Service.StartUploadSessionAsync(code, "b.bin", 300 * 1024, 0, 100L * 1024 * 1024);
        Assert.Equal(8 * 1024 * 1024, tooBig.ChunkSize);
        Assert.Equal(1, tooBig.TotalChunks);
    }

    [Fact]
    public async Task Start_RejectsInvalidArguments()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.StartUploadSessionAsync("../x", "a.bin", 1024, 1, ChunkSize));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.StartUploadSessionAsync(code, "a.bin", 0, 1, ChunkSize));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.StartUploadSessionAsync(code, "a.bin", 3L * 1024 * 1024, 1, ChunkSize));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.StartUploadSessionAsync(code, "a.bin", 1024, 1, ChunkSize, "not-a-hash"));
    }

    [Fact]
    public async Task UploadChunk_ReportsProgress()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", 4 * ChunkSize, 4, ChunkSize);

        var response = await harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 4, TestData.Bytes(ChunkSize)));

        Assert.True(response.Success);
        Assert.Equal(1, response.UploadedChunks);
        Assert.Equal(25, response.Progress);
        Assert.Equal(0, response.ChunkIndex);
        Assert.False(response.IsCompleted);
    }

    [Fact]
    public async Task UploadChunk_DoesNotRewriteSessionSnapshotPerChunk()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", 2 * ChunkSize, 2, ChunkSize);

        await harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 2, TestData.Bytes(ChunkSize)));

        // 上传进度以磁盘分片为准，快照只在建会话与完成时写；
        // 否则每个分片都重写整份快照，写盘量随分片数线性放大
        var snapshot = Path.Combine(JsonFileStore.StateRoot, "sessions", code, $"{session.FileId}.json");
        var record = JsonFileStore.Read<UploadSessionRecord>(snapshot);
        Assert.NotNull(record);
        Assert.Empty(record!.UploadedChunkIndexes);

        // 重启后仍能从分片目录恢复出这一片
        var restarted = harness.NewService();
        var status = await restarted.GetUploadStatusAsync(code, session.FileId);
        Assert.Equal(new List<int> { 0 }, status.UploadedChunkIndexes);
    }

    [Fact]
    public async Task UploadChunk_RejectsUnknownSessionAndBadIndex()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", 2 * ChunkSize, 2, ChunkSize);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.UploadChunkAsync(Request(TestData.NewCode(), session.FileId, "a.bin", 0, 2, TestData.Bytes(ChunkSize))));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 2, 2, TestData.Bytes(ChunkSize))));
    }

    [Fact]
    public async Task UploadChunk_SizeNotMatchingSession_IsRejectedAndNotWritten()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        // 会话声明 64KB + 1KB 两片：每片大小由会话决定，客户端不能自报
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", ChunkSize + 1024, 2, ChunkSize);

        // 中间分片塞双倍数据：合并后会超出声明大小（也就能绕开文件大小上限）
        await Assert.ThrowsAsync<ArgumentException>(
            () => harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 2, TestData.Bytes(2 * ChunkSize))));
        // 最后一片必须正好是剩余字节数
        await Assert.ThrowsAsync<ArgumentException>(
            () => harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 1, 2, TestData.Bytes(ChunkSize))));

        Assert.False(File.Exists(Path.Combine(harness.ChunkDir(code, session.FileId), "chunk_000000")), "大小不符的分片不能被写入");
        var status = await harness.Service.GetUploadStatusAsync(code, session.FileId);
        Assert.Empty(status.UploadedChunkIndexes);

        var accepted = await harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 2, TestData.Bytes(ChunkSize)));
        Assert.Equal(1, accepted.UploadedChunks);
    }

    [Fact]
    public async Task UploadChunk_HashMismatch_RejectsAndDeletesChunk()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", 2 * ChunkSize, 2, ChunkSize);

        var wrongHash = TestData.Md5(TestData.Bytes(16, seed: 7));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 2, TestData.Bytes(ChunkSize), wrongHash)));

        Assert.False(File.Exists(Path.Combine(harness.ChunkDir(code, session.FileId), "chunk_000000")), "哈希不符的分片必须删除");
        var status = await harness.Service.GetUploadStatusAsync(code, session.FileId);
        Assert.Empty(status.UploadedChunkIndexes);
    }

    [Fact]
    public async Task AllChunksUploaded_MergesIntoUploadsDirectory()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        const int totalChunks = 3;
        var content = TestData.Bytes(ChunkSize, seed: 1).Concat(TestData.Bytes(ChunkSize, seed: 2)).Concat(TestData.Bytes(1024, seed: 3)).ToArray();
        var session = await harness.Service.StartUploadSessionAsync(code, "报告.bin", content.Length, totalChunks, ChunkSize);

        ChunkUploadResponse? last = null;
        for (var i = 0; i < totalChunks; i++)
        {
            var offset = i * ChunkSize;
            var slice = content[offset..Math.Min(offset + ChunkSize, content.Length)];
            last = await harness.Service.UploadChunkAsync(Request(code, session.FileId, "报告.bin", i, totalChunks, slice));
        }

        Assert.True(last!.IsCompleted);
        var finalPath = Path.Combine(harness.FileConfig.GetUploadsDirectoryPath(), code, $"{session.FileId}_报告.bin");
        Assert.True(File.Exists(finalPath));
        Assert.Equal(content, await File.ReadAllBytesAsync(finalPath));
        // 合并后临时分片目录必须立刻释放，否则同一文件占双份磁盘
        Assert.False(Directory.Exists(harness.ChunkDir(code, session.FileId)));
    }

    [Fact]
    public async Task Merge_FileHashMismatch_LeavesNoFinalFile()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var content = TestData.Bytes(ChunkSize);
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", content.Length, 1, ChunkSize, TestData.Md5(TestData.Bytes(32, seed: 9)));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 1, content)));

        var roomDir = Path.Combine(harness.FileConfig.GetUploadsDirectoryPath(), code);
        Assert.False(File.Exists(Path.Combine(roomDir, $"{session.FileId}_a.bin")));
        Assert.Empty(Directory.Exists(roomDir) ? Directory.GetFiles(roomDir, "*.part") : Array.Empty<string>());
    }

    [Fact]
    public async Task GetStatus_UnknownSession_Throws()
    {
        using var harness = new Harness();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.GetUploadStatusAsync(TestData.NewCode(), Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public async Task CleanupSession_RemovesTempChunksAndSnapshot()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", 2 * ChunkSize, 2, ChunkSize);
        await harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 2, TestData.Bytes(ChunkSize)));

        await harness.Service.CleanupUploadSessionAsync(code, session.FileId);

        Assert.False(Directory.Exists(harness.ChunkDir(code, session.FileId)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetUploadStatusAsync(code, session.FileId));
    }

    [Fact]
    public async Task NewInstance_RestoresUploadedChunks()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var session = await harness.Service.StartUploadSessionAsync(code, "a.bin", 3 * ChunkSize, 3, ChunkSize);
        await harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 0, 3, TestData.Bytes(ChunkSize, seed: 1)));
        await harness.Service.UploadChunkAsync(Request(code, session.FileId, "a.bin", 1, 3, TestData.Bytes(ChunkSize, seed: 2)));

        // 进程重启：新实例必须从会话快照 + 落盘分片恢复进度
        var restarted = harness.NewService();
        var status = await restarted.GetUploadStatusAsync(code, session.FileId);

        Assert.True(status.IsCompleted == false);
        Assert.Equal(new List<int> { 0, 1 }, status.UploadedChunkIndexes);
        Assert.Equal(new List<int> { 2 }, status.MissingChunkIndexes);

        var last = await restarted.UploadChunkAsync(Request(code, session.FileId, "a.bin", 2, 3, TestData.Bytes(ChunkSize, seed: 3)));
        Assert.True(last.IsCompleted);
    }

    [Fact]
    public async Task Deduplication_ByHash_AndByNameAndSize()
    {
        using var harness = new Harness();
        var code = TestData.NewCode();
        var content = TestData.Bytes(ChunkSize, seed: 5);
        var hash = TestData.Md5(content);

        var session = await harness.Service.StartUploadSessionAsync(code, "data.bin", content.Length, 1, ChunkSize, hash);
        await harness.Service.UploadChunkAsync(Request(code, session.FileId, "data.bin", 0, 1, content, fileHash: hash));

        var byHash = await harness.Service.CheckFileExistsAsync(code, hash, "data.bin", content.Length);
        Assert.True(byHash.FileExists);
        Assert.Equal($"{hash}_data.bin", byHash.ExistingFileId);

        var byName = await harness.Service.CheckFileExistsAsync(code, null, "data.bin", content.Length);
        Assert.True(byName.FileExists);

        var differentSize = await harness.Service.CheckFileExistsAsync(code, null, "data.bin", content.Length + 1);
        Assert.False(differentSize.FileExists);

        var unknownRoom = await harness.Service.CheckFileExistsAsync("../x", hash, "data.bin", content.Length);
        Assert.False(unknownRoom.Success);
    }

    [Fact]
    public async Task ComputeHash_DoesNotConsumeStream()
    {
        using var harness = new Harness();
        var data = TestData.Bytes(256 * 1024);
        await using var stream = new MemoryStream(data);
        stream.Position = 128;

        var hash = await harness.Service.ComputeFileHashFromStreamAsync(stream);

        Assert.Equal(TestData.Md5(data), hash);
        Assert.Equal(128, stream.Position);
    }
}
