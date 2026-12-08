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
                    // 优化：如果文件名以哈希开头，直接判定为匹配，无需读取文件内容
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

                    // 只有当哈希前缀不匹配（可能是旧GUID文件），且我们确实需要强一致性检查时，才计算文件Hash
                    // 但考虑到性能，如果文件名和大小都匹配，我们也可以认为它是同一个文件（弱一致性）
                    // 为了解决用户反馈的"去重不生效"问题，我们主要依赖上面的"Hash前缀匹配"和下面的"文件名+大小匹配"
                    
                    // 如果文件名相同且大小相同，即使前缀不同（旧数据），也认为是同一个文件
                    if (string.Equals(originalFileName, fileName, StringComparison.OrdinalIgnoreCase))
                    {
                         // 这里可以选做：计算Hash确认，或者直接返回
                         // 为了性能，且满足用户场景（同名同文件），直接返回
                         _logger.LogInformation("发现重复文件(文件名+大小匹配): ExistingFile={ExistingFile}", existingFileName);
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
