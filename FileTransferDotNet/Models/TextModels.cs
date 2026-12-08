namespace FileTransferDotNet.Models;

/// <summary>
/// 文本消息传输请求
/// </summary>
public class TextMessageRequest
{
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 文本内容
    /// </summary>
    public string Content { get; set; } = string.Empty;
    
    /// <summary>
    /// 消息类型（text、code、link等）
    /// </summary>
    public string Type { get; set; } = "text";
    
    /// <summary>
    /// 发送者标识
    /// </summary>
    public string SenderId { get; set; } = string.Empty;
    
    /// <summary>
    /// 消息过期时间（小时），0表示使用默认值（24小时）
    /// </summary>
    public int ExpirationHours { get; set; } = 0;
}

/// <summary>
/// 文本消息响应
/// </summary>
public class TextMessageResponse : BaseResponse
{
    /// <summary>
    /// 消息ID
    /// </summary>
    public string MessageId { get; set; } = string.Empty;
    
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 发送时间
    /// </summary>
    public DateTime SentAt { get; set; }
    
    /// <summary>
    /// 过期时间
    /// </summary>
    public DateTime? ExpirationTime { get; set; }
}

/// <summary>
/// 文本消息信息
/// </summary>
public class TextMessage
{
    /// <summary>
    /// 消息ID
    /// </summary>
    public string MessageId { get; set; } = string.Empty;
    
    /// <summary>
    /// 消息唯一标识符
    /// </summary>
    public string Id { get; set; } = string.Empty;
    
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 文本内容
    /// </summary>
    public string Content { get; set; } = string.Empty;
    
    /// <summary>
    /// 消息类型
    /// </summary>
    public string Type { get; set; } = "text";
    
    /// <summary>
    /// 发送者标识
    /// </summary>
    public string SenderId { get; set; } = string.Empty;
    
    /// <summary>
    /// 发送者连接ID
    /// </summary>
    public string SenderConnectionId { get; set; } = string.Empty;
    
    /// <summary>
    /// 发送时间
    /// </summary>
    public DateTime SentAt { get; set; }
    
    /// <summary>
    /// 时间戳
    /// </summary>
    public DateTime Timestamp { get; set; }
    
    /// <summary>
    /// 过期时间
    /// </summary>
    public DateTime? ExpirationTime { get; set; }
    
    /// <summary>
    /// 消息状态（pending、sent、received、read）
    /// </summary>
    public string Status { get; set; } = "pending";
    
    /// <summary>
    /// 是否在线
    /// </summary>
    public bool IsOnline { get; set; }
}

/// <summary>
/// 获取文本消息响应
/// </summary>
public class GetTextMessageResponse : BaseResponse
{
    /// <summary>
    /// 文本消息列表
    /// </summary>
    public List<TextMessage> Messages { get; set; } = new();
    
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 消息总数
    /// </summary>
    public int TotalCount { get; set; }
    
    /// <summary>
    /// 过期消息数量
    /// </summary>
    public int ExpiredCount { get; set; }
}

/// <summary>
/// 文本消息房间信息
/// </summary>
public class TextRoom
{
    public string Code { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool SenderOnline { get; set; }
    public bool ReceiverOnline { get; set; }
    public string? SenderConnectionId { get; set; }
    public string? ReceiverConnectionId { get; set; }
}

/// <summary>
/// 文本消息房间状态
/// </summary>
public class TextRoomStatus
{
    public bool Success { get; set; } = true;
    public bool Exists { get; set; } = true;
    public string Code { get; set; } = string.Empty;
    public bool SenderOnline { get; set; }
    public bool ReceiverOnline { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool IsValid { get; set; }
    public string Message { get; set; } = string.Empty;
}
