using FileTransferDotNet.Models;
using FileTransferDotNet.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;
using System.Text.Json;
using FileTransferDotNet.Configuration;
using Microsoft.Extensions.Options;

namespace FileTransferDotNet.Services;

/// <summary>
/// WebRTC房间管理服务实现
/// </summary>
public partial class WebRTCService : IWebRTCService, IDisposable
{
    private readonly ConcurrentDictionary<string, WebRTCRoom> _rooms = new();
    private readonly ILogger<WebRTCService> _logger;
    private readonly Timer _cleanupTimer;
    private readonly IConfiguration _configuration;
    private readonly FileUploadConfiguration _fileUploadConfig;
    private readonly int _roomExpirationHours;
    private readonly int _emptyRoomCleanupMinutes;
    private readonly int _maxRooms;

    public WebRTCService(ILogger<WebRTCService> logger, IConfiguration configuration, IOptions<FileUploadConfiguration> fileUploadConfig)
    {
        _logger = logger;
        _configuration = configuration;
        _fileUploadConfig = fileUploadConfig.Value;
        
        // 从配置中读取房间设置
        _roomExpirationHours = _configuration.GetValue<int>("RoomSettings:RoomExpirationHours", 24);
        _emptyRoomCleanupMinutes = _configuration.GetValue<int>("RoomSettings:EmptyRoomCleanupMinutes", 5);
        _maxRooms = _configuration.GetValue<int>("RoomSettings:MaxRooms", 500);
        
        _logger.LogInformation("房间配置已加载 - 过期时间: {ExpirationHours}小时, 空房间清理时间: {CleanupMinutes}分钟, 最大房间数: {MaxRooms}", 
            _roomExpirationHours, _emptyRoomCleanupMinutes, _maxRooms);
        
        // 启动房间清理定时器，每5分钟清理一次过期房间
        _cleanupTimer = new Timer(CleanupExpiredRooms, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// 创建新房间并返回房间码
    /// </summary>
    public string CreateNewRoom()
    {
        // 房间字典无上限会变成内存放大器，先清理过期房间再判断
        if (_rooms.Count >= _maxRooms)
        {
            CleanupExpiredRooms(null);

            if (_rooms.Count >= _maxRooms)
            {
                throw new InvalidOperationException($"房间数量已达上限（{_maxRooms}），请稍后重试");
            }
        }

        string code;

        // 生成唯一房间码，确保不重复
        do
        {
            code = GeneratePickupCode();
        }
        while (_rooms.ContainsKey(code));

        CreateRoom(code);
        return code;
    }

    /// <summary>
    /// 创建或获取房间
    /// </summary>
    public void CreateRoom(string code)
    {
        // 取件码来自 URL/查询串，直接拼进文件目录会形成目录穿越，服务层必须再拦一次。
        if (!SafePath.IsValidCode(code))
        {
            _logger.LogWarning("拒绝创建非法取件码的房间: {Code}", code);
            return;
        }

        var room = new WebRTCRoom
        {
            Code = code,
            CreatedAt = DateTime.Now,
            ExpiresAt = DateTime.Now.AddHours(_roomExpirationHours) // 使用配置中的过期时间
        };
        
        _rooms.TryAdd(code, room);

        _logger.LogInformation("创建WebRTC房间: {Code}, 创建时间: {CreatedAt}, 过期时间: {ExpiresAt} ({ExpirationHours}小时)", 
            code, room.CreatedAt, room.ExpiresAt, _roomExpirationHours);
    }

    /// <summary>
    /// 获取房间状态
    /// </summary>
    public RoomStatus GetRoomStatus(string code)
    {
        if (!_rooms.TryGetValue(code, out var room))
        {
            return new RoomStatus
            {
                Success = false,
                Exists = false,
                Message = "房间不存在或已过期"
            };
        }

        return new RoomStatus
        {
            Success = true,
            Exists = true,
            Code = code,
            SenderOnline = room.Sender != null,
            ReceiverOnline = room.Receiver != null,
            CreatedAt = room.CreatedAt,
            ExpiresAt = room.ExpiresAt
        };
    }

    /// <summary>
    /// 添加客户端到房间
    /// </summary>
    public Task<bool> AddClientToRoomAsync(string code, ClientInfo client)
    {
        if (!_rooms.TryGetValue(code, out var room))
        {
            _logger.LogWarning("尝试加入不存在的WebRTC房间: {Code}", code);
            return Task.FromResult(false);
        }

        ClientInfo? peer;

        lock (room)
        {
            // 同一角色只允许一个活动连接，避免知道取件码的第三方把发送端/接收端顶掉。
            if (client.Role == "sender")
            {
                if (room.Sender != null && room.Sender.ConnectionId != client.ConnectionId)
                {
                    _logger.LogWarning("发送方角色已被占用: {Code} (现有: {ClientId}, 新: {NewClientId})",
                        code, room.Sender.Id, client.Id);
                    return Task.FromResult(false);
                }

                room.Sender = client;
                peer = room.Receiver;
            }
            else if (client.Role == "receiver")
            {
                if (room.Receiver != null && room.Receiver.ConnectionId != client.ConnectionId)
                {
                    _logger.LogWarning("接收方角色已被占用: {Code} (现有: {ClientId}, 新: {NewClientId})",
                        code, room.Receiver.Id, client.Id);
                    return Task.FromResult(false);
                }

                room.Receiver = client;
                peer = room.Sender;
            }
            else
            {
                return Task.FromResult(false);
            }

            room.HasHadClients = true;
        }

        _logger.LogInformation("{Role}连接到房间: {Code} (客户端ID: {ClientId})", client.Role, code, client.Id);

        // 通知已在房间的另一端
        if (peer?.ConnectionId != null)
        {
            _ = NotifyPeerJoinedAsync(peer, client.Role);
        }

        return Task.FromResult(true);
    }

    /// <summary>
    /// 从房间移除客户端
    /// </summary>
    public Task RemoveClientFromRoomAsync(string code, string clientId)
    {
        if (!_rooms.TryGetValue(code, out var room))
        {
            return Task.CompletedTask;
        }

        if (room.Sender?.Id == clientId)
        {
            room.Sender = null;
        }
        if (room.Receiver?.Id == clientId)
        {
            room.Receiver = null;
        }

        // 如果房间为空，删除房间
        if (room.Sender == null && room.Receiver == null)
        {
            _rooms.TryRemove(code, out _);
            _logger.LogInformation("清理WebRTC房间: {Code}", code);
        }
        
        return Task.CompletedTask;
    }

    /// <summary>
    /// 转发信令消息
    /// </summary>
    public async Task ForwardMessageAsync(string roomCode, string fromClientId, WebRTCMessage message)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
        {
            return;
        }

        // 如果是offer消息，保存起来
        if (message.Type == "offer")
        {
            room.LastOffer = message;
            _logger.LogInformation("保存offer消息，等待接收方连接");
        }

        ClientInfo? targetClient = null;
        if (room.Sender?.Id == fromClientId)
        {
            // 消息来自sender，转发给receiver
            targetClient = room.Receiver;
        }
        else if (room.Receiver?.Id == fromClientId)
        {
            // 消息来自receiver，转发给sender
            targetClient = room.Sender;
        }

        if (targetClient?.ConnectionId != null)
        {
            message.To = targetClient.Id;
            // SignalR 消息将通过 Hub 转发
            _logger.LogInformation("转发WebRTC信令: 类型={Type}, 从={From}到={To}", message.Type, fromClientId, targetClient.Id);
        }
        else
        {
            _logger.LogInformation("目标客户端不在线，消息类型={Type}", message.Type);
        }
    }

    /// <summary>
    /// 验证房间是否存在且有效
    /// </summary>
    public bool IsRoomValid(string code)
    {
        if (!_rooms.TryGetValue(code, out var room))
        {
            _logger.LogInformation("房间不存在: {Code}", code);
            return false;
        }

        // 检查房间是否已过期
        var isValid = DateTime.Now <= room.ExpiresAt;
        if (!isValid)
        {
            _logger.LogInformation("房间已过期: {Code}, 过期时间: {ExpiresAt}, 当前时间: {Now}", 
                code, room.ExpiresAt, DateTime.Now);
            // 立即移除过期房间
            _rooms.TryRemove(code, out _);
            DeleteRoomFiles(code);
        }
        
        return isValid;
    }

    /// <summary>
    /// 重新创建已存在的房间（用于房间重建）
    /// </summary>
    public bool RecreateRoomIfNeeded(string code)
    {
        if (!SafePath.IsValidCode(code))
        {
            return false;
        }

        // 如果房间已存在且有效，直接返回true
        if (IsRoomValid(code))
        {
            return true;
        }

        // 重建同样要受房间上限约束，否则任意房间码都能把内存撑爆
        if (_rooms.Count >= _maxRooms)
        {
            _logger.LogWarning("房间数量已达上限（{MaxRooms}），拒绝重建: {Code}", _maxRooms, code);
            return false;
        }

        // 重新创建房间
        try
        {
            CreateRoom(code);
            _logger.LogInformation("房间已重新创建: {Code}", code);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重新创建房间失败: {Code}", code);
            return false;
        }
    }

    /// <summary>
    /// 异步获取房间状态
    /// </summary>
    public Task<RoomStatus> GetRoomStatusAsync(string code)
    {
        return Task.FromResult(GetRoomStatus(code));
    }

    /// <summary>
    /// 异步重新创建已存在的房间（用于房间重建）
    /// </summary>
    public Task<bool> RecreateRoomIfNeededAsync(string code)
    {
        return Task.FromResult(RecreateRoomIfNeeded(code));
    }

    /// <summary>
    /// 获取房间信息
    /// </summary>
    public WebRTCRoom? GetRoom(string code)
    {
        return _rooms.TryGetValue(code, out var room) ? room : null;
    }

    /// <summary>
    /// 生成客户端ID
    /// </summary>
    public string GenerateClientId()
    {
        return $"webrtc_client_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}_{Random.Shared.Next(1000, 9999)}";
    }

    /// <summary>
    /// 获取客户端连接ID（用于 SignalR）
    /// </summary>
    public string? GetClientConnectionId(string roomCode, string clientId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return null;

        if (room.Sender?.Id == clientId)
            return room.Sender.ConnectionId;
        if (room.Receiver?.Id == clientId)
            return room.Receiver.ConnectionId;

        return null;
    }
}