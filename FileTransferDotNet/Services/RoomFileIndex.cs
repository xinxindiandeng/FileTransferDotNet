using System.Collections.Concurrent;
using FileTransferDotNet.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileTransferDotNet.Services;

/// <summary>
/// 房间内文件 -> 相对目录 的映射，用于目录上传后在接收端还原目录结构。
/// 每个房间一个追加日志（state/files/{取件码}.log，一行一条 `文件名\t目录`）：
/// Set/Remove 只追加一行，是 O(1) 写；加载时顺序回放成字典。
/// 只写文件名/目录时一行约 30~80 字节，万级文件约 0.5MB、回放几十毫秒；
/// 行数超过存活条目数倍时自动压缩重写成当前快照。
/// 内存里每个已加载房间只留"文件名 -> 目录"两个字符串（万级约 1MB）；
/// 房间销毁时由 WebRTCService 调 RemoveRoom 释放。
/// </summary>
public class RoomFileIndex
{
    /// <summary>
    /// 压缩阈值：行数超过该值且存活条目不足四分之一时才重写，避免频繁整份写。
    /// </summary>
    private const int CompactMinLines = 4096;

    private sealed class RoomState
    {
        public ConcurrentDictionary<string, string> Map { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>追加/压缩互斥；删除条目在删除后追加墓碑行，顺序不能乱。</summary>
        public object Sync { get; } = new();

        public int Lines;
    }

    private readonly ILogger<RoomFileIndex> _logger;
    private readonly ConcurrentDictionary<string, RoomState> _rooms = new(StringComparer.OrdinalIgnoreCase);

    // GetOrAdd 传方法组每次调用都会新建一个委托；Get 是列表/下载的热路径，缓存成静态字段后零分配
    private static readonly Func<string, RoomState> LoadRoomFactory = LoadRoom;

    public RoomFileIndex(ILogger<RoomFileIndex> logger)
    {
        _logger = logger;
    }

    public void Set(string roomCode, string storedFileName, string relativeDirectory)
    {
        if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(storedFileName))
        {
            return;
        }

        var room = Room(roomCode);
        room.Map[storedFileName] = relativeDirectory;
        Append(roomCode, room, storedFileName, relativeDirectory);
    }

    public string? Get(string roomCode, string storedFileName)
    {
        return Room(roomCode).Map.TryGetValue(storedFileName, out var dir) ? dir : null;
    }

    public void Remove(string roomCode, string storedFileName)
    {
        if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(storedFileName))
        {
            return;
        }

