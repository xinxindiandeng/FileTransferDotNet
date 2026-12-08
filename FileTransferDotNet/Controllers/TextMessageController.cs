using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using FileTransferDotNet.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json;

namespace FileTransferDotNet.Controllers;

/// <summary>
/// 文本消息传输API控制器
/// </summary>
[ApiController]
[Route("api/text")]
public class TextMessageController : ControllerBase
{
    private readonly IWebRTCService _webrtcService;
    private readonly ILogger<TextMessageController> _logger;
    private readonly IConfiguration _configuration;

    public TextMessageController(IWebRTCService webrtcService, ILogger<TextMessageController> logger, IConfiguration configuration)
    {
        _webrtcService = webrtcService;
        _logger = logger;
        _configuration = configuration;
    }

    /// <summary>
    /// 创建文本消息房间
    /// </summary>
    /// <param name="request">房间创建请求</param>
    /// <returns>创建结果</returns>
    [HttpPost("create-room")]
    [EnableRateLimiting("create-room")]
    public ActionResult<CreateRoomResponse> CreateTextRoom([FromBody] CreateRoomRequest? request = null)
    {
        try
        {
            // 房间有效期由 WebRTCService 统一从 RoomSettings 读取，响应必须与实际一致
            var expirationHours = _configuration.GetValue<int>("RoomSettings:RoomExpirationHours", 24);
            var code = _webrtcService.CreateNewRoom();
            _logger.LogInformation("创建文本消息房间成功: {Code}, 过期时间: {ExpirationHours}小时", code, expirationHours);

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
            _logger.LogWarning("创建文本消息房间被拒绝: {Message}", ex.Message);
            return StatusCode(429, new ErrorResponse
            {
                Success = false,
                Message = ex.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建文本消息房间失败");
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "服务器内部错误"
            });
        }
    }

    /// <summary>
    /// 检查房间状态
    /// </summary>
    /// <param name="roomCode">房间代码</param>
    /// <returns>房间状态信息</returns>
    [HttpGet("room/check")]
    public ActionResult<RoomCheckResponse> CheckRoom([FromQuery(Name = "code")] string roomCode)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(roomCode))
            {
                return BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = "房间代码不能为空"
                });
            }



            // 检查房间状态
            var roomStatus = _webrtcService.GetRoomStatus(roomCode);
            
            if (!roomStatus.Exists)
            {
                return NotFound(new RoomCheckResponse
                {
                    Success = false,
                    RoomCode = roomCode,
                    Exists = false,
                    Message = "房间不存在或已过期"
                });
            }
            
            return Ok(new RoomCheckResponse
            {
                Success = true,
                RoomCode = roomCode,
                Exists = roomStatus.Exists,
                ExpirationTime = roomStatus.ExpiresAt,
                Message = "房间存在且有效"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检查房间状态失败: 房间={RoomCode}", roomCode);
            return StatusCode(500, new RoomCheckResponse
            {
                Success = false,
                RoomCode = roomCode,
                Exists = false,
                Message = "服务器内部错误"
            });
        }
    }

}
