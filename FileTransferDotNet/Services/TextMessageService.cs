using FileTransferDotNet.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace FileTransferDotNet.Services;

/// <summary>
/// 文本消息服务实现
/// </summary>
public class TextMessageService : ITextMessageService, IDisposable
{
    private readonly ConcurrentDictionary<string, TextRoom> _rooms = new();
    private readonly ConcurrentDictionary<string, List<TextMessage>> _messages = new();
    private readonly ILogger<TextMessageService> _logger;
    private readonly Timer _cleanupTimer;
    private readonly int _roomExpirationHours;
    private readonly int _messageRetentionHours;

    public TextMessageService(ILogger<TextMessageService> logger, IConfiguration configuration)
    {
        _logger = logger;
        
        // 从配置中读取设置
        _roomExpirationHours = configuration.GetValue<int>("TextRoomSettings:RoomExpirationHours", 24);
        _messageRetentionHours = configuration.GetValue<int>("TextRoomSettings:MessageRetentionHours", 24);
        
        _logger.LogInformation("文本消息房间配置已加载 - 房间过期时间: {ExpirationHours}小时, 消息保留时间: {RetentionHours}小时", 
            _roomExpirationHours, _messageRetentionHours);
        
        // 启动清理定时器，每30分钟清理一次过期房间和消息
        _cleanupTimer = new Timer(CleanupExpiredRooms, null, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
    }

    /// <summary>
    /// 创建新的文本消息房间
    /// </summary>
    public async Task<string> CreateTextRoomAsync(TimeSpan? expiration = null)
    {
        string code;

        // 生成唯一房间码，确保不重复
        do
        {
            code = GenerateRoomCode();
        }
        while (_rooms.ContainsKey(code));

        var room = new TextRoom
        {
            Code = code,
            CreatedAt = DateTime.Now,
            ExpiresAt = DateTime.Now.Add(expiration ?? TimeSpan.FromHours(_roomExpirationHours)),
            SenderOnline = false,
            ReceiverOnline = false
        };
        
        _rooms.TryAdd(code, room);
        _messages.TryAdd(code, new List<TextMessage>());

        _logger.LogInformation("创建文本消息房间: {Code}, 过期时间: {ExpiresAt}", code, room.ExpiresAt);
        
        return code;
    }

    /// <summary>
    /// 验证房间是否存在且有效
    /// </summary>
    public bool IsRoomValid(string code)
    {
        if (!_rooms.TryGetValue(code, out var room))
        {
            _logger.LogInformation("文本消息房间不存在: {Code}", code);
            return false;
        }

        // 检查房间是否已过期
        var isValid = DateTime.Now <= room.ExpiresAt;
        if (!isValid)
        {
            _logger.LogInformation("文本消息房间已过期: {Code}, 过期时间: {ExpiresAt}", code, room.ExpiresAt);
            // 立即移除过期房间
            _rooms.TryRemove(code, out _);
            _messages.TryRemove(code, out _);
        }
        
        return isValid;
    }

    /// <summary>
    /// 获取房间状态
    /// </summary>
    public async Task<TextRoomStatus> GetRoomStatusAsync(string code)
    {
        if (!_rooms.TryGetValue(code, out var room))
        {
            return new TextRoomStatus
            {
                Success = false,
                Exists = false,
                Message = "房间不存在或已过期"
            };
        }

        return new TextRoomStatus
        {
            Success = true,
            Exists = true,
            Code = code,
            SenderOnline = room.SenderOnline,
            ReceiverOnline = room.ReceiverOnline,
            CreatedAt = room.CreatedAt,
            ExpiresAt = room.ExpiresAt,
            IsValid = DateTime.Now <= room.ExpiresAt
        };
    }

    /// <summary>
    /// 保存文本消息
    /// </summary>
    public Task SaveMessageAsync(TextMessage message)
    {
        // 文本房间与文件房间共用同一取件码空间，但本服务原先只认自己创建的房间，
        // 导致 Hub 发来的消息永远保存失败、离线消息也永远为空。这里按需补建房间。
        EnsureRoom(message.RoomCode);

        var roomMessages = _messages.GetOrAdd(message.RoomCode, _ => new List<TextMessage>());
        lock (roomMessages)
        {
            roomMessages.Add(message);

            // 纯内存存储，限制单房间消息条数，避免长时间同步把内存撑爆。
            const int maxMessagesPerRoom = 200;
            if (roomMessages.Count > maxMessagesPerRoom)
            {
                roomMessages.RemoveRange(0, roomMessages.Count - maxMessagesPerRoom);
            }
        }

        _logger.LogInformation("保存文本消息: 房间={RoomCode}, 消息ID={MessageId}", message.RoomCode, message.Id);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 获取离线消息
    /// </summary>
    public Task<List<TextMessage>> GetOfflineMessagesAsync(string roomCode)
    {
        if (!_messages.TryGetValue(roomCode, out var roomMessages))
        {
            return Task.FromResult(new List<TextMessage>());
        }

        // 返回所有离线消息（IsOnline为false的消息）；复制时加锁，避免与写入并发。
        lock (roomMessages)
        {
            return Task.FromResult(roomMessages.Where(m => !m.IsOnline).ToList());
        }
    }

    /// <summary>
    /// 更新房间在线状态
    /// </summary>
    public Task UpdateRoomOnlineStatusAsync(string roomCode, string? role, string connectionId, bool isOnline)
    {
        var room = EnsureRoom(roomCode);

        // 房间状态会被多个 SignalR 连接并发修改，统一加锁。
        lock (room)
        {
            if (role == "sender")
            {
                room.SenderOnline = isOnline;
                room.SenderConnectionId = isOnline ? connectionId : null;
            }
            else if (role == "receiver")
            {
                room.ReceiverOnline = isOnline;
                room.ReceiverConnectionId = isOnline ? connectionId : null;
            }
            else if (room.SenderConnectionId == connectionId)
            {
                // 如果没有指定角色，按连接 ID 自动判断
                room.SenderOnline = isOnline;
            }
            else if (room.ReceiverConnectionId == connectionId)
            {
                room.ReceiverOnline = isOnline;
            }
        }

        _logger.LogInformation("更新文本房间在线状态: 房间={RoomCode}, 角色={Role}, 在线={IsOnline}", roomCode, role, isOnline);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 查找客户端所在的房间
    /// </summary>
    public Task<List<string>> FindClientRoomsAsync(string connectionId)
    {
        var rooms = new List<string>();
        
        foreach (var kvp in _rooms)
        {
            var room = kvp.Value;
            lock (room)
            {
                if ((room.SenderConnectionId == connectionId) || (room.ReceiverConnectionId == connectionId))
                {
                    rooms.Add(kvp.Key);
                }
            }
        }

        return Task.FromResult(rooms);
    }

    /// <summary>
    /// 获取房间过期时间
    /// </summary>
    public async Task<DateTime?> GetRoomExpirationAsync(string code)
    {
        if (!_rooms.TryGetValue(code, out var room))
        {
            return null;
        }

        return room.ExpiresAt;
    }

    /// <summary>
    /// 清理过期的房间和消息
    /// </summary>
    public async Task CleanupExpiredRoomsAsync()
    {
        var now = DateTime.Now;
        var roomsToRemove = new List<string>();
        
        foreach (var kvp in _rooms)
        {
            var room = kvp.Value;
            
            // 检查房间是否已过期
            if (now > room.ExpiresAt)
            {
                roomsToRemove.Add(kvp.Key);
                _logger.LogInformation("准备清理过期文本消息房间: {Code}, 过期时间: {ExpiresAt}", kvp.Key, room.ExpiresAt);
            }
        }

        // 批量移除过期房间和消息
        foreach (var roomCode in roomsToRemove)
        {
            _rooms.TryRemove(roomCode, out _);
            _messages.TryRemove(roomCode, out _);
            _logger.LogInformation("已清理文本消息房间: {Code}", roomCode);
        }
        
        if (roomsToRemove.Count > 0)
        {
            _logger.LogInformation("文本消息房间清理完成，移除了 {Count} 个房间", roomsToRemove.Count);
        }
    }

    /// <summary>
    /// 生成6位房间码
    /// </summary>
    private string GenerateRoomCode()
    {
        // 只使用大写字母和数字，排除容易混淆的字符：数字0和字母O
        const string chars = "123456789ABCDEFGHIJKLMNPQRSTUVWXYZ";
        
        return new string(Enumerable.Repeat(chars, 6)
            .Select(s => s[Random.Shared.Next(s.Length)]).ToArray());
    }

    /// <summary>
    /// 获取或按需创建文本房间（与文件房间共用取件码）。
    /// </summary>
    private TextRoom EnsureRoom(string code)
    {
        return _rooms.GetOrAdd(code, c => new TextRoom
        {
            Code = c,
            CreatedAt = DateTime.Now,
            ExpiresAt = DateTime.Now.AddHours(_roomExpirationHours)
        });
    }

    /// <summary>
    /// 定期清理过期房间
    /// </summary>
    private void CleanupExpiredRooms(object? state)
    {
        try
        {
            _ = CleanupExpiredRoomsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清理过期文本房间失败");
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