        var room = Room(roomCode);
        if (room.Map.TryRemove(storedFileName, out _))
        {
            // 只有文件名、没有制表符的行表示删除墓碑
            Append(roomCode, room, storedFileName, null);
        }
    }

    /// <summary>
    /// 房间销毁时释放内存映射并删除日志文件。
    /// </summary>
    public void RemoveRoom(string roomCode)
    {
        _rooms.TryRemove(roomCode, out _);
        if (SafePath.IsValidCode(roomCode))
        {
            JsonFileStore.Delete(LogPath(roomCode));
        }
    }

    /// <summary>
    /// 取（必要时从磁盘回放）某房间的映射表。
    /// </summary>
    private RoomState Room(string roomCode)
    {
        return _rooms.GetOrAdd(roomCode, LoadRoomFactory);
    }

    private static string LogPath(string roomCode) =>
        Path.Combine(JsonFileStore.StateRoot, "files", $"{roomCode}.log");

    private static RoomState LoadRoom(string roomCode)
    {
        var state = new RoomState();
        if (!SafePath.IsValidCode(roomCode) || !File.Exists(LogPath(roomCode)))
        {
            return state;
        }

        try
        {
            // 流式读，万级行也只占一次缓冲区的内存
            foreach (var line in File.ReadLines(LogPath(roomCode)))
            {
                if (line.Length == 0)
                {
                    continue;
                }

                var tab = line.IndexOf('\t');
                var name = tab < 0 ? line : line[..tab];
                if (!SafePath.IsValidFileName(name))
                {
                    continue;
                }

                state.Lines++;
                if (tab < 0)
                {
                    state.Map.TryRemove(name, out _);
                }
                else
                {
                    state.Map[name] = line[(tab + 1)..];
                }
            }
        }
        catch (IOException)
        {
            // 读不出来就按空索引处理：只是目录标签退化，文件本身不受影响
        }

        return state;
    }

    private void Append(string roomCode, RoomState room, string storedFileName, string? relativeDirectory)
    {
        lock (room.Sync)
        {
            try
            {
                var path = LogPath(roomCode);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // 目录里的控制字符会破坏行格式，上游已清洗过，这里再兜一层
                var dir = (relativeDirectory ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                // 条目一律带制表符（根目录时目录为空串），不带制表符的行才是删除墓碑
                var line = relativeDirectory is null ? storedFileName : $"{storedFileName}\t{dir}";
                File.AppendAllText(path, line + Environment.NewLine);
                room.Lines++;

                if (ShouldCompact(room.Lines, room.Map.Count))
                {
                    Compact(roomCode, room);
                }
            }
            catch (Exception ex)
            {
                // 索引是目录标签，写失败只影响"还原目录结构"，不影响文件传输
                _logger.LogWarning(ex, "追加房间文件索引失败: {RoomCode}", roomCode);
            }
        }
    }

    /// <summary>
    /// 行数过多且绝大多数是墓碑/旧值时重写；抽取成静态方法便于自检。
    /// </summary>
    private static bool ShouldCompact(int lines, int liveCount) =>
        lines >= CompactMinLines && lines > liveCount * 4;

    private void Compact(string roomCode, RoomState room)
    {
        var content = string.Concat(room.Map.Select(kv => $"{kv.Key}\t{kv.Value}{Environment.NewLine}"));
        JsonFileStore.WriteText(LogPath(roomCode), content);
        room.Lines = room.Map.Count;
    }

    /// <summary>
    /// 自检：写入后另起实例仍能读到（说明真的落盘），删除墓碑生效，压缩阈值判定正确。
    /// 运行：dotnet run -- --self-test
    /// </summary>
    public static void RunSelfTest()
    {
        const string code = "SELFT1";
        try
        {
            var writer = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
            writer.Set(code, "a.txt", "dir/sub");
            writer.Set(code, "b.txt", "");

            var reader = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
            if (reader.Get(code, "a.txt") != "dir/sub" || reader.Get(code, "b.txt") != string.Empty)
            {
                throw new InvalidOperationException("RoomFileIndex self-test failed: 落盘后读不回目录标签");
            }

            reader.Remove(code, "a.txt");
            var reread = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
            if (reread.Get(code, "a.txt") is not null || reread.Get(code, "b.txt") != string.Empty)
            {
                throw new InvalidOperationException("RoomFileIndex self-test failed: 删除墓碑未生效");
            }

            if (ShouldCompact(100, 90) || !ShouldCompact(CompactMinLines, 10) || !ShouldCompact(10_000, 100))
            {
                throw new InvalidOperationException("RoomFileIndex self-test failed: 压缩阈值判定错误");
            }

            // 同一文件重复写 5000 次：行数必须被压缩住，且压缩后仍是最后一次的值
            const string compactCode = "SELFT2";
            try
            {
                var index = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
                for (var i = 0; i < 5000; i++)
                {
                    index.Set(compactCode, "same.bin", $"d{i}");
                }

                if (File.ReadAllLines(LogPath(compactCode)).Length >= CompactMinLines)
                {
                    throw new InvalidOperationException("RoomFileIndex self-test failed: 压缩未触发，日志无限增长");
                }

                var afterCompact = new RoomFileIndex(NullLogger<RoomFileIndex>.Instance);
                if (afterCompact.Get(compactCode, "same.bin") != "d4999")
                {
                    throw new InvalidOperationException("RoomFileIndex self-test failed: 压缩后读到旧值");
                }
            }
            finally
            {
                new RoomFileIndex(NullLogger<RoomFileIndex>.Instance).RemoveRoom(compactCode);
            }
        }
        finally
        {
            new RoomFileIndex(NullLogger<RoomFileIndex>.Instance).RemoveRoom(code);
        }

        Console.WriteLine("RoomFileIndex self-test passed.");
    }
}
