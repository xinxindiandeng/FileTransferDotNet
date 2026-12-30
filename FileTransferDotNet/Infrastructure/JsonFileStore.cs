using System.Text.Json;

namespace FileTransferDotNet.Infrastructure;

/// <summary>
/// 极小的状态落盘工具：一份状态一个 JSON 文件，先写临时文件再原子替换，
/// 进程被杀也不会留下半截 JSON。
/// 只用于几十 KB 级别的索引/小对象，大文件仍走原有上传目录。
/// </summary>
public static class JsonFileStore
{
    /// <summary>
    /// 状态根目录（默认跟随程序目录，与 uploads/temp 同级）。
    /// </summary>
    public static string StateRoot { get; } = Path.Combine(AppContext.BaseDirectory, "state");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>
    /// 读取状态文件；文件不存在或内容损坏时返回 null（坏文件不该让服务起不来）。
    /// </summary>
    public static T? Read<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 原子写入状态文件（同步 IO：写入量都是几十 KB，异步只会增加复杂度）。
    /// </summary>
    public static void Write<T>(string path, T value)
    {
        WriteText(path, JsonSerializer.Serialize(value, Options));
    }

    /// <summary>
    /// 原子写入原始文本（追加日志压缩重写时用）。
    /// </summary>
    public static void WriteText(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // 写盘或改名失败时临时文件必须清掉，否则状态目录会攒下一堆 .tmp 垃圾
            Delete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// 删除状态文件，文件被占用时忽略（下次清理还会再试）。
    /// </summary>
    public static void Delete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// 自检：写入后可读回、坏 JSON 返回 null、删除后读不到。
    /// 运行：dotnet run -- --self-test
    /// </summary>
    public static void RunSelfTest()
    {
        var path = Path.Combine(Path.GetTempPath(), "ft-jsonstore", $"{Guid.NewGuid():N}.json");
        try
        {
            Write(path, new List<int> { 1, 2, 3 });
            var loaded = Read<List<int>>(path);
            if (loaded is not { Count: 3 } || loaded[2] != 3)
            {
                throw new InvalidOperationException("JsonFileStore self-test failed: 写入后无法读回");
            }

            File.WriteAllText(path, "{broken");
            if (Read<List<int>>(path) is not null)
            {
                throw new InvalidOperationException("JsonFileStore self-test failed: 坏 JSON 应返回 null");
            }

            Write(path, new List<int> { 9 });
            Delete(path);
            if (File.Exists(path))
            {
                throw new InvalidOperationException("JsonFileStore self-test failed: 删除后文件仍存在");
            }
        }
        finally
        {
            Delete(path);
        }

        Console.WriteLine("JsonFileStore self-test passed.");
    }
}
