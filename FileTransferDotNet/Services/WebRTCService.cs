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

    /// <summary>客户端 ID 的进程内自增序号，与毫秒时间戳组合成唯一 ID。</summary>
    private long _clientIdSequence;
    private readonly ILogger<WebRTCService> _logger;
    private readonly Timer _cleanupTimer;
    private readonly IConfiguration _configuration;
    private readonly FileUploadConfiguration _fileUploadConfig;
    private readonly RoomFileIndex _fileIndex;
    private readonly int _roomExpirationHours;
    private readonly int _emptyRoomCleanupMinutes;
    private readonly int _maxRooms;

    public WebRTCService(ILogger<WebRTCService> logger, IConfiguration configuration, IOptions<FileUploadConfiguration> fileUploadConfig, RoomFileIndex fileIndex)
    {
        _logger = logger;
        _configuration = configuration;
        _fileUploadConfig = fileUploadConfig.Value;
        _fileIndex = fileIndex;
        
        // 从配置中读取房间设置
        _roomExpirationHours = _configuration.GetValue<int>("RoomSettings:RoomExpirationHours", 24);
        _emptyRoomCleanupMinutes = _configuration.GetValue<int>("RoomSettings:EmptyRoomCleanupMinutes", 5);
        _maxRooms = _configuration.GetValue<int>("RoomSettings:MaxRooms", 500);
        
        _logger.LogInformation("房间配置已加载 - 过期时间: {ExpirationHours}小时, 空房间清理时间: {CleanupMinutes}分钟, 最大房间数: {MaxRooms}", 
            _roomExpirationHours, _emptyRoomCleanupMinutes, _maxRooms);

        LoadPersistedRooms();
        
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
        
        if (!_rooms.TryAdd(code, room))
        {
            return;
        }

        PersistRooms();

        _logger.LogInformation("创建WebRTC房间: {Code}, 创建时间: {CreatedAt}, 过期时间: {ExpiresAt} ({ExpirationHours}小时)", 
            code, room.CreatedAt, room.ExpiresAt, _roomExpirationHours);
    }

    /// <summary>
    /// 房间索引文件：只存房间码与有效期，几百个房间也就几十 KB。
    /// </summary>
    private static string RoomsIndexPath => Path.Combine(JsonFileStore.StateRoot, "rooms.json");

    /// <summary>
    /// 启动时恢复房间索引：房间码/有效期恢复，客户端连接不恢复（重启后都得重新加入）。
    /// 已过期的房间顺手把残留文件删掉，避免重启后留下没人认领的目录。
    /// </summary>
    private void LoadPersistedRooms()
    {
        var records = JsonFileStore.Read<List<RoomRecord>>(RoomsIndexPath);
        if (records is null || records.Count == 0)
        {
            return;
        }

        var now = DateTime.Now;
        var restored = 0;
        var dropped = 0;

        foreach (var record in records)
        {
            if (!SafePath.IsValidCode(record.Code))
            {
                continue;
            }

            if (record.ExpiresAt <= now)
            {
                DeleteRoomFiles(record.Code);
                dropped++;
                continue;
            }

            if (_rooms.TryAdd(record.Code, new WebRTCRoom
                {
                    Code = record.Code,
                    CreatedAt = record.CreatedAt,
                    ExpiresAt = record.ExpiresAt
                }))
            {
                restored++;
            }
        }

        _logger.LogInformation("房间索引已恢复: {Restored} 个有效房间, {Dropped} 个已过期", restored, dropped);

        // 顺带把过期项从索引里抹掉，下次启动不用再判断
        if (dropped > 0)
        {
            PersistRooms();
        }
    }

    /// <summary>
    /// 把房间索引写回磁盘。只在建房/删房时调用，频率远低于请求量。
    /// </summary>
    private void PersistRooms()
    {
        try
        {
            var records = _rooms.Values
                .Select(room => new RoomRecord { Code = room.Code, CreatedAt = room.CreatedAt, ExpiresAt = room.ExpiresAt })
                .ToList();
            JsonFileStore.Write(RoomsIndexPath, records);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存房间索引失败");
        }
    }

    /// <summary>
    /// 获取房间状态
    /// </summary>
    public RoomStatus GetRoomStatus(string code)
    {
        // 过期房间和不存在一样处理，避免查询接口把过期房间报成"存在"
        if (!_rooms.TryGetValue(code, out var room) || DateTime.Now > room.ExpiresAt)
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

        lock (room)
        {
            var occupied = client.Role == "sender" ? room.Sender : room.Receiver;

            // 同一角色只允许一个活动连接，避免知道取件码的第三方把发送端/接收端顶掉。
            // 例外是客户端自己的重连：它带着上次加入时拿到的令牌，此时服务端可能还没发现旧连接已断。
            var isSelf = occupied == null
                || occupied.ConnectionId == client.ConnectionId
                || (!string.IsNullOrEmpty(client.ReconnectToken) && client.ReconnectToken == occupied.ReconnectToken);

            if (!isSelf)
            {
                _logger.LogWarning("角色已被占用: {Role} {Code} (现有: {ClientId}, 新: {NewClientId})",
                    client.Role, code, occupied!.Id, client.Id);
                return Task.FromResult(false);
            }

            if (client.Role == "sender")
            {
                room.Sender = client;
            }
            else if (client.Role == "receiver")
            {
                room.Receiver = client;
            }
            else
            {
                return Task.FromResult(false);
            }

            room.HasHadClients = true;
        }

        _logger.LogInformation("{Role}连接到房间: {Code} (客户端ID: {ClientId})", client.Role, code, client.Id);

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

        // 与 AddClientToRoomAsync 共用同一把房间锁，避免断线与加入并发时把刚加入的客户端清掉。
        bool isEmpty;
        lock (room)
        {
            if (room.Sender?.Id == clientId)
            {
                room.Sender = null;
            }
            if (room.Receiver?.Id == clientId)
            {
                room.Receiver = null;
            }

            isEmpty = room.Sender == null && room.Receiver == null;
        }

        // 如果房间为空，删除房间
        if (isEmpty)
        {
            _rooms.TryRemove(code, out _);
            PersistRooms();
            _logger.LogInformation("清理WebRTC房间: {Code}", code);
        }
        
        return Task.CompletedTask;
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
            PersistRooms();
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
        // 原来用"毫秒时间戳 + 1~9999 随机数"，同一毫秒内并发加入时只有 9000 种取值，会撞号。
        // 客户 ID 是房间内的身份凭据，撞号会导致断线时移除掉别人，改为进程内自增序号保证唯一。
        return $"webrtc_client_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}_{Interlocked.Increment(ref _clientIdSequence)}";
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