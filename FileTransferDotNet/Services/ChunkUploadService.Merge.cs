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
            using (var mergedStream = new FileStream(partialFilePath, FileMode.Create, FileAccess.Write, FileShare.None, FileBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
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

                    using (var chunkStream = new FileStream(chunkInfo.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        await chunkStream.CopyToAsync(mergedStream, FileBufferSize);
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

        // 分片已经合并进最终文件，立刻释放临时目录，否则同一文件会占双份磁盘直到会话过期。
        TryDeleteChunkDirectory(roomCode, fileId);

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
    /// 校验 32 位十六进制 MD5
    /// </summary>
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
    /// 删除会话的临时分片目录；目录不存在或正被占用时只告警，不影响主流程。
    /// </summary>
    private void TryDeleteChunkDirectory(string roomCode, string fileId)
    {
        var tempDir = GetTempDirectory(roomCode, fileId);
        if (!Directory.Exists(tempDir))
        {
            return;
        }

        try
        {
            Directory.Delete(tempDir, true);
            _logger.LogInformation("临时分片目录已删除: {TempDir}", tempDir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除临时分片目录失败: {TempDir}", tempDir);
        }
    }
        
    /// <summary>
    /// 获取最终文件路径
    /// </summary>
    private string GetFinalFilePath(string roomCode, string fileName)
    {
        return SafePath.CombineUnderRoot(_fileUploadConfig.GetUploadsDirectoryPath(), roomCode, fileName)
            ?? throw new ArgumentException("非法的文件路径");
    }

    private ChunkUploadResponse CreateUploadResponse(ChunkUploadSession session, int chunkIndex)
    {
        var progress = session.TotalChunks > 0 ? (double)session.UploadedChunks.Count / session.TotalChunks * 100 : 0;
        
        return new ChunkUploadResponse
        {
            Success = true,
            Message = session.IsCompleted ? "文件上传完成" : "分片上传成功",
            FileId = session.FileId,
            // 直接回本次分片索引：Keys.Max() 是 O(分片数)，放进每个分片的响应里就是 O(n²)
            ChunkIndex = chunkIndex,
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
        // 复用流式哈希实现，避免两套 MD5 代码各写一遍
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ComputeFileHashFromStreamAsync(stream);
    }

    #endregion
}
