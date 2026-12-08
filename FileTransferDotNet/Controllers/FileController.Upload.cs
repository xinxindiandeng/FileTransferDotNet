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
    /// <summary>
    /// 上传文件到服务器（用于中转）
    /// </summary>
    /// <returns>上传结果</returns>
    /// <remarks>
    /// 示例请求：
    /// POST /api/files/upload
    /// Content-Type: multipart/form-data
    /// 
    /// 表单数据：
    /// - file: [选择文件]
    /// - roomCode: "ABC123"
    /// </remarks>
    [HttpPost("upload")]
    [ApiExplorerSettings(IgnoreApi = true)] // 在 Swagger 中隐藏此 API
    [DisableRequestSizeLimit] // 禁用请求大小限制
    public async Task<IActionResult> UploadFile()
    {
        try
        {
            var form = await Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            var roomCode = form["roomCode"].FirstOrDefault();
            
            _logger.LogInformation("收到文件上传请求: 文件={FileName}, 大小={FileSize} bytes ({FileSizeMB} MB), 房间码={RoomCode}", 
                file?.FileName ?? "null", file?.Length ?? 0, 
                Math.Round((file?.Length ?? 0) / (1024.0 * 1024.0), 2), roomCode ?? "null");
                
            _logger.LogInformation("调试信息: file 是否为 null: {FileIsNull}, roomCode 是否为 null/empty: {RoomCodeIsNullOrEmpty}", 
                file == null, string.IsNullOrEmpty(roomCode));
                
            if (file == null || file.Length == 0)
            {
                _logger.LogWarning("文件上传失败 - 文件为空");
                return BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = "请选择要上传的文件"
                });
            }

            // 检查文件大小（使用配置中的限制）
            if (file.Length > _fileUploadConfig.MaxFileSizeBytes)
            {
                var fileSizeMB = Math.Round(file.Length / (1024.0 * 1024.0), 2);
                _logger.LogWarning("文件上传失败 - 文件过大: {FileName}, 大小: {FileSizeMB} MB, 限制: {MaxSizeMB} MB", 
                    file.FileName, fileSizeMB, _fileUploadConfig.MaxFileSizeMB);
                return BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = $"文件过大，最大支持 {_fileUploadConfig.MaxFileSizeMB}MB，当前文件大小：{fileSizeMB} MB"
                });
            }

            if (string.IsNullOrEmpty(roomCode))
            {
                _logger.LogWarning("文件上传失败 - 房间代码为空");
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

            // 浏览器会剥离路径，但恶意客户端可以直接构造 multipart，文件名同样要归一化。
            var originalFileName = SafePath.SanitizeFileName(file.FileName);
            if (!SafePath.IsValidFileName(originalFileName))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "文件名无效" });
            }

            // 目录上传（浏览器 webkitdirectory）附带相对路径，仅用于展示与打包下载
            var relativeDirectory = SafePath.NormalizeRelativeDirectory(form["relativePath"].FirstOrDefault());

        try
        {
            // 验证房间是否存在，如果不存在则尝试重建
            var roomStatus = _webrtcService.GetRoomStatus(roomCode);
            _logger.LogInformation("文件上传 - 房间状态验证: {RoomCode}, 成功: {Success}, 存在: {Exists}", 
                roomCode, roomStatus.Success, roomStatus.Exists);
                
            if (!roomStatus.Success || !roomStatus.Exists)
            {
                _logger.LogInformation("尝试重新创建房间: {RoomCode}", roomCode);
                var recreated = _webrtcService.RecreateRoomIfNeeded(roomCode);
                if (!recreated)
                {
                    _logger.LogWarning("文件上传失败 - 房间不存在: {RoomCode}, 消息: {Message}", 
                        roomCode, roomStatus.Message);
                    return BadRequest(new ErrorResponse
                    {
                        Success = false,
                        Message = $"房间不存在或已过期 ({roomStatus.Message})"
                    });
                }
                
                // 重新获取房间状态
                roomStatus = _webrtcService.GetRoomStatus(roomCode);
            }

            // 创建上传目录（统一走配置目录，避免与列表/下载读取的目录不一致）
            var uploadsDir = Path.Combine(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode);
            _logger.LogInformation("创建上传目录: {Directory}", uploadsDir);
            Directory.CreateDirectory(uploadsDir);

            // 计算文件哈希并检查去重；目录上传不做去重，否则同内容的不同目录文件会被合并
            string? fileHash = null;
            try 
            {
                if (relativeDirectory == null)
                {
                    using var stream = file.OpenReadStream();
                    fileHash = await _chunkUploadService.ComputeFileHashFromStreamAsync(stream);
                }

                if (!string.IsNullOrEmpty(fileHash))
                {
                    var dedupeResult = await _chunkUploadService.CheckFileExistsAsync(roomCode, fileHash, originalFileName, file.Length);
                    if (dedupeResult.Success && dedupeResult.FileExists && !string.IsNullOrEmpty(dedupeResult.ExistingFileId))
                    {
                        _logger.LogInformation("文件秒传成功(直接上传): {FileName}", file.FileName);
                        
                        // 尝试提取 FileId
                        var existingFullId = dedupeResult.ExistingFileId;
                        
                        // 发送通知
                        await NotifyFileUploadCompleteAsync(roomCode, existingFullId, dedupeResult.ExistingFileName ?? originalFileName);
                        
                        return Ok(new FileUploadResponse
                        {
                            Success = true,
                            Message = "文件上传成功(秒传)",
                            FileId = existingFullId,
                            FileName = dedupeResult.ExistingFileName ?? originalFileName,
                            FileSize = dedupeResult.ExistingFileSize,
                            RoomCode = roomCode
                        });
                    }
                }
            }
            catch (Exception hashEx)
            {
                _logger.LogWarning(hashEx, "计算文件哈希或检查去重失败，将继续普通上传");
            }

            // 生成安全的文件名 (优先使用Hash作为ID)
            var fileIdPrefix = !string.IsNullOrEmpty(fileHash) ? fileHash : Guid.NewGuid().ToString();
            var fileName = $"{fileIdPrefix}_{originalFileName}";
            // uploadsDir 本身已经包含 roomCode，这里从根目录重新拼接，避免出现 uploads/{code}/{code}
            var filePath = SafePath.CombineUnderRoot(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode, fileName)
                ?? throw new InvalidOperationException("非法的文件路径");
            _logger.LogInformation("文件保存路径: {FilePath}", filePath);

            // 保存文件
            try
            {
                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }
                _logger.LogInformation("文件保存成功: {FilePath}, 大小: {Size} bytes", filePath, file.Length);
            }
            catch (Exception saveEx)
            {
                _logger.LogError(saveEx, "文件保存失败: {FilePath}", filePath);
                throw new Exception($"文件保存失败: {saveEx.Message}", saveEx);
            }

            if (!string.IsNullOrEmpty(relativeDirectory))
            {
                _fileIndex.Set(roomCode, fileName, relativeDirectory);
            }

            _logger.LogInformation("文件上传成功: {FileName} ({Size} bytes) 到房间 {RoomCode}", 
                originalFileName, file.Length, roomCode);

            // 🔥 关键修复：直接上传成功后也要发送WebSocket通知
            try
            {
                await NotifyFileUploadCompleteAsync(roomCode, fileName, originalFileName);
                _logger.LogInformation("已发送直接上传完成通知: {FileName}", originalFileName);
            }
            catch (Exception notifyEx)
            {
                _logger.LogError(notifyEx, "发送直接上传完成通知失败: {FileName}", file.FileName);
                // 不影响上传流程
            }

            return Ok(new FileUploadResponse
            {
                Success = true,
                Message = "文件上传成功",
                FileId = fileName,
                FileName = originalFileName,
                FileSize = file.Length,
                RoomCode = roomCode
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "文件上传失败: {FileName}", file?.FileName ?? "unknown");
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "文件上传失败，请重试"
            });
        }
        }
        catch (Exception outerEx)
        {
            _logger.LogError(outerEx, "文件上传请求处理失败");
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "文件上传失败，请重试"
            });
        }
    }

    #region 分片上传API

    /// <summary>
    /// 开始分片上传会话
    /// </summary>
    /// <param name="roomCode">房间代码</param>
    /// <param name="fileName">文件名</param>
    /// <param name="totalSize">文件总大小</param>
    /// <param name="chunkSize">分片大小（可选，默认 2MB）</param>
    /// <param name="fileHash">文件MD5哈希值（可选）</param>
    /// <param name="relativePath">目录上传时的相对路径（可选，如 "photos/2024/a.jpg"）</param>
    /// <returns>上传会话信息</returns>
    [HttpPost("start-chunk-upload")]
    [ProducesResponseType(typeof(ChunkUploadSession), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public async Task<IActionResult> StartChunkUpload(
        [FromForm] string roomCode,
        [FromForm] string fileName, 
        [FromForm] long totalSize,
        [FromForm] long chunkSize = 2 * 1024 * 1024, // 2MB 默认
        [FromForm] string? fileHash = null,
        [FromForm] string? relativePath = null)
    {
        try
        {
            _logger.LogInformation("开始分片上传: 房间={RoomCode}, 文件={FileName}, 大小={TotalSize}, 分片大小={ChunkSize}", 
                roomCode, fileName, totalSize, chunkSize);

            if (string.IsNullOrEmpty(roomCode) || string.IsNullOrEmpty(fileName) || totalSize <= 0)
            {
                return BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = "参数无效：房间代码、文件名不能为空，文件大小必须大于0"
                });
            }

            if (!SafePath.IsValidCode(roomCode))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "房间代码格式无效" });
            }

            fileName = SafePath.SanitizeFileName(fileName);
            if (!SafePath.IsValidFileName(fileName))
            {
                return BadRequest(new ErrorResponse { Success = false, Message = "文件名无效" });
            }

            // 目录上传：保留相对目录，并关闭内容去重，避免不同目录下的同名/同内容文件被合并
            var relativeDirectory = SafePath.NormalizeRelativeDirectory(relativePath);
            if (relativeDirectory != null)
            {
                fileHash = null;
            }

            // 分片大小由客户端上报，夹在合理区间内，避免 0 导致的除零和超大分片缓冲区。
            chunkSize = Math.Clamp(chunkSize <= 0 ? 2 * 1024 * 1024 : chunkSize, 64 * 1024, 8 * 1024 * 1024);

            // 检查文件大小限制
            if (totalSize > _fileUploadConfig.MaxFileSizeBytes)
            {
                var fileSizeMB = Math.Round(totalSize / (1024.0 * 1024.0), 2);
                return BadRequest(new ErrorResponse
                {
                    Success = false,
                    Message = $"文件过大，最大支持 {_fileUploadConfig.MaxFileSizeMB}MB，当前文件大小：{fileSizeMB} MB"
                });
            }

            // 计算分片数量
            var totalChunks = (int)Math.Ceiling((double)totalSize / chunkSize);

            // 检查文件是否已存在（去重）
            try 
            {
                var dedupeResult = relativeDirectory == null
                    ? await _chunkUploadService.CheckFileExistsAsync(roomCode, fileHash, fileName, totalSize)
                    : new FileDeduplicationResult { Success = true, FileExists = false };
                if (dedupeResult.Success && dedupeResult.FileExists && !string.IsNullOrEmpty(dedupeResult.ExistingFileId))
                {
                    _logger.LogInformation("文件秒传成功: RoomCode={RoomCode}, FileName={FileName}, ExistingFile={ExistingFile}", 
                        roomCode, fileName, dedupeResult.ExistingFileId);
                    
                    // 提取 GUID (假设格式为 GUID_Name)
                    var existingFullId = dedupeResult.ExistingFileId;
                    var fileGuid = existingFullId;
                    
                    // 尝试提取 GUID (N format 32 chars + _)
                    if (existingFullId.Length > 33 && existingFullId[32] == '_')
                    {
                        fileGuid = existingFullId.Substring(0, 32);
                    }
                    // 兼容 D format 36 chars + _
                    else if (existingFullId.Length > 37 && existingFullId[36] == '_')
                    {
                        fileGuid = existingFullId.Substring(0, 36);
                    }
                    
                    // 发送上传完成通知
                    await NotifyFileUploadCompleteAsync(roomCode, fileGuid, dedupeResult.ExistingFileName ?? fileName);
                    
                    // 返回已完成的会话
                    return Ok(new ChunkUploadSession
                    {
                        FileId = fileGuid,
                        RoomCode = roomCode,
                        FileName = dedupeResult.ExistingFileName ?? fileName,
                        TotalSize = totalSize,
                        TotalChunks = totalChunks,
                        ChunkSize = chunkSize,
                        FileHash = fileHash,
                        IsCompleted = true,
                        CreatedAt = dedupeResult.ExistingFileUploadTime,
                        LastUpdatedAt = DateTime.UtcNow,
                        FinalFilePath = SafePath.CombineUnderRoot(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode, existingFullId)
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "文件去重检查失败，将继续普通上传: {FileName}", fileName);
            }
            
            var session = await _chunkUploadService.StartUploadSessionAsync(roomCode, fileName, totalSize, totalChunks, chunkSize, fileHash);

            if (relativeDirectory != null)
            {
                // 合并后的落盘名与 MergeChunksAsync 保持一致：{fileId}_{fileName}
                _fileIndex.Set(roomCode, $"{session.FileId}_{fileName}", relativeDirectory);
            }
            
            _logger.LogInformation("分片上传会话创建成功: FileId={FileId}, TotalChunks={TotalChunks}", session.FileId, totalChunks);
            
            return Ok(session);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "开始分片上传参数无效: {FileName}", fileName);
            return BadRequest(new ErrorResponse { Success = false, Message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "开始分片上传会话失败: {FileName}", fileName);
            return BadRequest(new ErrorResponse { Success = false, Message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "开始分片上传失败: {FileName}", fileName);
            return StatusCode(500, new ErrorResponse
            {
                Success = false,
                Message = "开始分片上传失败，请重试"
            });
        }
    }

    #endregion
}
