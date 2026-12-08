using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using FileTransferDotNet.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace FileTransferDotNet.Controllers;

/// <summary>
/// 房间管理API控制器
/// </summary>
[ApiController]
[Route("api")]
public class RoomController : ControllerBase
{
    private readonly IWebRTCService _webrtcService;
    private readonly ILogger<RoomController> _logger;
    private readonly IConfiguration _configuration;

    public RoomController(IWebRTCService webrtcService, ILogger<RoomController> logger, IConfiguration configuration)
    {
        _webrtcService = webrtcService;
        _logger = logger;
        _configuration = configuration;
    }

    /// <summary>
    /// 创建新房间
    /// </summary>
    [HttpPost("create-room")]
    [EnableRateLimiting("create-room")]
    public ActionResult<CreateRoomResponse> CreateRoom()
    {
        try
        {
            var code = _webrtcService.CreateNewRoom();
            _logger.LogInformation("创建房间成功: {Code}", code);

            // 返回房间的真实有效期，避免客户端拿到 0 小时
            var expirationHours = _configuration.GetValue<int>("RoomSettings:RoomExpirationHours", 24);

            return Ok(new CreateRoomResponse
            {
                Success = true,
                RoomCode = code,
                ExpirationHours = expirationHours,
                Message = $"房间创建成功，有效期{expirationHours}小时"
            });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("创建房间被拒绝: {Message}", ex.Message);
            return StatusCode(429, new ErrorResponse
            {
                Success = false,
                Message = ex.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建房间失败");
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "服务器内部错误"
            });
        }
    }

    /// <summary>
    /// 获取房间状态
    /// </summary>
    [HttpGet("room-info")]
    public ActionResult<RoomStatus> GetRoomInfo([FromQuery] string code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return BadRequest(new ErrorResponse
            {
                Success = false,
                Message = "缺少房间代码"
            });
        }

        if (!SafePath.IsValidCode(code))
        {
            return BadRequest(new ErrorResponse { Success = false, Message = "房间代码格式无效" });
        }

        try
        {
            // 尝试重建房间（如果已过期）
            _webrtcService.RecreateRoomIfNeeded(code);
            
            var status = _webrtcService.GetRoomStatus(code);
            return Ok(status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取房间状态失败: {Code}", code);
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "服务器内部错误"
            });
        }
    }

    /// <summary>
    /// 获取WebRTC房间状态
    /// </summary>
    [HttpGet("webrtc-room-status")]
    public ActionResult<RoomStatus> GetWebRTCRoomStatus([FromQuery] string code)
    {
        return GetRoomInfo(code);
    }
}