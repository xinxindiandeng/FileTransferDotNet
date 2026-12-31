using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace FileTransferDotNet.Tests.Concurrency;

/// <summary>
/// 多用户并发端到端：多房间多客户端同时分片上传、文本收发、边传边读，
/// 外加线程调度 / GC 审计（线程池饥饿探测、分配量与延迟上限）。
/// 阈值按共享 CI 机器放得比较宽，卡的是"数量级退化"与"串房间"这类硬错误。
/// </summary>
public class MultiUserConcurrencyTests : IClassFixture<TestApp>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly TestApp _app;

    public MultiUserConcurrencyTests(TestApp app) => _app = app;

    private HubConnection Connect(string path) =>
        new HubConnectionBuilder()
            .WithUrl($"http://localhost{path}", options =>
            {
                options.HttpMessageHandlerFactory = _ => _app.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();

    private static Task<T> ExpectAsync<T>(HubConnection connection, string method)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<T>(method, value => tcs.TrySetResult(value));
        return WaitAsync(tcs.Task, method);
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, string what)
    {
        var finished = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(finished == task, $"等待 {what} 超时");
        return await task;
    }

    [Fact]
    public async Task ParallelChunkUploads_AcrossRooms_StayIsolatedAndLeaveNoResidue()
    {
        using var client = _app.CreateClient();
        var rooms = Enumerable.Range(0, 3).Select(_ => _app.SeedRoom()).ToList();
        var files = new List<(string Room, string Name, string FileId, byte[] Content)>();

        for (var r = 0; r < rooms.Count; r++)
        {
            for (var f = 0; f < 2; f++)
            {
                // 文件名保持 ASCII，避免断言被 Razor/JSON 编码干扰
                var name = $"r{r}f{f}.bin";
                var content = TestData.Bytes(TestChunks.ChunkSize * 2 + 777, seed: 60 + r * 10 + f);
                var session = await TestChunks.StartAsync(client, rooms[r], name, content.Length);
                Assert.Equal(3, session.TotalChunks);
                files.Add((rooms[r], name, session.FileId, content));
            }
        }

        // 3 房间 × 2 文件 × 3 片 = 18 个分片同时上传
        var clock = Stopwatch.StartNew();
        var responses = await Task.WhenAll(files.SelectMany(file => Enumerable.Range(0, 3)
            .Select(index => TestChunks.UploadAsync(client, file.Room, new ChunkSessionDto(file.FileId, file.Name, file.Content.Length, 3, TestChunks.ChunkSize), file.Content, index))));
        clock.Stop();

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        foreach (var room in rooms)
        {
            var expected = files.Where(file => file.Room == room).ToList();

            var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={room}"));
            Assert.Equal(expected.Count, list.TotalCount);
            Assert.Equal(
                expected.Select(file => $"{file.FileId}_{file.Name}").OrderBy(id => id, StringComparer.Ordinal),
                list.Files.Select(file => file.FileId).OrderBy(id => id, StringComparer.Ordinal));

            foreach (var file in expected)
            {
                var download = await client.GetAsync($"/api/files/download/{file.FileId}_{file.Name}?roomCode={room}");
                Assert.Equal(HttpStatusCode.OK, download.StatusCode);
                Assert.Equal(file.Content, await download.Content.ReadAsByteArrayAsync());

                // 合并后分片目录必须立刻释放，不能留双份磁盘到会话过期
                Assert.False(Directory.Exists(Path.Combine(_app.TempDir, "chunks", room, file.FileId)));
            }

            // 房间目录里不能有 .part 半成品
            Assert.Empty(Directory.GetFiles(Path.Combine(_app.UploadsDir, room), "*.part"));
        }

        Assert.True(clock.ElapsedMilliseconds < 20000, $"18 个并发分片上传耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task TextRooms_ConcurrentBroadcast_DoNotLeakAcrossRooms()
    {
        const int RoomCount = 4;
        var rooms = Enumerable.Range(0, RoomCount).Select(_ => _app.SeedRoom()).ToList();
        var senders = new List<HubConnection>();
        var receivers = new List<HubConnection>();
        var received = new ConcurrentDictionary<string, ConcurrentQueue<string>>();

        try
        {
            for (var i = 0; i < RoomCount; i++)
            {
                var room = rooms[i];
                var queue = new ConcurrentQueue<string>();
                received[room] = queue;

                var sender = Connect("/textHub");
                var receiver = Connect("/textHub");
                senders.Add(sender);
                receivers.Add(receiver);

                var senderReady = ExpectAsync<JsonElement>(sender, "Connected");
                await sender.StartAsync();
                await sender.InvokeAsync("JoinTextRoom", room, "sender");
                await senderReady;

                receiver.On<JsonElement>("TextMessageReceived", message =>
                    queue.Enqueue(message.GetProperty("payload").GetProperty("content").GetString()!));

                var receiverReady = ExpectAsync<JsonElement>(receiver, "Connected");
                await receiver.StartAsync();
                await receiver.InvokeAsync("JoinTextRoom", room, "receiver");
                await receiverReady;
            }

            // 四个房间并发发消息，广播以房间码为组，任何一条串过去都是隔离失效
            await Task.WhenAll(senders.Select((sender, index) =>
                sender.InvokeAsync("SendTextMessage", rooms[index], $"marker-{rooms[index]}")));

            // 留出广播窗口：这段时间里多收到一条就说明串房间
            await Task.Delay(1000);

            for (var i = 0; i < RoomCount; i++)
            {
                Assert.Equal($"marker-{rooms[i]}", Assert.Single(received[rooms[i]]));
            }
        }
        finally
        {
            foreach (var connection in senders.Concat(receivers))
            {
                await connection.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task UploadLoad_DoesNotStarveThreadPool_AndKeepsGcBounded()
    {
        using var client = _app.CreateClient();
        var code = _app.SeedRoom();

        // 每份内容都不同，避免秒传把真实写盘路径跳过
        var payloads = Enumerable.Range(0, 32).Select(i => TestData.Bytes(256 * 1024, seed: 200 + i)).ToArray();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var gen2Before = GC.CollectionCount(2);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        var clock = Stopwatch.StartNew();

        // 线程池饥饿探测：负载期间 20ms 定时器应准时回调，出现秒级空档说明有同步阻塞
        var worstGap = 0L;
        var probe = Task.Run(async () =>
        {
            var local = Stopwatch.StartNew();
            var last = 0L;
            for (var i = 0; i < 25; i++)
            {
                await Task.Delay(20);
                var now = local.ElapsedMilliseconds;
                worstGap = Math.Max(worstGap, now - last);
                last = now;
            }
        });

        var responses = await Task.WhenAll(payloads.Select((payload, i) =>
            client.PostAsync("/api/files/upload", TestData.FileForm("file", $"load{i}.bin", payload, ("roomCode", code)))));

        await probe;
        clock.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var gen2 = GC.CollectionCount(2) - gen2Before;

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(32, (await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"))).TotalCount);

        Assert.True(clock.ElapsedMilliseconds < 30000, $"32 个 256KB 并发上传耗时 {clock.ElapsedMilliseconds}ms");
        // 32MB 净数据，整条链路（multipart 解析 + 落盘 + 响应）分配应保持同数量级
        Assert.True(allocated < 320L * 1024 * 1024, $"并发上传分配了 {allocated / 1024 / 1024}MB");
        // 大对象不该频繁进 Gen2；数量级退化会在这里变红
        Assert.True(gen2 <= 10, $"并发上传触发了 {gen2} 次 Gen2 GC");
        Assert.True(worstGap < 2000, $"负载期间定时器最大空档 {worstGap}ms，疑似线程池饥饿");
    }

    [Fact]
    public async Task DuplicateChunkRetries_Concurrently_DoNotFailOrCorrupt()
    {
        using var client = _app.CreateClient();
        var code = _app.SeedRoom();
        var content = TestData.Bytes(TestChunks.ChunkSize * 2 + 512, seed: 42);
        var session = await TestChunks.StartAsync(client, code, "retry.bin", content.Length);
        Assert.Equal(3, session.TotalChunks);

        // 先按正常顺序传完前两片
        Assert.Equal(HttpStatusCode.OK, (await TestChunks.UploadAsync(client, code, session, content, 0)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TestChunks.UploadAsync(client, code, session, content, 1)).StatusCode);

        // 最后一片超时重试：同一分片 4 个请求并发到达，同时混入重复的旧分片。
        // 修复前并发写同一分片文件会撞 FileShare.None 直接 500。
        var retries = Enumerable.Range(0, 8)
            .Select(i => i % 2 == 0
                ? TestChunks.UploadAsync(client, code, session, content, 2)
                : TestChunks.UploadAsync(client, code, session, content, 1))
            .ToArray();
        var responses = await Task.WhenAll(retries);

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        var status = await TestData.ReadJsonAsync<UploadStatusDto>(
            await client.GetAsync($"/api/files/upload-status?roomCode={code}&fileId={session.FileId}"));
        Assert.True(status.IsCompleted);
        Assert.Empty(status.MissingChunkIndexes);

        var list = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"));
        var merged = Assert.Single(list.Files);
        Assert.Equal($"{session.FileId}_{session.FileName}", merged.FileId);

        var download = await client.GetAsync($"/api/files/download/{merged.FileId}?roomCode={code}");
        Assert.Equal(content, await download.Content.ReadAsByteArrayAsync());
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.UploadsDir, code), "*.part"));
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.TempDir, "chunks", code), "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ListAndDownloadAll_WhileUploading_NeverSeePartialFiles()
    {
        using var client = _app.CreateClient();
        var code = _app.SeedRoom();

        var expected = new ConcurrentDictionary<string, byte[]>();
        var uploads = Enumerable.Range(0, 6).Select(async i =>
        {
            var content = TestData.Bytes(512 * 1024, seed: 300 + i);
            var response = await client.PostAsync("/api/files/upload", TestData.FileForm("file", $"mix{i}.bin", content, ("roomCode", code)));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var uploaded = await TestData.ReadJsonAsync<UploadDto>(response);
            expected[uploaded.FileId!] = content;
        });

        // 边传边读：列表与打包下载不能抛 500，也不能把 .part 半成品暴露出来
        var readers = Enumerable.Range(0, 10).Select(async _ =>
        {
            var listResponse = await client.GetAsync($"/api/files/list?roomCode={code}");
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
            var list = await TestData.ReadJsonAsync<FileListDto>(listResponse);
            Assert.All(list.Files, file => Assert.DoesNotContain(".part", file.FileId, StringComparison.OrdinalIgnoreCase));

            var zip = await client.GetAsync($"/api/files/download-all?roomCode={code}");
            Assert.True(zip.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, $"打包下载返回 {(int)zip.StatusCode}");
            if (zip.StatusCode == HttpStatusCode.OK)
            {
                using var archive = new System.IO.Compression.ZipArchive(await zip.Content.ReadAsStreamAsync());
                Assert.All(archive.Entries, entry => Assert.DoesNotContain(".part", entry.FullName, StringComparison.OrdinalIgnoreCase));
            }
        });

        await Task.WhenAll(uploads.Concat(readers));

        var final = await TestData.ReadJsonAsync<FileListDto>(await client.GetAsync($"/api/files/list?roomCode={code}"));
        Assert.Equal(expected.Count, final.TotalCount);
        foreach (var (fileId, content) in expected)
        {
            var download = await client.GetAsync($"/api/files/download/{fileId}?roomCode={code}");
            Assert.Equal(content, await download.Content.ReadAsByteArrayAsync());
        }
    }
}
