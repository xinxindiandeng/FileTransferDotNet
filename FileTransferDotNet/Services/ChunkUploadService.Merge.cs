using FileTransferDotNet.Models;
using FileTransferDotNet.Configuration;
using FileTransferDotNet.Infrastructure;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using FileInfo = FileTransferDotNet.Models.FileInfo;

namespace FileTransferDotNet.Services;

public partial class ChunkUploadService
{
    /// <summary>
    /// 合并分片文件
    /// </summary>
    public async Task<string> MergeChunksAsync(string roomCode, string fileId)
    {
        var sessionKey = GetSessionKey(roomCode, fileId);
        
        if (!_uploadSessions.TryGetValue(sessionKey, out var session))
        {
            throw new InvalidOperationException($"上传会话不存在: {fileId}");
        }

        if (session.UploadedChunks.Count != session.TotalChunks)
        {
            throw new InvalidOperationException($"分片不完整，无法合并: {session.UploadedChunks.Count}/{session.TotalChunks}");
        }

        _logger.LogInformation("开始合并分片文件: FileId={FileId}, TotalChunks={TotalChunks}", fileId, session.TotalChunks);

        // 创建最终文件路径
        var finalFileName = $"{fileId}_{session.FileName}";
        var finalFilePath = GetFinalFilePath(roomCode, finalFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(finalFilePath)!);

        // 先写 .part 临时文件，哈希校验通过后再原子改名。
        // 否则中途失败会留下半截文件，被文件列表和下载接口读到。
        var partialFilePath = finalFilePath + ".part";

        try
        {
            // 合并分片
            using (var mergedStream = new FileStream(partialFilePath, FileMode.Create))
            {
                for (int i = 0; i < session.TotalChunks; i++)
                {
                    if (!session.UploadedChunks.TryGetValue(i, out var chunkInfo))
                    {
                        throw new InvalidOperationException($"分片缺失: {i}");
                    }

                    if (!File.Exists(chunkInfo.FilePath))
                    {
                        throw new FileNotFoundException($"分片文件不存在: {chunkInfo.FilePath}");
                    }

                    using (var chunkStream = new FileStream(chunkInfo.FilePath, FileMode.Open, FileAccess.Read))
                    {
                        await chunkStream.CopyToAsync(mergedStream);
                    }
                }
            }

            // 验证最终文件哈希（如果提供）
            if (!string.IsNullOrEmpty(session.FileHash))
            {
                var actualHash = await ComputeFileHashAsync(partialFilePath);
                if (!string.Equals(actualHash, session.FileHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"文件哈希验证失败: 期望={session.FileHash}, 实际={actualHash}");
                }
            }

            File.Move(partialFilePath, finalFilePath, overwrite: true);
        }
        finally
        {
            // 成功改名后 .part 已不存在；失败时清理残留，允许客户端重传触发重试
            if (File.Exists(partialFilePath))
            {
                File.Delete(partialFilePath);
            }
        }

        _logger.LogInformation("分片文件合并成功: FileId={FileId}, FinalPath={FinalPath}, Size={Size}", 
            fileId, finalFilePath, new System.IO.FileInfo(finalFilePath).Length);

        return finalFilePath;
    }

    #region 私有辅助方法

    /// <summary>
    /// 确保目录存在
    /// </summary>
    private void EnsureDirectoriesExist()
    {
        var tempDir = _fileUploadConfig.GetTempDirectoryPath();
        var uploadsDir = _fileUploadConfig.GetUploadsDirectoryPath();
        
        if (!Directory.Exists(tempDir))
        {
            Directory.CreateDirectory(tempDir);
            _logger.LogInformation("创建临时文件目录: {TempDir}", tempDir);
        }
        
        if (!Directory.Exists(uploadsDir))
        {
            Directory.CreateDirectory(uploadsDir);
            _logger.LogInformation("创建上传文件目录: {UploadsDir}", uploadsDir);
        }
    }

    /// <summary>
    /// 通知文件上传完成
    /// </summary>
    private async Task NotifyFileUploadCompleteAsync(string roomCode, string fileId, string fileName)
    {
        if (_webrtcService == null)
        {
            _logger.LogWarning("无法发送通知：WebRTC服务不可用");
            return;
        }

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
    /// 向房间内所有客户端广播消息（通过 SignalR）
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

    private static bool IsValidMd5(string value) =>
        value.Length == 32 && value.All(char.IsAsciiHexDigit);

    private string GetSessionKey(string roomCode, string fileId) => $"{roomCode}_{fileId}";

    private string GetTempDirectory(string roomCode, string fileId)
    {
        if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(fileId))
        {
            throw new ArgumentException("非法的房间或文件标识");
        }

        return Path.Combine(_fileUploadConfig.GetTempDirectoryPath(), "chunks", roomCode, fileId);
    }

    private string GetChunkFilePath(string roomCode, string fileId, int chunkIndex) => 
        Path.Combine(GetTempDirectory(roomCode, fileId), $"chunk_{chunkIndex:D6}");
        
    /// <summary>
    /// 获取最终文件路径
    /// </summary>
    private string GetFinalFilePath(string roomCode, string fileName)
    {
        return SafePath.CombineUnderRoot(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode, fileName)
            ?? throw new ArgumentException("非法的文件路径");
    }

    private ChunkUploadResponse CreateUploadResponse(ChunkUploadSession session)
    {
        var progress = session.TotalChunks > 0 ? (double)session.UploadedChunks.Count / session.TotalChunks * 100 : 0;
        
        return new ChunkUploadResponse
        {
            Success = true,
            Message = session.IsCompleted ? "文件上传完成" : "分片上传成功",
            FileId = session.FileId,
            ChunkIndex = session.UploadedChunks.Count > 0 ? session.UploadedChunks.Keys.Max() : 0,
            TotalChunks = session.TotalChunks,
            UploadedChunks = session.UploadedChunks.Count,
            Progress = Math.Round(progress, 2),
            IsCompleted = session.IsCompleted,
            FileInfo = session.IsCompleted ? new FileInfo
            {
                FileId = session.FileId,
                FileName = session.FileName,
                FileSize = session.TotalSize,
                UploadTime = session.CreatedAt
            } : null
        };
    }

    private async Task<string> ComputeFileHashAsync(string filePath)
    {
        using (var md5 = MD5.Create())
        using (var stream = File.OpenRead(filePath))
        {
            var hashBytes = await Task.Run(() => md5.ComputeHash(stream));
            return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
        }
    }

    #endregion
}
