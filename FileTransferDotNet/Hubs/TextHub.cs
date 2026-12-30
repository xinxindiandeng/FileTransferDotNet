using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using FileTransferDotNet.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json;

namespace FileTransferDotNet.Hubs;

/// <summary>
/// 文本消息Hub，处理文本消息的实时通信
/// </summary>
public class TextHub : Hub
{
    private readonly ITextMessageService _textMessageService;
    private readonly IWebRTCService _webrtcService;
    private readonly ILogger<TextHub> _logger;

    public TextHub(ITextMessageService textMessageService, IWebRTCService webrtcService, ILogger<TextHub> logger)
    {
        _textMessageService = textMessageService;
        _webrtcService = webrtcService;
        _logger = logger;
    }

    /// <summary>
    /// 客户端连接到文本消息房间
    /// </summary>
    /// <param name="code">房间码</param>
    /// <param name="role">角色：sender 或 receiver</param>
    public async Task JoinTextRoom(string code, string role)
    {
        try
        {
            _logger.LogInformation("客户端尝试连接文本消息房间: code={Code}, role={Role}, connectionId={ConnectionId}", 
                code, role, Context.ConnectionId);

            // 验证参数
            if (!SafePath.IsValidCode(code) || (role != "sender" && role != "receiver"))
            {
                _logger.LogWarning("文本消息连接参数无效: code={Code}, role={Role}", code, role);
                await Clients.Caller.SendAsync("error", new
                {
                    type = "error",
                    message = "连接参数无效"
                });
                return;
            }

            // 验证房间是否存在
            var roomStatus = _webrtcService.GetRoomStatus(code);
            if (!roomStatus.Exists)
            {
                _logger.LogWarning("文本消息房间不存在或已过期: {Code}", code);
                await Clients.Caller.SendAsync("error", new
                {
                    type = "error",
                    message = "房间不存在或已过期"
                });
                return;
            }

            // 将连接加入SignalR组（以房间码命名）
            await Groups.AddToGroupAsync(Context.ConnectionId, code);

            // 更新房间的在线状态
            await _textMessageService.UpdateRoomOnlineStatusAsync(code, role, Context.ConnectionId, true);

            _logger.LogInformation("文本消息 {Role}连接到房间: {Code} (连接ID: {ConnectionId})", 
                role, code, Context.ConnectionId);

            // 通知客户端连接成功
            await Clients.Caller.SendAsync("Connected", new
            {
                type = "connected",
                clientId = Context.ConnectionId,
                role = role,
                room = code
            });

            // 通知房间内其他客户端有新的对等方加入
            await Clients.OthersInGroup(code).SendAsync("PeerJoined", new
            {
                type = "peer-joined",
                payload = new { role = role }
            });

            // 如果是接收方连接，发送离线消息
            if (role == "receiver")
            {
                var offlineMessages = await _textMessageService.GetOfflineMessagesAsync(code);
                if (offlineMessages.Any())
                {
                    await Clients.Caller.SendAsync("OfflineMessages", new
                    {
                        type = "offline-messages",
                        payload = offlineMessages
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加入文本消息房间失败: code={Code}, role={Role}", code, role);
            await Clients.Caller.SendAsync("error", new
            {
                type = "error",
                message = "连接失败，请重试"
            });
        }
    }

    /// <summary>
    /// 发送文本消息
    /// </summary>
    /// <param name="code">房间码</param>
    /// <param name="message">消息内容</param>
    public async Task SendTextMessage(string code, string message)
    {
        try
        {
            if (string.IsNullOrEmpty(message))
            {
                await Clients.Caller.SendAsync("error", new
                {
                    type = "error",
                    message = "消息内容不能为空"
                });
                return;
            }

            // 只记录长度，不把用户正文写进服务器日志
            _logger.LogInformation("收到文本消息: room={Code}, length={Length}, from={ConnectionId}", 
                code, message.Length, Context.ConnectionId);

            // 消息会落盘到 state/text，单条仍必须有上限，防止一次推送把磁盘和内存打满。
            if (!SafePath.IsValidCode(code) || message.Length > 100_000)
            {
                await Clients.Caller.SendAsync("error", new
                {
                    type = "error",
                    message = "消息过长或房间无效"
                });
                return;
            }

            // 房间必须存在：否则任意取件码都能在 state/text 下落一条消息、并在内存里建出文本房间，
            // 一个已登录连接就能把磁盘和房间表刷爆（JoinTextRoom 已经校验过，这里是对称的写侧校验）。
            if (!_webrtcService.GetRoomStatus(code).Exists)
            {
                await Clients.Caller.SendAsync("error", new
                {
                    type = "error",
                    message = "房间不存在或已过期"
                });
                return;
            }

            // 接收方不在线时标记为离线消息，接收方加入后由 OfflineMessages 事件补发
            var textRoomStatus = await _textMessageService.GetRoomStatusAsync(code);

            // 创建消息对象
            var textMessage = new TextMessage
            {
                Id = Guid.NewGuid().ToString(),
                RoomCode = code,
                Content = message,
                SenderConnectionId = Context.ConnectionId,
                Timestamp = DateTime.Now,
                IsOnline = textRoomStatus.Exists && textRoomStatus.ReceiverOnline
            };

            // 保存消息
            await _textMessageService.SaveMessageAsync(textMessage);

            // 广播消息给房间内所有客户端
            await Clients.Group(code).SendAsync("TextMessageReceived", new
            {
                type = "text-message",
                payload = new
                {
                    id = textMessage.Id,
                    content = textMessage.Content,
                    timestamp = textMessage.Timestamp,
                    isOnline = textMessage.IsOnline
                }
            });

            _logger.LogInformation("文本消息已发送: room={Code}, messageId={MessageId}", code, textMessage.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送文本消息失败: room={Code}", code);
            await Clients.Caller.SendAsync("error", new
            {
                type = "error",
                message = "发送失败，请重试"
            });
        }
    }

    /// <summary>
    /// 客户端断开连接
    /// </summary>
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        try
        {
            _logger.LogInformation("文本消息客户端断开连接: {ConnectionId}", Context.ConnectionId);

            // 查找客户端所在的房间
            var rooms = await _textMessageService.FindClientRoomsAsync(Context.ConnectionId);
            foreach (var roomCode in rooms)
            {
                // 更新房间的在线状态
                await _textMessageService.UpdateRoomOnlineStatusAsync(roomCode, null, Context.ConnectionId, false);

                // 通知房间内其他客户端
                await Clients.OthersInGroup(roomCode).SendAsync("PeerDisconnected", new
                {
                    type = "peer-disconnected",
                    payload = new
                    {
                        connectionId = Context.ConnectionId,
                        message = "对方已离线"
                    }
                });

                // 从SignalR组移除
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, roomCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理文本消息客户端断开连接失败: {ConnectionId}", Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// 获取房间在线状态
    /// </summary>
    public async Task GetRoomStatus(string code)
    {
        try
        {
            var status = await _textMessageService.GetRoomStatusAsync(code);
            await Clients.Caller.SendAsync("RoomStatus", new
            {
                type = "room-status",
                payload = status
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取房间状态失败: {Code}", code);
        }
    }
}