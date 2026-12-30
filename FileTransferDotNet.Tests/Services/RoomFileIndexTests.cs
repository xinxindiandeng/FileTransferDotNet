using System.Diagnostics;
using FileTransferDotNet.Infrastructure;
using FileTransferDotNet.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FileTransferDotNet.Tests.Services;

/// <summary>
/// 房间目录索引：追加日志 + 重启回放 + 删除墓碑 + 自动压缩。
/// </summary>
public class RoomFileIndexTests
{
    private static RoomFileIndex NewIndex() => new(NullLogger<RoomFileIndex>.Instance);

    private static string LogPath(string code) =>
        Path.Combine(JsonFileStore.StateRoot, "files", $"{code}.log");

    private static void Cleanup(params string[] codes)
    {
        foreach (var code in codes)
        {
            NewIndex().RemoveRoom(code);
        }
    }

    [Fact]
    public void Set_ThenGet_ReturnsRelativeDirectory()
    {
        var code = TestData.NewCode();
        try
        {
            var index = NewIndex();
            index.Set(code, "a.bin", "photos/2024");
            index.Set(code, "root.bin", string.Empty);

            Assert.Equal("photos/2024", index.Get(code, "a.bin"));
            Assert.Equal(string.Empty, index.Get(code, "root.bin"));
        }
        finally
        {
            Cleanup(code);
        }
    }

    [Fact]
    public void NewInstance_ReplaysLog()
    {
        var code = TestData.NewCode();
        try
        {
            NewIndex().Set(code, "a.bin", "dir/sub");
            NewIndex().Set(code, "b.bin", "dir");

            var reloaded = NewIndex();
            Assert.Equal("dir/sub", reloaded.Get(code, "a.bin"));
            Assert.Equal("dir", reloaded.Get(code, "b.bin"));
        }
        finally
        {
            Cleanup(code);
        }
    }

    [Fact]
    public void Remove_WritesTombstone_VisibleAfterReload()
    {
        var code = TestData.NewCode();
        try
        {
            var index = NewIndex();
            index.Set(code, "a.bin", "dir");
            index.Set(code, "b.bin", "dir");

            index.Remove(code, "a.bin");

            Assert.Null(index.Get(code, "a.bin"));
            Assert.Equal("dir", index.Get(code, "b.bin"));

            var reloaded = NewIndex();
            Assert.Null(reloaded.Get(code, "a.bin"));
            Assert.Equal("dir", reloaded.Get(code, "b.bin"));
        }
        finally
        {
            Cleanup(code);
        }
    }

    [Fact]
    public void InvalidCodeOrFileName_IsIgnoredWithoutWriting()
    {
        var code = TestData.NewCode();
        try
        {
            var index = NewIndex();
            index.Set("..", "a.bin", "dir");
            index.Set(code, "../b.bin", "dir");
            index.Remove(code, "a/../b.bin");

            Assert.Null(index.Get(code, "../b.bin"));
            Assert.False(File.Exists(LogPath(code)), "非法输入不该创建索引文件");
        }
        finally
        {
            Cleanup(code);
        }
    }

    [Fact]
    public void Lookup_IsCaseInsensitive()
    {
        var code = TestData.NewCode();
        try
        {
            var index = NewIndex();
            index.Set(code, "Photo.JPG", "pics");

            Assert.Equal("pics", index.Get(code, "photo.jpg"));
        }
        finally
        {
            Cleanup(code);
        }
    }

    [Fact]
    public void RemoveRoom_DeletesLogAndForgetsEntries()
    {
        var code = TestData.NewCode();
        var index = NewIndex();
        index.Set(code, "a.bin", "dir");

        index.RemoveRoom(code);

        Assert.False(File.Exists(LogPath(code)));
        Assert.Null(index.Get(code, "a.bin"));
    }

    [Fact]
    public void RepeatedUpdates_AreCompacted_AndKeepLatestValue()
    {
        var code = TestData.NewCode();
        try
        {
            var index = NewIndex();
            for (var i = 0; i < 5000; i++)
            {
                index.Set(code, "same.bin", $"d{i}");
            }

            var lines = File.ReadAllLines(LogPath(code)).Length;
            Assert.True(lines < 4096, $"索引日志未压缩，行数 {lines}");

            var reloaded = NewIndex();
            Assert.Equal("d4999", reloaded.Get(code, "same.bin"));
        }
        finally
        {
            Cleanup(code);
        }
    }

    [Fact]
    public void TenThousandEntries_ColdReload_IsFast()
    {
        var code = TestData.NewCode();
        try
        {
            var index = NewIndex();
            for (var i = 0; i < 10_000; i++)
            {
                index.Set(code, $"f{i:D5}.bin", $"dir/{i % 50}");
            }

            var clock = Stopwatch.StartNew();
            var reloaded = NewIndex();
            var hits = Enumerable.Range(0, 10_000).Count(i => reloaded.Get(code, $"f{i:D5}.bin") == $"dir/{i % 50}");
            clock.Stop();

            Assert.Equal(10_000, hits);
            Assert.True(clock.ElapsedMilliseconds < 5000, $"万级冷回放耗时 {clock.ElapsedMilliseconds}ms");
        }
        finally
        {
            Cleanup(code);
        }
    }
}
