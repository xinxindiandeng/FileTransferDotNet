using System.Collections.Concurrent;

namespace FileTransferDotNet.Services;

/// <summary>
/// 房间内文件 -> 相对目录 的映射，用于目录上传后在接收端还原目录结构。
/// ponytail: 只存内存，进程重启后目录标签会丢失（文件本身仍在，退化为平铺列表）；
/// 需要跨重启保留时，改成每个房间写一个 .files.json 旁路文件即可。
/// </summary>
public class RoomFileIndex
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _rooms =
        new(StringComparer.OrdinalIgnoreCase);

    public void Set(string roomCode, string storedFileName, string relativeDirectory)
    {
        var room = _rooms.GetOrAdd(
            roomCode,
            _ => new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        room[storedFileName] = relativeDirectory;
    }

    public string? Get(string roomCode, string storedFileName)
    {
        return _rooms.TryGetValue(roomCode, out var room) && room.TryGetValue(storedFileName, out var dir)
            ? dir
            : null;
    }

    public void Remove(string roomCode, string storedFileName)
    {
        if (_rooms.TryGetValue(roomCode, out var room))
        {
            room.TryRemove(storedFileName, out _);
        }
    }
}
