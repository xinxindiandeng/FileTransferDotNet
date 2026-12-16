using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;

namespace FileTransferDotNet.Infrastructure;

/// <summary>
/// 按字节速率限流的 Stream：每次只处理一小块，并按“累计字节 / 速率”补足等待时间。
/// 读写共用同一套节奏，避免上层一次性把大块数据灌给底层。
/// </summary>
internal sealed class ThrottledStream : Stream
{
    private const int MinChunkSize = 16 * 1024;
    private const int MaxChunkSize = 256 * 1024;

    private readonly Stream _inner;
    private readonly long _bytesPerSecond;
    private readonly int _chunkSize;
    private readonly bool _canRead;
    private readonly bool _canWrite;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _servedBytes;

    public ThrottledStream(Stream inner, long bytesPerSecond, bool canRead, bool canWrite)
    {
        _inner = inner;
        _bytesPerSecond = Math.Max(1, bytesPerSecond);
        // 每块约为 1/20 秒的流量，让进度与限速更平滑
        _chunkSize = (int)Math.Clamp(_bytesPerSecond / 20, MinChunkSize, MaxChunkSize);
        _canRead = canRead;
        _canWrite = canWrite;
    }

    public override bool CanRead => _canRead;
    public override bool CanWrite => _canWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer[..Math.Min(buffer.Length, _chunkSize)], cancellationToken);
        await PaceAsync(read, cancellationToken);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, Math.Min(count, _chunkSize));
        PaceSync(read);
        return read;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        for (var offset = 0; offset < buffer.Length; offset += _chunkSize)
        {
            var size = Math.Min(_chunkSize, buffer.Length - offset);
            await _inner.WriteAsync(buffer.Slice(offset, size), cancellationToken);
            await PaceAsync(size, cancellationToken);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            var size = Math.Min(_chunkSize, count);
            _inner.Write(buffer, offset, size);
            PaceSync(size);
            offset += size;
            count -= size;
        }
    }

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private async Task PaceAsync(int bytes, CancellationToken cancellationToken)
    {
        var delay = CalculateDelay(bytes);
        if (delay > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken);
        }
    }

    private void PaceSync(int bytes)
    {
        var delay = CalculateDelay(bytes);
        if (delay > 0)
        {
            Thread.Sleep(TimeSpan.FromMilliseconds(delay));
        }
    }

    private double CalculateDelay(int bytes)
    {
        if (bytes <= 0) return 0;

        _servedBytes += bytes;
        // 已用时间落后于“按速率应花的时间”时，补上差值
        var targetMs = _servedBytes * 1000d / _bytesPerSecond;
        var aheadMs = targetMs - _clock.Elapsed.TotalMilliseconds;
        return aheadMs > 1 ? aheadMs : 0;
    }

    // 底层流由服务器/调用方管理，这里不做释放，避免把连接流提前关掉
    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected override void Dispose(bool disposing) { }

    /// <summary>
    /// 自检：20KB 数据在 100KB/s 下至少需要约 200ms，用于防止限速逻辑退化成空实现。
    /// </summary>
    public static void RunSelfTest()
    {
        const long rate = 100 * 1024;
        var data = new byte[20 * 1024];

        using var source = new MemoryStream(data);
        using var throttled = new ThrottledStream(source, rate, canRead: true, canWrite: false);

        var buffer = new byte[data.Length];
        var clock = Stopwatch.StartNew();
        var total = 0;
        int read;
        while (total < buffer.Length && (read = throttled.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
        }
        clock.Stop();

        if (total != data.Length)
        {
            throw new InvalidOperationException($"ThrottledStream self-test failed: 读取字节数 {total} != {data.Length}");
        }

        if (clock.ElapsedMilliseconds < 150)
        {
            throw new InvalidOperationException($"ThrottledStream self-test failed: 限速未生效，耗时仅 {clock.ElapsedMilliseconds}ms");
        }

        Console.WriteLine("ThrottledStream self-test passed.");
    }
}

/// <summary>
/// 包装响应体 Feature：PhysicalFile 走的是 SendFile，必须在这里接管，
/// 否则 Kestrel 直接 sendfile 会绕过托管层，下载限速不会生效。
/// </summary>
internal sealed class ThrottledResponseBodyFeature : IHttpResponseBodyFeature
{
    private readonly IHttpResponseBodyFeature _inner;
    private readonly ThrottledStream _stream;
    private PipeWriter? _writer;

    public ThrottledResponseBodyFeature(IHttpResponseBodyFeature inner, long bytesPerSecond)
    {
        _inner = inner;
        _stream = new ThrottledStream(inner.Stream, bytesPerSecond, canRead: false, canWrite: true);
    }

    public Stream Stream => _stream;

    public PipeWriter Writer =>
        _writer ??= PipeWriter.Create(_stream, new StreamPipeWriterOptions(leaveOpen: true));

    public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);

    public void DisableBuffering() => _inner.DisableBuffering();

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        file.Seek(offset, SeekOrigin.Begin);

        // 缓冲从内存池借，限速下载是并发最高的路径，不该每次请求都新分配一块
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var remaining = count ?? (file.Length - offset);

        try
        {
            while (remaining > 0)
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
                if (read == 0) break;

                await _stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task CompleteAsync()
    {
        // 先把 PipeWriter 缓冲的数据推完，再结束响应
        if (_writer != null)
        {
            await _writer.FlushAsync();
        }

        await _inner.CompleteAsync();
    }
}
