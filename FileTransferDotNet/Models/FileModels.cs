namespace FileTransferDotNet.Models;

/// <summary>
/// 文件上传响应
/// </summary>
public class FileUploadResponse : BaseResponse
{
    public string FileId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string RoomCode { get; set; } = string.Empty;
}

/// <summary>
/// 文件信息
/// </summary>
public class FileInfo
{
    public string FileId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// 目录上传时的相对目录（如 "photos/2024"）；普通上传为空字符串。
    /// </summary>
    public string RelativePath { get; set; } = string.Empty;

    public long FileSize { get; set; }
    public DateTime UploadTime { get; set; }
}

/// <summary>
/// 文件列表响应
/// </summary>
public class FileListResponse : BaseResponse
{
    public string RoomCode { get; set; } = string.Empty;
    public List<FileInfo> Files { get; set; } = new();
    public int TotalCount { get; set; }
}

/// <summary>
/// 文件上传请求 DTO
/// </summary>
public class FileUploadRequest
{
    /// <summary>
    /// 要上传的文件
    /// </summary>
    public IFormFile File { get; set; } = null!;
    
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
}

/// <summary>
/// 分片下载请求
/// </summary>
public class ChunkDownloadRequest
{
    /// <summary>
    /// 文件ID
    /// </summary>
    public string FileId { get; set; } = string.Empty;
    
    /// <summary>
    /// 房间代码
    /// </summary>
    public string RoomCode { get; set; } = string.Empty;
    
    /// <summary>
    /// 分片索引（从0开始）
    /// </summary>
    public int ChunkIndex { get; set; }
    
    /// <summary>
    /// 分片大小（字节）
    /// </summary>
    public int ChunkSize { get; set; } = 512 * 1024; // 默认512KB
}

/// <summary>
/// 文件去重检查结果
/// </summary>
public class FileDeduplicationResult : BaseResponse
{
    /// <summary>
    /// 文件是否已存在
    /// </summary>
    public bool FileExists { get; set; }
    
    /// <summary>
    /// 现有文件ID
    /// </summary>
    public string? ExistingFileId { get; set; }
    
    /// <summary>
    /// 现有文件名
    /// </summary>
    public string? ExistingFileName { get; set; }
    
    /// <summary>
    /// 现有文件大小
    /// </summary>
    public long ExistingFileSize { get; set; }
    
    /// <summary>
    /// 现有文件上传时间
    /// </summary>
    public DateTime ExistingFileUploadTime { get; set; }
    
    /// <summary>
    /// 建议的去重操作（skip, replace, rename）
    /// </summary>
    public string? DuplicateAction { get; set; }
}
