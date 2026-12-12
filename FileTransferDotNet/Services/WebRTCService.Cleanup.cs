using FileTransferDotNet.Models;
using FileTransferDotNet.Infrastructure;

namespace FileTransferDotNet.Services;

public partial class WebRTCService
{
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
            if (_rooms.TryRemove(roomCode, out _))
            {
                _logger.LogInformation("已清理WebRTC房间: {Code}", roomCode);
                
                // 清理房间关联的物理文件
                DeleteRoomFiles(roomCode);
            }
        }
        
        if (roomsToRemove.Count > 0)
        {
            _logger.LogInformation("清理完成，移除了 {Count} 个房间", roomsToRemove.Count);
        }
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        _cleanupTimer?.Dispose();
    }
}
