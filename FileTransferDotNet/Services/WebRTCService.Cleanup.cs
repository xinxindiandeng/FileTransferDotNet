using FileTransferDotNet.Models;
using FileTransferDotNet.Infrastructure;
using System.Text.Json;

namespace FileTransferDotNet.Services;

public partial class WebRTCService
{
    /// <summary>
    /// 通知房间关闭
    /// </summary>
    private async Task NotifyRoomClosedAsync(WebRTCRoom room)
    {
        var roomClosedMsg = new WebRTCMessage
        {
            Type = "room-closed",
            From = "system",
            Payload = JsonSerializer.SerializeToElement(new
            {
                message = "房间已关闭或过期",
                code = room.Code
            })
        };

        // SignalR 通知将在 Hub 中处理
        _logger.LogInformation("房间关闭通知将在 SignalR Hub 中处理: {Code}", room.Code);
    }

    /// <summary>
    /// 通知房间内其他客户端有人断开连接
    /// </summary>
    public async Task NotifyRoomDisconnectionAsync(string roomCode, string disconnectedClientId, string disconnectedRole)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
        {
            return;
        }

        var disconnectionMsg = new WebRTCMessage
        {
            Type = "disconnection",
            From = disconnectedClientId,
            Payload = JsonSerializer.SerializeToElement(new
            {
                role = disconnectedRole,
                message = "对方已停止传输"
            })
        };

        // SignalR 通知将在 Hub 中处理
        _logger.LogInformation("断开连接通知将在 SignalR Hub 中处理: Room={RoomCode}, Client={ClientId}", roomCode, disconnectedClientId);
    }

    /// <summary>
    /// 生成6位取件码
    /// </summary>
    private string GeneratePickupCode()
    {
        // 只使用大写字母和数字，排除容易混淆的字符：数字0和字母O
        const string chars = "123456789ABCDEFGHIJKLMNPQRSTUVWXYZ";
        return new string(Enumerable.Repeat(chars, 6)
            .Select(s => s[Random.Shared.Next(s.Length)]).ToArray());
    }

    /// <summary>
    /// 删除房间关联的文件
    /// </summary>
    private void DeleteRoomFiles(string roomCode)
    {
        // 删除目录是破坏性操作，先确认取件码干净，避免把上级目录删掉。
        if (!SafePath.IsValidCode(roomCode))
        {
            _logger.LogWarning("跳过非法取件码的目录清理: {Code}", roomCode);
            return;
        }

        try
        {
            var uploadsDir = _fileUploadConfig.GetUploadsDirectoryPath();
            var roomDir = Path.Combine(uploadsDir, roomCode);
            
            if (Directory.Exists(roomDir))
            {
                Directory.Delete(roomDir, true);
                _logger.LogInformation("已删除房间文件目录: {RoomDir}", roomDir);
            }
            
            // 清理临时目录
            var tempDir = _fileUploadConfig.GetTempDirectoryPath();
            var roomTempDir = Path.Combine(tempDir, "chunks", roomCode);
            if (Directory.Exists(roomTempDir))
            {
                Directory.Delete(roomTempDir, true);
                _logger.LogInformation("已删除房间临时目录: {RoomTempDir}", roomTempDir);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清理房间文件失败: {Code}", roomCode);
        }
    }

    /// <summary>
    /// 定期清理过期房间
    /// </summary>
    private void CleanupExpiredRooms(object? state)
    {
        // Timer 回调里的未捕获异常会直接终止进程，这里整体兜底。
        try
        {
            CleanupExpiredRoomsCore();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清理过期房间时发生异常");
        }
    }

    private void CleanupExpiredRoomsCore()
    {
        var now = DateTime.Now;
        var roomsToRemove = new List<string>();
        
        foreach (var kvp in _rooms)
        {
            var room = kvp.Value;
            var shouldRemove = false;
            var reason = "";
            
            // 检查房间是否已过期
            if (now > room.ExpiresAt)
            {
                shouldRemove = true;
                reason = "已过期";
            }
            // 只清理"曾经有客户端、现在都断开"的房间；
            // 纯 HTTP 文件房间没有任何 WebRTC 客户端，必须保留到过期时间，否则会误删文件。
            else if (room.HasHadClients && room.Sender == null && room.Receiver == null)
            {
                var roomAge = now - room.CreatedAt;
                if (roomAge.TotalMinutes > _emptyRoomCleanupMinutes) // 使用配置的空房间清理时间
                {
                    shouldRemove = true;
                    reason = "空房间超时";
                }
            }
            
            if (shouldRemove)
            {
                roomsToRemove.Add(kvp.Key);
                _logger.LogInformation("准备清理WebRTC房间: {Code}, 原因: {Reason}, 创建时间: {CreatedAt}, 过期时间: {ExpiresAt}", 
                    kvp.Key, reason, room.CreatedAt, room.ExpiresAt);
            }
        }

        // 批量移除过期房间
        foreach (var roomCode in roomsToRemove)
        {
            if (_rooms.TryRemove(roomCode, out var removedRoom))
            {
                _logger.LogInformation("已清理WebRTC房间: {Code}", roomCode);
                
                // 清理房间关联的物理文件
                DeleteRoomFiles(roomCode);

                // 通知房间内的客户端房间已关闭
                _ = Task.Run(async () => await NotifyRoomClosedAsync(removedRoom));
            }
        }
        
        if (roomsToRemove.Count > 0)
        {
            _logger.LogInformation("清理完成，移除了 {Count} 个房间", roomsToRemove.Count);
        }
    }

    /// <summary>
    /// 通知对方已加入
    /// </summary>
    private async Task NotifyPeerJoinedAsync(ClientInfo client, string joinedRole)
    {
        if (client.ConnectionId == null) return;

        var peerJoinedMsg = new WebRTCMessage
        {
            Type = "peer-joined",
            From = client.Id,
            Payload = JsonSerializer.SerializeToElement(new { role = joinedRole })
        };

        // SignalR 通知将在 Hub 中处理
        _logger.LogInformation("准备通知对方已加入: ClientId={ClientId}, Role={Role}", client.Id, joinedRole);
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        _cleanupTimer?.Dispose();
    }
}
