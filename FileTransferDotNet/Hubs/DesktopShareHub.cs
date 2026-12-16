using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using Microsoft.AspNetCore.SignalR;

namespace FileTransferDotNet.Hubs
{
    /// <summary>
    /// 桌面共享WebSocket Hub
    /// </summary>
    public class DesktopShareHub : Hub
    {
        private readonly IWebRTCService _webRTCService;
        private readonly ILogger<DesktopShareHub> _logger;

        public DesktopShareHub(IWebRTCService webRTCService, ILogger<DesktopShareHub> logger)
        {
            _webRTCService = webRTCService;
            _logger = logger;
        }

        /// <summary>
        /// 加入桌面共享房间
        /// </summary>
        public async Task JoinDesktopShareRoom(string roomCode, string role, string? reconnectToken = null)
        {
            if (string.IsNullOrEmpty(roomCode))
            {
                await Clients.Caller.SendAsync("error", "房间码不能为空");
                return;
            }

            if (role != "sender" && role != "receiver")
            {
                await Clients.Caller.SendAsync("error", "角色必须是 'sender' 或 'receiver'");
                return;
            }

            try
            {
                // 验证房间是否存在
                if (!_webRTCService.IsRoomValid(roomCode))
                {
                    await Clients.Caller.SendAsync("error", "房间不存在或已过期");
                    return;
                }

                // 添加到房间组
                await Groups.AddToGroupAsync(Context.ConnectionId, roomCode);
                
                // 创建客户端信息
                var clientInfo = new ClientInfo
                {
                    Id = _webRTCService.GenerateClientId(),
                    ConnectionId = Context.ConnectionId,
                    Role = role,
                    ReconnectToken = string.IsNullOrEmpty(reconnectToken) ? Guid.NewGuid().ToString("N") : reconnectToken
                };

                // 将客户端添加到房间；角色被占用时直接拒绝，避免顶掉已在共享的用户
                if (!await _webRTCService.AddClientToRoomAsync(roomCode, clientInfo))
                {
                    await Groups.RemoveFromGroupAsync(Context.ConnectionId, roomCode);
                    await Clients.Caller.SendAsync("error", "该房间角色已被其他窗口占用，请关闭重复窗口后重试");
                    return;
                }

                // 设置连接关联信息
                Context.Items["roomCode"] = roomCode;
                Context.Items["clientId"] = clientInfo.Id;
                Context.Items["role"] = role;

                _logger.LogInformation("客户端加入桌面共享房间: Room={RoomCode}, Role={Role}, ClientId={ClientId}", 
                    roomCode, role, clientInfo.Id);

                // 通知客户端加入成功
                await Clients.Caller.SendAsync("joined", new
                {
                    roomCode,
                    clientId = clientInfo.Id,
                    role,
                    // 客户端要存下来：自动重连是新 connectionId，凭它证明是本人
                    reconnectToken = clientInfo.ReconnectToken
                });

                // 通知房间内的其他客户端（排除自己）
                await Clients.GroupExcept(roomCode, Context.ConnectionId).SendAsync("peer-joined", new
                {
                    clientId = clientInfo.Id,
                    role
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "加入桌面共享房间失败: Room={RoomCode}, Role={Role}", roomCode, role);
                await Clients.Caller.SendAsync("error", "加入房间失败");
            }
        }

        /// <summary>
        /// 转发WebRTC信令消息
        /// </summary>
        public async Task SendWebRTCMessage(string roomCode, WebRTCMessage message)
        {
            try
            {
                var clientId = Context.Items["clientId"]?.ToString();
                if (string.IsNullOrEmpty(clientId))
                {
                    await Clients.Caller.SendAsync("error", "未加入任何房间");
                    return;
                }

                // 验证房间匹配
                var contextRoomCode = Context.Items["roomCode"]?.ToString();
                if (contextRoomCode != roomCode)
                {
                    await Clients.Caller.SendAsync("error", "房间码不匹配");
                    return;
                }

                // 设置消息发送者
                message.From = clientId;

                // 获取房间信息
                var room = _webRTCService.GetRoom(roomCode);
                if (room == null)
                {
                    await Clients.Caller.SendAsync("error", "房间不存在");
                    return;
                }

                // 查找目标客户端
                var targetClient = GetTargetClient(room, clientId);
                if (targetClient?.ConnectionId == null)
                {
                    _logger.LogInformation("目标客户端不在线，消息类型={Type}", message.Type);
                    return;
                }

                // 设置消息目标
                message.To = targetClient.Id;

                // 通过SignalR发送给目标客户端
                await Clients.Client(targetClient.ConnectionId).SendAsync("webrtc-message", message);

                // 信令消息按 ICE candidate 级别密集到达，降级为 Debug，避免刷屏
                _logger.LogDebug("转发WebRTC消息: Room={RoomCode}, From={FromClientId}, To={ToClientId}, Type={MessageType}", 
                    roomCode, clientId, targetClient.Id, message.Type);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "转发WebRTC消息失败");
                await Clients.Caller.SendAsync("error", "消息转发失败");
            }
        }

        /// <summary>
        /// 连接断开时的处理
        /// </summary>
        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            try
            {
                // 正常关闭（关页面/断网）没有异常，按 Error 记录会把日志刷成告警
                if (exception != null)
                {
                    _logger.LogWarning(exception, "客户端连接异常断开: ConnectionId={ConnectionId}, 原因={Reason}",
                        Context.ConnectionId, exception.Message);
                }

                var roomCode = Context.Items["roomCode"]?.ToString();
                var clientId = Context.Items["clientId"]?.ToString();
                var role = Context.Items["role"]?.ToString();

                if (!string.IsNullOrEmpty(roomCode) && !string.IsNullOrEmpty(clientId))
                {
                    await _webRTCService.RemoveClientFromRoomAsync(roomCode, clientId);

                    _logger.LogInformation("客户端断开桌面共享连接: Room={RoomCode}, ClientId={ClientId}, Role={Role}", 
                        roomCode, clientId, role);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "处理断开连接时发生错误");
            }

            await base.OnDisconnectedAsync(exception);
        }

        /// <summary>
        /// 获取目标客户端
        /// </summary>
        private ClientInfo? GetTargetClient(WebRTCRoom room, string fromClientId)
        {
            if (room.Sender?.Id == fromClientId)
            {
                // 消息来自sender，返回receiver
                return room.Receiver;
            }
            else if (room.Receiver?.Id == fromClientId)
            {
                // 消息来自receiver，返回sender
                return room.Sender;
            }
            return null;
        }
    }
}