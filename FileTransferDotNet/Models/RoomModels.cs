namespace FileTransferDotNet.Models;

/// <summary>
/// WebRTC客户端连接信息
/// </summary>
public class ClientInfo
{
    public string Id { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty; // "sender" or "receiver"
    public string ConnectionId { get; set; } = string.Empty;
    public DateTime JoinedAt { get; set; }
    public string UserAgent { get; set; } = string.Empty;
    public string Room { get; set; } = string.Empty;

    /// <summary>
    /// 加入时下发的重连令牌：客户端自动重连后凭它接管自己原来的角色，
    /// 别人即使知道取件码也拿不到这个令牌，无法顶号。
    /// </summary>
    public string? ReconnectToken { get; set; }
}

/// <summary>
/// WebRTC房间信息
/// </summary>
public class WebRTCRoom
{
    public string Code { get; set; } = string.Empty;
    public ClientInfo? Sender { get; set; }
    public ClientInfo? Receiver { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// 是否曾经有 WebRTC/桌面共享客户端加入。
    /// 纯 HTTP 文件房间从未有客户端，不能按"空房间"提前清理，否则会误删传输中的文件。
    /// </summary>
    public bool HasHadClients { get; set; }
}

/// <summary>
/// 房间索引的落盘格式：只存房间码与有效期，连接信息不入库（重启后都要重新加入）。
/// </summary>
public class RoomRecord
{
    public string Code { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// WebRTC信令消息
/// </summary>
public class WebRTCMessage
{
    public string Type { get; set; } = string.Empty;
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public object? Payload { get; set; }
    
    // 添加特定类型的属性用于WebRTC信令
    public object? Offer { get; set; }
    public object? Answer { get; set; }
    public object? Candidate { get; set; }
    public string? Sdp { get; set; }
}

/// <summary>
/// WebRTC Offer/Answer结构
/// </summary>
public class WebRTCSessionDescription
{
    public string Sdp { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
}

/// <summary>
/// WebRTC ICE候选结构
/// </summary>
public class WebRTCIceCandidate
{
    public string Candidate { get; set; } = string.Empty;
    public int SdpMLineIndex { get; set; }
    public string SdpMid { get; set; } = string.Empty;
}

/// <summary>
/// 房间状态信息
/// </summary>
public class RoomStatus
{
    public string Code { get; set; } = string.Empty;
    public bool SenderOnline { get; set; }
    public bool ReceiverOnline { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Success { get; set; } = true;
    public bool Exists { get; set; } = true;
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// 房间检查响应
/// </summary>
public class RoomCheckResponse : BaseResponse
{
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 房间是否存在
    /// </summary>
    public bool Exists { get; set; }
    
    /// <summary>
    /// 过期时间
    /// </summary>
    public DateTime? ExpirationTime { get; set; }
}

/// <summary>
/// 创建房间请求
/// </summary>
public class CreateRoomRequest
{
    /// <summary>
    /// 房间过期时间（小时），0表示使用默认值（24小时）
    /// </summary>
    public int ExpirationHours { get; set; } = 0;
}

/// <summary>
/// 创建房间响应
/// </summary>
public class CreateRoomResponse : BaseResponse
{
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 过期时间（小时）
    /// </summary>
    public int ExpirationHours { get; set; }
}
