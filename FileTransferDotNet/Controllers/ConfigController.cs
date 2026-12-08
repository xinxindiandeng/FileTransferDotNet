using FileTransferDotNet.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace FileTransferDotNet.Controllers;

/// <summary>
/// 配置信息API控制器
/// </summary>
[ApiController]
[Route("api/config")]
public class ConfigController : ControllerBase
{
    private readonly FileUploadConfiguration _fileUploadConfig;
    private readonly IConfiguration _configuration;

    public ConfigController(IOptions<FileUploadConfiguration> fileUploadConfig, IConfiguration configuration)
    {
        _fileUploadConfig = fileUploadConfig.Value;
        _configuration = configuration;
    }

    /// <summary>
    /// 获取文件上传配置
    /// </summary>
    /// <returns>文件上传配置信息</returns>
    [HttpGet("file-upload")]
    [ProducesResponseType(typeof(FileUploadConfigResponse), 200)]
    public ActionResult<FileUploadConfigResponse> GetFileUploadConfig()
    {
        return Ok(new FileUploadConfigResponse
        {
            MaxFileSizeMB = _fileUploadConfig.MaxFileSizeMB,
            MaxFileSizeBytes = _fileUploadConfig.MaxFileSizeBytes,
            MaxRequestTimeoutMinutes = _fileUploadConfig.MaxRequestTimeoutMinutes,
            BufferSizeKB = _fileUploadConfig.BufferSizeKB
        });
    }

    /// <summary>
    /// 获取房间配置
    /// </summary>
    /// <returns>房间配置信息</returns>
    [HttpGet("room")]
    [ProducesResponseType(typeof(RoomConfigResponse), 200)]
    public ActionResult<RoomConfigResponse> GetRoomConfig()
    {
        return Ok(new RoomConfigResponse
        {
            RoomExpirationHours = _configuration.GetValue<int>("RoomSettings:RoomExpirationHours", 24),
            EmptyRoomCleanupMinutes = _configuration.GetValue<int>("RoomSettings:EmptyRoomCleanupMinutes", 5)
        });
    }
    /// <summary>
    /// 获取 WebRTC ICE 服务器配置（STUN/TURN）
    /// </summary>
    /// <returns>可直接传给 RTCPeerConnection 的 iceServers 数组</returns>
    [HttpGet("ice-servers")]
    [ProducesResponseType(typeof(List<IceServerConfig>), 200)]
    public ActionResult<List<IceServerConfig>> GetIceServers()
    {
        var servers = _configuration.GetSection("IceServers:Servers").Get<List<IceServerConfig>>();

        // 配置缺失时回退到公共 STUN，保证桌面共享至少能尝试直连
        return Ok(servers is { Count: > 0 }
            ? servers
            : new List<IceServerConfig> { new() { Urls = { "stun:stun.l.google.com:19302" } } });
    }
}

/// <summary>
/// 文件上传配置响应
/// </summary>
public class FileUploadConfigResponse
{
    /// <summary>
    /// 最大文件大小（MB）
    /// </summary>
    public int MaxFileSizeMB { get; set; }

    /// <summary>
    /// 最大文件大小（字节）
    /// </summary>
    public long MaxFileSizeBytes { get; set; }

    /// <summary>
    /// 请求超时时间（分钟）
    /// </summary>
    public int MaxRequestTimeoutMinutes { get; set; }

    /// <summary>
    /// 缓冲区大小（KB）
    /// </summary>
    public int BufferSizeKB { get; set; }
}

/// <summary>
/// 房间配置响应
/// </summary>
public class RoomConfigResponse
{
    /// <summary>
    /// 房间过期时间（小时）
    /// </summary>
    public int RoomExpirationHours { get; set; }

    /// <summary>
    /// 空房间清理间隔（分钟）
    /// </summary>
    public int EmptyRoomCleanupMinutes { get; set; }
}

/// <summary>
/// WebRTC ICE 服务器配置
/// </summary>
public class IceServerConfig
{
    /// <summary>
    /// ICE 地址列表，如 stun:host:19302、turn:host:3478
    /// </summary>
    public List<string> Urls { get; set; } = new();

    /// <summary>
    /// TURN 用户名（STUN 不需要）
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// TURN 密码（STUN 不需要）
    /// </summary>
    public string? Credential { get; set; }
}