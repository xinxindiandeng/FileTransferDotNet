using System.Diagnostics;
using System.Net;
using FileTransferDotNet.Infrastructure;
using FileTransferDotNet.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FileTransferDotNet.Tests.Audit;

/// <summary>
/// 性能 / GC / 并发审计基准。阈值放得比较宽（CI 机器是共享的），
/// 目的是卡住"数量级退化"：谁把零分配的热路径改成分配、把限速写成死循环、
/// 或让并发退化成串行，这里会直接红。
/// </summary>
public class PerformanceAndAllocationTests : IClassFixture<TestApp>
{
    private readonly TestApp _app;

    public PerformanceAndAllocationTests(TestApp app) => _app = app;

    [Fact]
    public void IsValidCode_HotPath_DoesNotAllocate()
    {
        var hits = 0;
        for (var i = 0; i < 1000; i++)
        {
            hits += SafePath.IsValidCode("ABCD1234") ? 1 : 0;
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 1_000_000; i++)
        {
            hits += SafePath.IsValidCode("ABCD1234") ? 1 : 0;
        }
        clock.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1_001_000, hits);
        Assert.True(allocated < 1024, $"取件码校验单次分配了 {allocated} 字节，热路径应为零分配");
        Assert.True(clock.ElapsedMilliseconds < 2000, $"百万次校验耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void RoomFileIndex_Get_HotPath_DoesNotAllocate()
    {
        var code = TestData.NewCode();
        var index = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
        try
        {
            index.Set(code, "a.bin", "dir");
            Assert.Equal("dir", index.Get(code, "a.bin")); // 预热：首次会从磁盘回放

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100_000; i++)
            {
                _ = index.Get(code, "a.bin");
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(allocated < 64 * 1024, $"十万次索引查询分配了 {allocated} 字节");
        }
        finally
        {
            index.RemoveRoom(code);
        }
    }

    [Fact]
    public void CombineUnderRoot_HotPath_IsCheap()
    {
        var root = Path.Combine(Path.GetTempPath(), "ft-perf-root");
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 100_000; i++)
        {
            Assert.NotNull(SafePath.CombineUnderRoot(root, "ABCD1234", "a.bin"));
        }
        clock.Stop();

        Assert.True(clock.ElapsedMilliseconds < 5000, $"十万次路径拼接耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task Hash_LargeFile_UsesBoundedMemory()
    {
        var service = new ChunkUploadService(
            NullLogger<ChunkUploadService>.Instance,
            new WebRTCService(
                NullLogger<WebRTCService>.Instance,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                Microsoft.Extensions.Options.Options.Create(new FileTransferDotNet.Configuration.FileUploadConfiguration
                {
                    UploadsDirectory = Path.Combine(Path.GetTempPath(), "ft-perf-hash", "uploads"),
                    TempDirectory = Path.Combine(Path.GetTempPath(), "ft-perf-hash", "temp")
                }),
                new RoomFileIndex(NullLogger<RoomFileIndex>.Instance)),
            Microsoft.Extensions.Options.Options.Create(new FileTransferDotNet.Configuration.FileUploadConfiguration
            {
                UploadsDirectory = Path.Combine(Path.GetTempPath(), "ft-perf-hash", "uploads"),
                TempDirectory = Path.Combine(Path.GetTempPath(), "ft-perf-hash", "temp")
            }));

        var data = TestData.Bytes(16 * 1024 * 1024, seed: 21);
        await using var stream = new MemoryStream(data);

        var before = GC.GetTotalAllocatedBytes(true);
        var clock = Stopwatch.StartNew();
        var hash = await service.ComputeFileHashFromStreamAsync(stream);
        clock.Stop();
        var allocated = GC.GetTotalAllocatedBytes(true) - before;

        Assert.Equal(TestData.Md5(data), hash);
        // 16MB 文件的哈希增量分配应远小于文件本身（缓冲来自内存池）
        Assert.True(allocated < 4 * 1024 * 1024, $"哈希 16MB 增量分配 {allocated / 1024}KB");
        Assert.True(clock.ElapsedMilliseconds < 5000, $"哈希 16MB 耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void RoomCreation_Parallel_IsUniqueAndFast()
    {
        using var service = new WebRTCService(
            NullLogger<WebRTCService>.Instance,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Options.Options.Create(new FileTransferDotNet.Configuration.FileUploadConfiguration()),
            new RoomFileIndex(NullLogger<RoomFileIndex>.Instance));

        var codes = new System.Collections.Concurrent.ConcurrentBag<string>();
        var clock = Stopwatch.StartNew();
        Parallel.For(0, 100, _ => codes.Add(service.CreateNewRoom()));
        clock.Stop();

        Assert.Equal(100, codes.Distinct().Count());
        Assert.True(clock.ElapsedMilliseconds < 5000, $"并行建 100 个房间耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void FileIndex_ParallelUpdates_StayConsistent()
    {
        var code = TestData.NewCode();
        var index = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
        try
        {
            Parallel.For(0, 8, worker =>
            {
                for (var i = 0; i < 200; i++)
                {
                    index.Set(code, $"w{worker}-{i}.bin", $"d{worker}");
                    if (i % 3 == 0)
                    {
                        index.Remove(code, $"w{worker}-{i}.bin");
                    }
                }
            });

            var reloaded = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
            var expected = Enumerable.Range(0, 8).Sum(w => Enumerable.Range(0, 200).Count(i => i % 3 != 0));
            var actual = Enumerable.Range(0, 8).Sum(w => Enumerable.Range(0, 200).Count(i => i % 3 != 0 && reloaded.Get(code, $"w{w}-{i}.bin") == $"d{w}"));

            Assert.Equal(expected, actual);
        }
        finally
        {
            index.RemoveRoom(code);
        }
    }

    [Fact]
    public async Task ApiUpload_LatencyAndAllocation_AreBounded()
    {
        using var client = _app.CreateClient();
        var code = _app.SeedRoom();
        var content = TestData.Bytes(1024 * 1024, seed: 22);

        var before = GC.GetTotalAllocatedBytes(true);
        var clock = Stopwatch.StartNew();
        var response = await client.PostAsync("/api/files/upload",
            TestData.FileForm("file", "one-meg.bin", content, ("roomCode", code)));
        clock.Stop();
        var allocated = GC.GetTotalAllocatedBytes(true) - before;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(clock.ElapsedMilliseconds < 5000, $"上传 1MB 耗时 {clock.ElapsedMilliseconds}ms");
        // 整个请求（含 multipart 解析与响应）的分配量应远小于反复整文件读写造成的量级
        Assert.True(allocated < 50 * 1024 * 1024, $"上传 1MB 分配了 {allocated / 1024 / 1024}MB");
    }

    [Fact]
    public async Task MultiUserParallelUploads_StayIsolated()
    {
        using var client = _app.CreateClient();
        var rooms = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            rooms.Add(_app.SeedRoom());
        }

        var clock = Stopwatch.StartNew();
        var uploads = rooms.SelectMany(room => Enumerable.Range(0, 4).Select(async i =>
        {
            var response = await client.PostAsync("/api/files/upload",
                TestData.FileForm("file", $"u{i}.bin", TestData.Bytes(256 * 1024, seed: i + 1), ("roomCode", room)));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }));
        await Task.WhenAll(uploads);
        clock.Stop();

        foreach (var room in rooms)
        {
            var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={room}"));
            // 每个房间只应看到自己的 4 个文件，不能串号
            Assert.Equal(4, list.TotalCount);
            Assert.All(list.Files, f => Assert.Matches("^[0-9a-f]{32}_u[0-3]\\.bin$", f.FileId));
        }

        Assert.True(clock.ElapsedMilliseconds < 15000, $"24 个并发上传耗时 {clock.ElapsedMilliseconds}ms");
    }
}
