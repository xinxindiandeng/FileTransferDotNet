using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using FileTransferDotNet.Configuration;
using FileTransferDotNet.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.IO.Compression;
using System.Linq;
using FileInfo = FileTransferDotNet.Models.FileInfo;

namespace FileTransferDotNet.Controllers;

/// <summary>
/// 文件传输API控制器
/// </summary>
[ApiController]
[Route("api/files")]
public partial class FileController : ControllerBase
{
    private readonly IWebRTCService _webrtcService;
    private readonly ILogger<FileController> _logger;
    private readonly FileUploadConfiguration _fileUploadConfig;
    private readonly IChunkUploadService _chunkUploadService;
    private readonly RoomFileIndex _fileIndex;

    public FileController(IWebRTCService webrtcService, ILogger<FileController> logger, IOptions<FileUploadConfiguration> fileUploadConfig, IChunkUploadService chunkUploadService, RoomFileIndex fileIndex)
    {
        _webrtcService = webrtcService;
        _logger = logger;
        _fileUploadConfig = fileUploadConfig.Value;
        _chunkUploadService = chunkUploadService;
        _fileIndex = fileIndex;
    }

    /// <summary>
    /// 下载文件
    /// </summary>
    /// <param name="fileId">文件ID</param>
    /// <param name="roomCode">房间代码</param>
    /// <returns>文件流</returns>
    [HttpGet("download/{fileId}")]
    [ProducesResponseType(typeof(FileContentResult), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 404)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public Task<IActionResult> DownloadFile(string fileId, [FromQuery] string roomCode)
    {
        if (string.IsNullOrEmpty(fileId) || string.IsNullOrEmpty(roomCode))
        {
            return Task.FromResult<IActionResult>(BadRequest(new ErrorResponse
            {
                Success = false,
                Message = "文件ID和房间代码不能为空"
            }));
        }

        try
        {
            var filePath = SafePath.CombineUnderRoot(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode, fileId);
            if (filePath == null)
            {
                return Task.FromResult<IActionResult>(BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = "文件标识无效"
                }));
            }

            if (!System.IO.File.Exists(filePath))
            {
                return Task.FromResult<IActionResult>(NotFound(new ErrorResponse
                {
                    Success = false,
                    Message = "文件不存在或已过期"
                }));
            }

            var originalFileName = ExtractOriginalName(fileId);

            _logger.LogInformation("文件下载: {FileName} 从房间 {RoomCode}", originalFileName, roomCode);

            // PhysicalFile 直接走 sendfile/流式传输，避免把整个文件读进托管内存；
            // enableRangeProcessing 同时让浏览器具备断点/拖动续传能力。
            return Task.FromResult<IActionResult>(PhysicalFile(filePath, "application/octet-stream", originalFileName, enableRangeProcessing: true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "文件下载失败: {FileId}", fileId);
            return Task.FromResult<IActionResult>(StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "文件下载失败，请重试"
            }));
        }
    }

    /// <summary>
    /// 获取房间内的文件列表
    /// </summary>
    /// <param name="roomCode">房间代码</param>
    /// <returns>文件列表</returns>
    [HttpGet("list")]
    [ProducesResponseType(typeof(FileListResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    [ProducesResponseType(typeof(ErrorResponse), 404)]
    public ActionResult<FileListResponse> GetFileList([FromQuery] string roomCode)
    {
        if (string.IsNullOrEmpty(roomCode))
        {
            return BadRequest(new ErrorResponse
            {
                Success = false,
                Message = "房间代码不能为空"
            });
        }

        if (!SafePath.IsValidCode(roomCode))
        {
            return BadRequest(new ErrorResponse { Success = false, Message = "房间代码格式无效" });
        }

        try
        {
            // 验证房间是否存在，如果不存在则尝试重建
            var roomStatus = _webrtcService.GetRoomStatus(roomCode);
            if (!roomStatus.Success || !roomStatus.Exists)
            {
                // 尝试重新创建房间
                var recreated = _webrtcService.RecreateRoomIfNeeded(roomCode);
                if (!recreated)
                {
                    return NotFound(new ErrorResponse
                    {
                        Success = false,
                        Message = "房间不存在或已过期"
                    });
                }
                
                // 重新获取房间状态
                roomStatus = _webrtcService.GetRoomStatus(roomCode);
            }

            var uploadsDir = Path.Combine(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode);
            var files = new List<Models.FileInfo>();

            if (Directory.Exists(uploadsDir))
            {
                // .part 是分片合并中的临时文件，不能被列表/下载提前看到
                var fileInfos = new DirectoryInfo(uploadsDir).GetFiles()
                    .Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase));
                files = fileInfos.Select(f => new Models.FileInfo
                {
                    FileId = f.Name,
                    FileName = ExtractOriginalName(f.Name),
                    RelativePath = _fileIndex.Get(roomCode, f.Name) ?? string.Empty,
                    FileSize = f.Length,
                    UploadTime = f.CreationTime
                }).ToList();
            }

            return Ok(new FileListResponse
            {
                Success = true,
                RoomCode = roomCode,
                Files = files,
                TotalCount = files.Count
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取文件列表失败: {RoomCode}", roomCode);
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "获取文件列表失败，请重试"
            });
        }
    }

    /// <summary>
    /// 删除文件
    /// </summary>
    /// <param name="fileId">文件ID</param>
    /// <param name="roomCode">房间代码</param>
    /// <returns>删除结果</returns>
    [HttpDelete("delete/{fileId}")]
    [ProducesResponseType(typeof(BaseResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    [ProducesResponseType(typeof(ErrorResponse), 404)]
    public ActionResult<BaseResponse> DeleteFile(string fileId, [FromQuery] string roomCode)
    {
        if (string.IsNullOrEmpty(fileId) || string.IsNullOrEmpty(roomCode))
        {
            return BadRequest(new ErrorResponse
            {
                Success = false,
                Message = "文件ID和房间代码不能为空"
            });
        }

        try
        {
            var filePath = SafePath.CombineUnderRoot(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode, fileId);
            if (filePath == null)
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "文件标识无效" });
            }

            if (!System.IO.File.Exists(filePath))
            {
                return NotFound(new ErrorResponse
                {
                    Success = false,
                    Message = "文件不存在"
                });
            }

            System.IO.File.Delete(filePath);
            _fileIndex.Remove(roomCode, fileId);
            
            _logger.LogInformation("文件删除成功: {FileId} 从房间 {RoomCode}", fileId, roomCode);

            return Ok(new BaseResponse
            {
                Success = true,
                Message = "文件删除成功"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "文件删除失败: {FileId}", fileId);
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "文件删除失败，请重试"
            });
        }
    }

    /// <summary>
    /// 打包下载房间内全部文件；目录上传时会保留相对目录结构。
    /// </summary>
    /// <param name="roomCode">房间代码</param>
    [HttpGet("download-all")]
    [ProducesResponseType(typeof(FileStreamResult), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 404)]
    public IActionResult DownloadAll([FromQuery] string roomCode)
    {
        if (!SafePath.IsValidCode(roomCode))
        {
            return BadRequest(new ErrorResponse { Success = false, Message = "房间代码格式无效" });
        }

        var uploadsDir = Path.Combine(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode);
        if (!Directory.Exists(uploadsDir))
        {
            return NotFound(new ErrorResponse { Success = false, Message = "房间不存在或已过期" });
        }

        var files = new DirectoryInfo(uploadsDir).GetFiles()
            .Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (files.Count == 0)
        {
            return NotFound(new ErrorResponse { Success = false, Message = "房间内没有可下载的文件" });
        }

        // DeleteOnClose：ZIP 先落临时文件，响应结束后自动删除，避免整个压缩包进内存。
        var zipPath = Path.Combine(_fileUploadConfig.GetTempDirectoryPath(), $"room-{Guid.NewGuid():N}.zip");
        var zipStream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);

        try
        {
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    var directory = _fileIndex.Get(roomCode, file.Name);
                    var fileName = ExtractOriginalName(file.Name);
                    var entryName = string.IsNullOrEmpty(directory) ? fileName : $"{directory}/{fileName}";
                    entryName = MakeUniqueEntryName(usedEntryNames, entryName);

                    var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                    using var entryStream = entry.Open();
                    using var source = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                    source.CopyTo(entryStream);
                }
            }

            zipStream.Position = 0;
            _logger.LogInformation("打包下载: 房间 {RoomCode}, {Count} 个文件", roomCode, files.Count);
            return File(zipStream, "application/zip", $"{roomCode}.zip");
        }
        catch
        {
            zipStream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 同名条目（不同目录、相同文件名）加序号，避免 ZIP 内重名。
    /// </summary>
    private static string MakeUniqueEntryName(HashSet<string> used, string entryName)
    {
        if (used.Add(entryName))
        {
            return entryName;
        }

        var directory = Path.GetDirectoryName(entryName)?.Replace('\\', '/');
        var baseName = Path.GetFileNameWithoutExtension(entryName);
        var extension = Path.GetExtension(entryName);

        for (var i = 1; ; i++)
        {
            var candidate = (string.IsNullOrEmpty(directory) ? string.Empty : directory + "/") + $"{baseName} ({i}){extension}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// 从 "{哈希或GUID}_{原始文件名}" 中取出原始文件名；没有前缀时原样返回。
    /// </summary>
    private static string ExtractOriginalName(string fileId)
    {
        var index = fileId.IndexOf('_');
        return index > 0 && index < fileId.Length - 1 ? fileId[(index + 1)..] : fileId;
    }

    /// <summary>
    /// 通知文件上传完成
    /// </summary>
    private async Task NotifyFileUploadCompleteAsync(string roomCode, string fileId, string fileName)
    {
        var room = _webrtcService.GetRoom(roomCode);
        if (room == null)
        {
            _logger.LogWarning("无法发送通知：房间不存在: {RoomCode}", roomCode);
            return;
        }

        // 构造文件上传完成通知消息
        var notification = new
        {
            type = "file-uploaded",
            payload = new
            {
                fileId = fileId,
                fileName = fileName,
                roomCode = roomCode,
                uploadedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            }
        };

        // 广播给房间内所有客户端
        await BroadcastToRoomAsync(room, notification);
    }

    /// <summary>
    /// 向房间内所有客户端广播消息
    /// </summary>
    private async Task BroadcastToRoomAsync(WebRTCRoom room, object message)
    {
        var clientCount = 0;

        // 发送给发送方
        if (room.Sender?.ConnectionId != null)
        {
            try
            {
                _logger.LogInformation("准备通过 SignalR 发送消息给发送方: ConnectionId={ConnectionId}", room.Sender.ConnectionId);
                clientCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "发送消息给发送方失败");
            }
        }

        // 发送给接收方
        if (room.Receiver?.ConnectionId != null)
        {
            try
            {
                _logger.LogInformation("准备通过 SignalR 发送消息给接收方: ConnectionId={ConnectionId}", room.Receiver.ConnectionId);
                clientCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "发送消息给接收方失败");
            }
        }

        _logger.LogInformation("已广播消息给房间 {RoomCode} 的 {ClientCount} 个客户端", room.Code, clientCount);
    }

    /// <summary>
    /// 发送消息给客户端（通过 SignalR）
    /// </summary>
    private async Task SendSignalRMessageAsync(string connectionId, object message)
    {
        _logger.LogInformation("准备通过 SignalR 发送消息: ConnectionId={ConnectionId}", connectionId);
    }
}
