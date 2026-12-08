using FileTransferDotNet.Models;

namespace FileTransferDotNet.Services;

/// <summary>
/// 文本消息服务接口
/// </summary>
public interface ITextMessageService
{
    /// <summary>
    /// 创建新的文本消息房间
    /// </summary>
    Task<string> CreateTextRoomAsync(TimeSpan? expiration = null);

    /// <summary>
    /// 验证房间是否存在且有效
    /// </summary>
    bool IsRoomValid(string code);

    /// <summary>
    /// 获取房间状态
    /// </summary>
    Task<TextRoomStatus> GetRoomStatusAsync(string code);

    /// <summary>
    /// 保存文本消息
    /// </summary>
    Task SaveMessageAsync(TextMessage message);

    /// <summary>
    /// 获取离线消息
    /// </summary>
    Task<List<TextMessage>> GetOfflineMessagesAsync(string roomCode);

    /// <summary>
    /// 更新房间在线状态
    /// </summary>
    Task UpdateRoomOnlineStatusAsync(string roomCode, string? role, string connectionId, bool isOnline);

    /// <summary>
    /// 查找客户端所在的房间
    /// </summary>
    Task<List<string>> FindClientRoomsAsync(string connectionId);

    /// <summary>
    /// 获取房间过期时间
    /// </summary>
    Task<DateTime?> GetRoomExpirationAsync(string code);

    /// <summary>
    /// 清理过期的房间和消息
    /// </summary>
    Task CleanupExpiredRoomsAsync();
}