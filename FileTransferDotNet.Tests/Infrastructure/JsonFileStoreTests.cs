using FileTransferDotNet.Infrastructure;
using Xunit;

namespace FileTransferDotNet.Tests.Infrastructure;

/// <summary>
/// 状态落盘：坏文件不能让服务起不来，写入必须原子（不留半截 JSON 与临时文件）。
/// </summary>
public class JsonFileStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ft-jsonstore-tests", Guid.NewGuid().ToString("N"));

    private string File1 => Path.Combine(_dir, "state.json");

    [Fact]
    public void Write_ThenRead_RoundtripsUnicode()
    {
        var values = new List<string> { "报告.pdf", "a b.txt", "日本語" };
        JsonFileStore.Write(File1, values);

        var loaded = JsonFileStore.Read<List<string>>(File1);
        Assert.Equal(values, loaded);
    }

    [Fact]
    public void Read_MissingFile_ReturnsNull()
    {
        Assert.Null(JsonFileStore.Read<List<string>>(Path.Combine(_dir, "nope.json")));
    }

    [Fact]
    public void Read_CorruptJson_ReturnsNull()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "{ broken");
        Assert.Null(JsonFileStore.Read<List<string>>(File1));
    }

    [Fact]
    public void Write_IsAtomic_LeavesNoTempFiles()
    {
        for (var i = 0; i < 200; i++)
        {
            JsonFileStore.Write(File1, new List<int> { i });
        }

        Assert.Equal(new List<int> { 199 }, JsonFileStore.Read<List<int>>(File1));
        // 临时文件必须已被 Move 消耗，否则目录会一直长
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void WriteText_CreatesMissingDirectory()
    {
        var path = Path.Combine(_dir, "deep", "nested", "log.txt");
        JsonFileStore.WriteText(path, "a\tb\n");

        Assert.Equal("a\tb\n", File.ReadAllText(path));
    }

    [Fact]
    public void WriteText_Failure_LeavesNoTempFile()
    {
        // 目标路径被目录占用，Move 必然失败；失败分支必须把 .tmp 清掉，否则状态目录会一直长
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(File1);

        Assert.ThrowsAny<Exception>(() => JsonFileStore.WriteText(File1, "x"));

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Delete_MissingFile_DoesNotThrow()
    {
        JsonFileStore.Delete(Path.Combine(_dir, "never-existed.json"));
        Assert.False(File.Exists(Path.Combine(_dir, "never-existed.json")));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }
        catch (IOException)
        {
        }
    }
}
