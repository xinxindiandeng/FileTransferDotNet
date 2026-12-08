using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using FileTransferDotNet.Configuration;
using FileTransferDotNet.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Linq;
using FileInfo = FileTransferDotNet.Models.FileInfo;

namespace FileTransferDotNet.Controllers;

public partial class FileController
{
    #region 分片上传API

    /// <summary>
    /// 上传文件分片
    /// </summary>
    /// <returns>上传结果</returns>
    [HttpPost("upload-chunk")]
    [DisableRequestSizeLimit]
    [ProducesResponseType(typeof(ChunkUploadResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public async Task<IActionResult> UploadChunk()
    {
        try
        {
            var form = await Request.ReadFormAsync();
            
            // 解析表单数据
            var chunk = form.Files.FirstOrDefault();
            var roomCode = form["roomCode"].FirstOrDefault();
            var fileId = form["fileId"].FirstOrDefault();
            var fileName = form["fileName"].FirstOrDefault();
            var chunkIndexStr = form["chunkIndex"].FirstOrDefault();
            var totalChunksStr = form["totalChunks"].FirstOrDefault();
            var chunkSizeStr = form["chunkSize"].FirstOrDefault();
            var totalSizeStr = form["totalSize"].FirstOrDefault();
            var chunkHash = form["chunkHash"].FirstOrDefault();
            var fileHash = form["fileHash"].FirstOrDefault();
            
            _logger.LogInformation("收到分片上传请求: FileId={FileId}, ChunkIndex={ChunkIndex}, ChunkSize={ChunkSize}", 
                fileId, chunkIndexStr, chunk?.Length);

            // 验证参数
            if (chunk == null || chunk.Length == 0)
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "分片数据为空" });
            }
            
            if (string.IsNullOrEmpty(roomCode) || string.IsNullOrEmpty(fileId) || string.IsNullOrEmpty(fileName))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "缺少必要参数" });
            }

            if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(fileId))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "参数格式无效" });
            }

            if (!int.TryParse(chunkIndexStr, out var chunkIndex) || 
                !int.TryParse(totalChunksStr, out var totalChunks) ||
                !long.TryParse(chunkSizeStr, out var chunkSize) ||
                !long.TryParse(totalSizeStr, out var totalSize))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "参数格式错误" });
            }

            var request = new ChunkUploadRequest
            {
                Chunk = chunk,
                RoomCode = roomCode,
                FileId = fileId,
                FileName = fileName,
                ChunkIndex = chunkIndex,
                TotalChunks = totalChunks,
                ChunkSize = chunkSize,
                TotalSize = totalSize,
                ChunkHash = chunkHash ?? string.Empty,
                FileHash = fileHash
            };

            var result = await _chunkUploadService.UploadChunkAsync(request);
            
            _logger.LogInformation("分片上传成功: FileId={FileId}, Progress={Progress}%", fileId, result.Progress);
            
            return Ok(result);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "分片上传被拒绝");
            return BadRequest(new ErrorResponse { Success = false, Message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "分片上传失败");
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "分片上传失败，请重试"
            });
        }
    }

    /// <summary>
    /// 查询上传状态
    /// </summary>
    /// <param name="roomCode">房间代码</param>
    /// <param name="fileId">文件ID</param>
    /// <returns>上传状态</returns>
    [HttpGet("upload-status")]
    [ProducesResponseType(typeof(UploadStatusResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public async Task<IActionResult> GetUploadStatus([FromQuery] string roomCode, [FromQuery] string fileId)
    {
        try
        {
            if (string.IsNullOrEmpty(roomCode) || string.IsNullOrEmpty(fileId))
            {
                return BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = "房间代码和文件ID不能为空"
                });
            }

            if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(fileId))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "参数格式无效" });
            }

            var status = await _chunkUploadService.GetUploadStatusAsync(roomCode, fileId);
            return Ok(status);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return NotFound(new ErrorResponse { Success = false, Message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "查询上传状态失败: RoomCode={RoomCode}, FileId={FileId}", roomCode, fileId);
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "查询上传状态失败，请重试"
            });
        }
    }

    /// <summary>
    /// 清理上传会话
    /// </summary>
    /// <param name="roomCode">房间代码</param>
    /// <param name="fileId">文件ID</param>
    /// <returns>清理结果</returns>
    [HttpDelete("cleanup-upload/{fileId}")]
    [ProducesResponseType(typeof(BaseResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public async Task<IActionResult> CleanupUpload(string fileId, [FromQuery] string roomCode)
    {
        try
        {
            if (string.IsNullOrEmpty(roomCode) || string.IsNullOrEmpty(fileId))
            {
                return BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = "房间代码和文件ID不能为空"
                });
            }

            if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(fileId))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "参数格式无效" });
            }

            await _chunkUploadService.CleanupUploadSessionAsync(roomCode, fileId);
            
            return Ok(new BaseResponse
            {
                Success = true,
                Message = "上传会话清理成功"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清理上传会话失败: RoomCode={RoomCode}, FileId={FileId}", roomCode, fileId);
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "清理上传会话失败，请重试"
            });
        }
    }

    #endregion
}
