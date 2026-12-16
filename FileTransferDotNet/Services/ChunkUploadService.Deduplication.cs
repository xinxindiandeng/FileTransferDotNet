using FileTransferDotNet.Models;
using FileTransferDotNet.Configuration;
using FileTransferDotNet.Infrastructure;
using Microsoft.Extensions.Options;
using FileInfo = FileTransferDotNet.Models.FileInfo;

namespace FileTransferDotNet.Services;

public partial class ChunkUploadService
{
    /// <summary>
    /// 检查文件是否已存在（基于哈希值去重）
    /// </summary>
    public async Task<FileDeduplicationResult> CheckFileExistsAsync(string roomCode, string? fileHash, string fileName, long fileSize)
    {
        try
        {
            if (!SafePath.IsValidCode(roomCode))
            {
                return new FileDeduplicationResult { Success = false, Message = "取件码格式无效", FileExists = false };
            }

            fileName = SafePath.SanitizeFileName(fileName);
            if (!string.IsNullOrEmpty(fileHash) && !IsValidMd5(fileHash))
            {
                return new FileDeduplicationResult { Success = false, Message = "文件哈希格式无效", FileExists = false };
            }

            _logger.LogInformation("检查文件是否存在: RoomCode={RoomCode}, FileHash={FileHash}, FileName={FileName}", 
                roomCode, fileHash, fileName);

            // 验证房间是否存在
            var roomStatus = _webrtcService.GetRoomStatus(roomCode);
            if (!roomStatus.Success || !roomStatus.Exists)
            {
                return new FileDeduplicationResult
                {
                    Success = false,
                    Message = "房间不存在或已过期",
                    FileExists = false
                };
            }

            var uploadsDir = _fileUploadConfig.GetUploadsDirectoryPath();
            // roomCode 已在方法开头校验为纯字母数字，这里直接拼接是安全的。
            var roomDir = Path.Combine(uploadsDir, roomCode);
            
            if (!Directory.Exists(roomDir))
            {
                return new FileDeduplicationResult
                {
                    Success = true,
                    Message = "文件不存在",
                    FileExists = false
                };
            }

            // 1. 快速检查：如果提供了Hash，直接检查对应的目标文件路径是否存在
            // 因为我们将Hash作为ID，所以文件名应该是 {Hash}_{FileName}
            if (!string.IsNullOrEmpty(fileHash))
            {
                var targetFileName = $"{fileHash.ToLowerInvariant()}_{fileName}";
                var targetFilePath = SafePath.CombineUnderRoot(uploadsDir, roomCode, targetFileName);

                if (targetFilePath != null && File.Exists(targetFilePath))
                {
                    var fileInfo = new System.IO.FileInfo(targetFilePath);
                    if (fileInfo.Length == fileSize)
                    {
                         _logger.LogInformation("发现重复文件(精确匹配): Path={Path}", targetFilePath);
                        return new FileDeduplicationResult
                        {
                            Success = true,
                            Message = "文件已存在",
                            FileExists = true,
                            ExistingFileId = targetFileName,
                            ExistingFileName = fileName,
                            ExistingFileSize = fileInfo.Length,
                            ExistingFileUploadTime = fileInfo.CreationTime,
                            DuplicateAction = "skip"
                        };
                    }
                }
            }

            // 2. 遍历检查（兼容旧文件或不同文件名的同内容文件）
            var files = Directory.GetFiles(roomDir);
            foreach (var filePath in files)
            {
                var fileInfo = new System.IO.FileInfo(filePath);
                
                // 快速检查：文件大小是否匹配
                if (fileInfo.Length != fileSize)
                {
                    continue;
                }

                // 提取原始文件名
                var existingFileName = Path.GetFileName(filePath);
                var originalFileName = existingFileName;
                
                // 尝试分离 FileId 和 原始文件名
                // FileId (GUID "N" format OR Hash) is 32 chars + '_' = 33 chars
                string existingIdPrefix = "";
                
                if (existingFileName.Length > 33 && existingFileName[32] == '_')
                {
                    existingIdPrefix = existingFileName.Substring(0, 32);
                    originalFileName = existingFileName.Substring(33);
                }
                // 兼容旧格式 (GUID "D" format) 36 chars + '_' = 37 chars
                else if (existingFileName.Length > 37 && existingFileName[36] == '_')
                {
                    existingIdPrefix = existingFileName.Substring(0, 36);
                    originalFileName = existingFileName.Substring(37);
                }

                // 如果提供了哈希，则进行哈希检查
                if (!string.IsNullOrEmpty(fileHash))
                {
                    // 只有前缀相同才算同一个文件：客户端已给出哈希，同名同大小但内容不同
                    // （改过的照片、重新导出的文档）必须重新上传，不能当成秒传把旧文件返回。
                    if (string.Equals(existingIdPrefix, fileHash, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation("发现重复文件(Hash前缀匹配): ExistingFile={ExistingFile}", existingFileName);
                        return new FileDeduplicationResult
                        {
                            Success = true,
                            Message = "文件已存在",
                            FileExists = true,
                            ExistingFileId = existingFileName,
                            ExistingFileName = originalFileName,
                            ExistingFileSize = fileInfo.Length,
                            ExistingFileUploadTime = fileInfo.CreationTime,
                            DuplicateAction = "skip"
                        };
                    }
                }
                // 如果未提供哈希，则进行文件名和大小检查（弱一致性）
                else
                {
                    // 必须同时满足文件名相同且大小相同
                    if (string.Equals(originalFileName, fileName, StringComparison.OrdinalIgnoreCase) && 
                        fileInfo.Length == fileSize)
                    {
                        _logger.LogInformation("发现重复文件(Name+Size): ExistingFile={ExistingFile}, Name={Name}, Size={Size}", 
                            existingFileName, fileName, fileSize);

                        return new FileDeduplicationResult
                        {
                            Success = true,
                            Message = "文件已存在(基于文件名和大小)",
                            FileExists = true,
                            ExistingFileId = existingFileName,
                            ExistingFileName = originalFileName,
                            ExistingFileSize = fileInfo.Length,
                            ExistingFileUploadTime = fileInfo.CreationTime,
                            DuplicateAction = "skip"
                        };
                    }
                }
            }

            return new FileDeduplicationResult
            {
                Success = true,
                Message = "文件不存在",
                FileExists = false
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检查文件去重失败: RoomCode={RoomCode}, FileHash={FileHash}", roomCode, fileHash);
            return new FileDeduplicationResult
            {
                Success = false,
                Message = $"检查文件失败: {ex.Message}",
                FileExists = false
            };
        }
    }
}
