using System.Collections.Concurrent;

namespace FileTransferDotNet.Models;

/// <summary>
/// 分片文件上传请求
/// </summary>
public class ChunkUploadRequest
{
    /// <summary>
    /// 文件分片
    /// </summary>
    public IFormFile Chunk { get; set; } = null!;
    
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 文件唯一标识符
    /// </summary>
    public string FileId { get; set; } = string.Empty;
    
    /// <summary>
    /// 原始文件名
    /// </summary>
    public string FileName { get; set; } = string.Empty;
    
    /// <summary>
    /// 当前分片索引（从0开始）
    /// </summary>
    public int ChunkIndex { get; set; }
    
    /// <summary>
    /// 分片总数
    /// </summary>
    public int TotalChunks { get; set; }
    
    /// <summary>
    /// 当前分片大小
    /// </summary>
    public long ChunkSize { get; set; }
    
    /// <summary>
    /// 文件总大小
    /// </summary>
    public long TotalSize { get; set; }
    
    /// <summary>
    /// 分片MD5哈希值（用于完整性校验）
    /// </summary>
    public string ChunkHash { get; set; } = string.Empty;
    
    /// <summary>
    /// 文件MD5哈希值（最后一个分片时提供）
    /// </summary>
    public string? FileHash { get; set; }
}

/// <summary>
/// 分片上传响应
/// </summary>
public class ChunkUploadResponse : BaseResponse
{
    /// <summary>
    /// 文件唯一标识符
    /// </summary>
    public string FileId { get; set; } = string.Empty;
    
    /// <summary>
    /// 当前分片索引
    /// </summary>
    public int ChunkIndex { get; set; }
    
    /// <summary>
    /// 分片总数
    /// </summary>
    public int TotalChunks { get; set; }
    
    /// <summary>
    /// 已上传的分片数量
    /// </summary>
    public int UploadedChunks { get; set; }
    
    /// <summary>
    /// 上传进度百分比
    /// </summary>
    public double Progress { get; set; }
    
    /// <summary>
    /// 是否上传完成
    /// </summary>
    public bool IsCompleted { get; set; }
    
    /// <summary>
    /// 完整文件信息（上传完成时提供）
    /// </summary>
    public FileInfo? FileInfo { get; set; }
}

/// <summary>
/// 文件上传状态查询请求
/// </summary>
public class UploadStatusRequest
{
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 文件唯一标识符
    /// </summary>
    public string FileId { get; set; } = string.Empty;
}

/// <summary>
/// 文件上传状态响应
/// </summary>
public class UploadStatusResponse : BaseResponse
{
    /// <summary>
    /// 文件唯一标识符
    /// </summary>
    public string FileId { get; set; } = string.Empty;
    
    /// <summary>
    /// 文件名
    /// </summary>
    public string FileName { get; set; } = string.Empty;
    
    /// <summary>
    /// 文件总大小
    /// </summary>
    public long TotalSize { get; set; }
    
    /// <summary>
    /// 分片总数
    /// </summary>
    public int TotalChunks { get; set; }
    
    /// <summary>
    /// 已上传的分片索引列表
    /// </summary>
    public List<int> UploadedChunkIndexes { get; set; } = new();
    
    /// <summary>
    /// 缺失的分片索引列表
    /// </summary>
    public List<int> MissingChunkIndexes { get; set; } = new();
    
    /// <summary>
    /// 上传进度百分比
    /// </summary>
    public double Progress { get; set; }
    
    /// <summary>
    /// 是否上传完成
    /// </summary>
    public bool IsCompleted { get; set; }
}

/// <summary>
/// 分片上传会话信息
/// </summary>
public class ChunkUploadSession
{
    /// <summary>
    /// 文件唯一标识符
    /// </summary>
    public string FileId { get; set; } = string.Empty;
    
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 原始文件名
    /// </summary>
    public string FileName { get; set; } = string.Empty;
    
    /// <summary>
    /// 文件总大小
    /// </summary>
    public long TotalSize { get; set; }
    
    /// <summary>
    /// 分片总数
    /// </summary>
    public int TotalChunks { get; set; }
    
    /// <summary>
    /// 分片大小
    /// </summary>
    public long ChunkSize { get; set; }
    
    /// <summary>
    /// 文件MD5哈希值
    /// </summary>
    public string? FileHash { get; set; }
    
    /// <summary>
    /// 已上传的分片信息。
    /// 客户端会并行上传多个分片，多个 HTTP 请求会同时写这个字典，必须使用线程安全实现。
    /// </summary>
    public ConcurrentDictionary<int, ChunkInfo> UploadedChunks { get; set; } = new();
    
    /// <summary>
    /// 创建时间
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    
    /// <summary>
    /// 最后更新时间
    /// </summary>
    public DateTime LastUpdatedAt { get; set; } = DateTime.UtcNow;
    
    /// <summary>
    /// 上传是否完成
    /// </summary>
    public bool IsCompleted { get; set; }
    
    /// <summary>
    /// 最终合并的文件路径
    /// </summary>
    public string? FinalFilePath { get; set; }
}

/// <summary>
/// 分片信息
/// </summary>
public class ChunkInfo
{
    /// <summary>
    /// 分片索引
    /// </summary>
    public int Index { get; set; }
    
    /// <summary>
    /// 分片大小
    /// </summary>
    public long Size { get; set; }
    
    /// <summary>
    /// 分片MD5哈希值
    /// </summary>
    public string Hash { get; set; } = string.Empty;
    
    /// <summary>
    /// 分片文件路径
    /// </summary>
    public string FilePath { get; set; } = string.Empty;
    
    /// <summary>
    /// 上传时间
    /// </summary>
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 落盘用的上传会话快照：只存元数据与已上传分片索引，
/// 分片文件路径由房间码/文件标识/索引推导，重启换机器也不会指错。
/// </summary>
public class UploadSessionRecord
{
    public string FileId { get; set; } = string.Empty;

    public string RoomCode { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public long TotalSize { get; set; }

    public int TotalChunks { get; set; }

    public long ChunkSize { get; set; }

    public string? FileHash { get; set; }

    /// <summary>
    /// 已上传分片索引（升序），恢复时逐个确认分片文件还在
    /// </summary>
    public List<int> UploadedChunkIndexes { get; set; } = new();

    public DateTime CreatedAt { get; set; }

    public DateTime LastUpdatedAt { get; set; }

    public bool IsCompleted { get; set; }

    public string? FinalFilePath { get; set; }
}
