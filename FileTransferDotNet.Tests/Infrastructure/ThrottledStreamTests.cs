using System.Diagnostics;
using FileTransferDotNet.Infrastructure;
using Xunit;

namespace FileTransferDotNet.Tests.Infrastructure;

/// <summary>
/// 带宽限速流：节奏（线程调度）、分块上限、取消响应、并发互不阻塞、不越界释放底层流。
/// </summary>
public class ThrottledStreamTests
{
    private const int Rate = 100 * 1024;

    [Fact]
    public void SyncRead_IsPaced()
    {
        using var throttled = new ThrottledStream(new MemoryStream(TestData.Bytes(20 * 1024)), Rate, canRead: true, canWrite: false);
        var buffer = new byte[20 * 1024];

        var clock = Stopwatch.StartNew();
        var total = 0;
        int read;
        while (total < buffer.Length && (read = throttled.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
        }
        clock.Stop();

        Assert.Equal(buffer.Length, total);
        // 20KB / 100KB/s ≈ 200ms；下限防止限速退化成空实现，上限防止误伤成秒级阻塞
        Assert.True(clock.ElapsedMilliseconds >= 150, $"限速未生效，仅耗时 {clock.ElapsedMilliseconds}ms");
        Assert.True(clock.ElapsedMilliseconds < 3000, $"限速过度，耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task AsyncRead_IsPaced()
    {
        await using var throttled = new ThrottledStream(new MemoryStream(TestData.Bytes(20 * 1024)), Rate, canRead: true, canWrite: false);
        var buffer = new byte[20 * 1024];

        var clock = Stopwatch.StartNew();
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await throttled.ReadAsync(buffer.AsMemory(total, buffer.Length - total))) > 0)
        {
            total += read;
        }
        clock.Stop();

        Assert.Equal(buffer.Length, total);
        Assert.True(clock.ElapsedMilliseconds >= 150, $"异步限速未生效，仅耗时 {clock.ElapsedMilliseconds}ms");
        Assert.True(clock.ElapsedMilliseconds < 3000, $"异步限速过度，耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void Read_ReturnsAtMostChunkSize()
    {
        using var throttled = new ThrottledStream(new MemoryStream(TestData.Bytes(1024 * 1024)), Rate, canRead: true, canWrite: false);
        var buffer = new byte[1024 * 1024];

        var read = throttled.Read(buffer, 0, buffer.Length);

        // 每块约 rate/20（不足下限时取 16KB），绝不能一次把 1MB 灌给上层
        Assert.True(read > 0 && read <= 16 * 1024, $"单次读取 {read} 字节，未按块切分");
    }

    [Fact]
    public void SyncWrite_SplitsAndPaces()
    {
        var inner = new MemoryStream();
        using var throttled = new ThrottledStream(inner, 200 * 1024, canRead: false, canWrite: true);
        var payload = TestData.Bytes(40 * 1024);

        var clock = Stopwatch.StartNew();
        throttled.Write(payload, 0, payload.Length);
        clock.Stop();

        Assert.Equal(payload, inner.ToArray());
        Assert.True(clock.ElapsedMilliseconds >= 150, $"写入限速未生效，仅耗时 {clock.ElapsedMilliseconds}ms");
        Assert.True(clock.ElapsedMilliseconds < 3000, $"写入限速过度，耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task AsyncWrite_PacesAllBytes()
    {
        var inner = new MemoryStream();
        await using var throttled = new ThrottledStream(inner, 200 * 1024, canRead: false, canWrite: true);
        var payload = TestData.Bytes(40 * 1024);

        var clock = Stopwatch.StartNew();
        await throttled.WriteAsync(payload);
        clock.Stop();

        Assert.Equal(payload, inner.ToArray());
        Assert.True(clock.ElapsedMilliseconds >= 150, $"异步写入限速未生效，仅耗时 {clock.ElapsedMilliseconds}ms");
        Assert.True(clock.ElapsedMilliseconds < 3000, $"异步写入限速过度，耗时 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task CancelledPacing_StopsPromptly()
    {
        await using var throttled = new ThrottledStream(new MemoryStream(TestData.Bytes(64 * 1024)), 1024, canRead: true, canWrite: false);
        var buffer = new byte[16 * 1024];
        using var cts = new CancellationTokenSource(100);

        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => throttled.ReadAsync(buffer.AsMemory(), cts.Token).AsTask());
        clock.Stop();

        // 1KB/s 下第二块要等十几秒；能在这里返回说明取消被及时响应，不会拖住连接
        Assert.True(clock.ElapsedMilliseconds < 2000, $"取消后仍等待了 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void SeekAndLength_AreNotSupported()
    {
        using var throttled = new ThrottledStream(new MemoryStream(1024), Rate, canRead: true, canWrite: false);

        Assert.False(throttled.CanSeek);
        Assert.Throws<NotSupportedException>(() => throttled.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => throttled.Position = 0);
        Assert.Throws<NotSupportedException>(() => _ = throttled.Length);
    }

    [Fact]
    public void Dispose_LeavesInnerStreamOpen()
    {
        var inner = new MemoryStream(new byte[1024]);
        using (var throttled = new ThrottledStream(inner, Rate, canRead: true, canWrite: false))
        {
            throttled.Read(new byte[1024], 0, 1024);
        }

        // 底层是连接流，被限速流提前关掉会直接切断响应
        Assert.True(inner.CanRead);
    }

    [Fact]
    public async Task ConcurrentAsyncReads_DoNotSerialize()
    {
        // 8 条 100KB 流，各自 100KB/s：若 Task.Delay 被同步阻塞，总耗时会累加到 8 秒
        var clock = Stopwatch.StartNew();
        var jobs = Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var throttled = new ThrottledStream(new MemoryStream(TestData.Bytes(100 * 1024)), Rate, canRead: true, canWrite: false);
            var buffer = new byte[100 * 1024];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await throttled.ReadAsync(buffer.AsMemory(total, buffer.Length - total))) > 0)
            {
                total += read;
            }

            Assert.Equal(buffer.Length, total);
        });

        await Task.WhenAll(jobs);
        clock.Stop();

        Assert.True(clock.ElapsedMilliseconds < 3000, $"8 条并发限速流耗时 {clock.ElapsedMilliseconds}ms，疑似线程被阻塞");
    }
}
