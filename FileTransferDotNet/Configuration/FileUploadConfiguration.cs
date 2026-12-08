namespace FileTransferDotNet.Configuration;

/// <summary>
/// 文件上传配置
/// </summary>
public class FileUploadConfiguration
{
    /// <summary>
    /// 配置节名称
    /// </summary>
    public const string SectionName = "FileUpload";

    /// <summary>
    /// 单个文件最大大小（MB）
    /// </summary>
    public int MaxFileSizeMB { get; set; } = 500;

    /// <summary>
    /// 请求超时时间（分钟）
    /// </summary>
    public int MaxRequestTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// 缓冲区大小（KB）
    /// </summary>
    public int BufferSizeKB { get; set; } = 64;
    
    /// <summary>
    /// 临时文件目录路径（相对或绝对路径）
    /// 如果为空，则使用程序运行目录下的temp文件夹
    /// </summary>
    public string TempDirectory { get; set; } = string.Empty;
    
    /// <summary>
    /// 上传文件存储目录路径（相对或绝对路径）
    /// 如果为空，则使用程序运行目录下的uploads文件夹
    /// </summary>
    public string UploadsDirectory { get; set; } = string.Empty;
    
    /// <summary>
    /// 获取最大文件大小（字节）
    /// </summary>
    public long MaxFileSizeBytes => (long)MaxFileSizeMB * 1024 * 1024;

    /// <summary>
    /// 获取缓冲区大小（字节）
    /// </summary>
    public int BufferSizeBytes => BufferSizeKB * 1024;
    
    /// <summary>
    /// 获取请求超时时间
    /// </summary>
    public TimeSpan RequestTimeout => TimeSpan.FromMinutes(MaxRequestTimeoutMinutes);
    
    /// <summary>
    /// 获取临时文件目录的绝对路径
    /// </summary>
    public string GetTempDirectoryPath()
    {
        if (string.IsNullOrWhiteSpace(TempDirectory))
        {
            return Path.Combine(AppContext.BaseDirectory, "temp");
        }
        
        return Path.IsPathRooted(TempDirectory) 
            ? TempDirectory 
            : Path.Combine(AppContext.BaseDirectory, TempDirectory);
    }
    
    /// <summary>
    /// 获取上传文件目录的绝对路径
    /// </summary>
    public string GetUploadsDirectoryPath()
    {
        if (string.IsNullOrWhiteSpace(UploadsDirectory))
        {
            return Path.Combine(AppContext.BaseDirectory, "uploads");
        }
        
        return Path.IsPathRooted(UploadsDirectory) 
            ? UploadsDirectory 
            : Path.Combine(AppContext.BaseDirectory, UploadsDirectory);
    }
}
