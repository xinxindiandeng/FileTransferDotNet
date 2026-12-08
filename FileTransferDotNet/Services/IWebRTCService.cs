using FileTransferDotNet.Models;

namespace FileTransferDotNet.Services;

/// <summary>
/// WebRTC房间管理服务接口
/// </summary>
public interface IWebRTCService
{
    /// <summary>
    /// 创建新房间并返回房间码
    /// </summary>
    string CreateNewRoom();

    /// <summary>
    /// 创建或获取房间
    /// </summary>
    void CreateRoom(string code);

    /// <summary>
    /// 获取房间状态
    /// </summary>
    RoomStatus GetRoomStatus(string code);

    /// <summary>
    /// 异步获取房间状态
    /// </summary>
    Task<RoomStatus> GetRoomStatusAsync(string code);

    /// <summary>
    /// 添加客户端到房间；角色已被其他连接占用时返回 false
    /// </summary>
    Task<bool> AddClientToRoomAsync(string code, ClientInfo client);

    /// <summary>
    /// 从房间移除客户端
    /// </summary>
    Task RemoveClientFromRoomAsync(string code, string clientId);

    /// <summary>
    /// 转发信令消息
    /// </summary>
    Task ForwardMessageAsync(string roomCode, string fromClientId, WebRTCMessage message);

    /// <summary>
    /// 通知房间内其他客户端有人断开连接
    /// </summary>
    Task NotifyRoomDisconnectionAsync(string roomCode, string disconnectedClientId, string disconnectedRole);

    /// <summary>
    /// 验证房间是否存在且有效
    /// </summary>
    bool IsRoomValid(string code);

    /// <summary>
    /// 获取房间信息
    /// </summary>
    WebRTCRoom? GetRoom(string code);

    /// <summary>
    /// 重新创建已存在的房间（用于房间重建）
    /// </summary>
    bool RecreateRoomIfNeeded(string code);

    /// <summary>
    /// 异步重新创建已存在的房间（用于房间重建）
    /// </summary>
    Task<bool> RecreateRoomIfNeededAsync(string code);

    /// <summary>
    /// 生成客户端ID
    /// </summary>
    string GenerateClientId();
}