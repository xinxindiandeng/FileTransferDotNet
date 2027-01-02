using FileTransferDotNet.Models;
using FileTransferDotNet.Configuration;
using FileTransferDotNet.Infrastructure;
using Microsoft.Extensions.Options;
using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using FileInfo = FileTransferDotNet.Models.FileInfo;

namespace FileTransferDotNet.Services;

/// <summary>
/// 分片上传服务接口
/// </summary>
public interface IChunkUploadService
{
    /// <summary>
    /// 开始分片上传会话
    /// </summary>
    Task<ChunkUploadSession> StartUploadSessionAsync(string roomCode, string fileName, long totalSize, int totalChunks, long chunkSize, string? fileHash = null);
    
    /// <summary>
    /// 上传文件分片
    /// </summary>
    Task<ChunkUploadResponse> UploadChunkAsync(ChunkUploadRequest request);
    
    /// <summary>
    /// 获取上传状态
    /// </summary>
    Task<UploadStatusResponse> GetUploadStatusAsync(string roomCode, string fileId);
    
    /// <summary>
    /// 合并分片文件
    /// </summary>
    Task<string> MergeChunksAsync(string roomCode, string fileId);
    
    /// <summary>
    /// 删除上传会话和临时文件
    /// </summary>
    Task CleanupUploadSessionAsync(string roomCode, string fileId);
    
    /// <summary>
    /// 清理过期的上传会话
    /// </summary>
    Task CleanupExpiredSessionsAsync();
    
    /// <summary>
    /// 检查文件是否已存在（基于哈希值去重）
    /// </summary>
    Task<FileDeduplicationResult> CheckFileExistsAsync(string roomCode, string? fileHash, string fileName, long fileSize);
    
    /// <summary>
    /// 计算文件MD5哈希值
    /// </summary>
    Task<string> ComputeFileHashFromStreamAsync(Stream stream);
}

/// <summary>
/// 分片上传服务实现
/// </summary>
public partial class ChunkUploadService : IChunkUploadService
{
    private readonly ILogger<ChunkUploadService> _logger;
    private readonly IWebRTCService _webrtcService;
    private readonly FileUploadConfiguration _fileUploadConfig;
    
    // 使用内存存储上传会话（生产环境建议使用Redis或数据库）
    private readonly ConcurrentDictionary<string, ChunkUploadSession> _uploadSessions = new();
    
    // 分片大小上下限：客户端可以自报分片大小，必须夹住，否则会分配超大缓冲区。
    private const long MinChunkSize = 64 * 1024;
    private const long MaxChunkSize = 8 * 1024 * 1024;

    // 大文件读写统一缓冲：配合内存池复用，避免每个请求/合并路径各分配一块
    private const int FileBufferSize = 64 * 1024;

    // 同一文件只允许一个请求执行合并，避免最后两个分片同时触发重复合并。
    private readonly ConcurrentDictionary<string, byte> _mergingSessions = new();
    
    // 会话过期时间（24小时）
    private readonly TimeSpan _sessionTimeout = TimeSpan.FromHours(24);

    public ChunkUploadService(ILogger<ChunkUploadService> logger, IWebRTCService webrtcService, IOptions<FileUploadConfiguration> fileUploadConfig)
    {
        _logger = logger;
        _webrtcService = webrtcService;
        _fileUploadConfig = fileUploadConfig.Value;
        
        // 初始化时创建必要的目录
        EnsureDirectoriesExist();

        // 进程重启后恢复未完成的上传会话（分片文件还在就能续传）
        LoadPersistedSessions();
    }

    /// <summary>
    /// 开始分片上传会话
    /// </summary>
    public async Task<ChunkUploadSession> StartUploadSessionAsync(string roomCode, string fileName, long totalSize, int totalChunks, long chunkSize, string? fileHash = null)
    {
        if (!SafePath.IsValidCode(roomCode))
        {
            throw new ArgumentException("取件码格式无效");
        }

        // 文件名与分片大小来自客户端，属于信任边界，先归一化再落盘。
        var safeFileName = SafePath.SanitizeFileName(fileName);
        if (totalSize <= 0 || totalSize > _fileUploadConfig.MaxFileSizeBytes)
        {
            throw new ArgumentException("文件大小超出允许范围");
        }

        chunkSize = Math.Clamp(chunkSize <= 0 ? MinChunkSize : chunkSize, MinChunkSize, MaxChunkSize);
        var expectedChunks = (int)Math.Ceiling(totalSize / (double)chunkSize);

        if (!string.IsNullOrEmpty(fileHash) && !IsValidMd5(fileHash))
        {
            throw new ArgumentException("文件哈希格式无效");
        }

        _logger.LogInformation("开始分片上传会话: 房间={RoomCode}, 文件={FileName}, 大小={TotalSize}, 分片数={TotalChunks}", 
            roomCode, safeFileName, totalSize, expectedChunks);

        // 自定义取件码的房间可能尚未创建，按"不存在则重建"处理（与整文件上传保持一致）。
        if (!_webrtcService.RecreateRoomIfNeeded(roomCode))
        {
            throw new InvalidOperationException("房间不可用");
        }

        // 生成文件唯一标识符
        // 如果提供了文件哈希，直接使用哈希作为ID，这样可以保证生成的文件名一致 ({Hash}_{FileName})
        string fileId;
        if (!string.IsNullOrEmpty(fileHash))
        {
            fileId = fileHash.ToLowerInvariant();
        }
        else
        {
            fileId = Guid.NewGuid().ToString("N");
        }
        
        var session = new ChunkUploadSession
        {
            FileId = fileId,
            RoomCode = roomCode,
            FileName = safeFileName,
            TotalSize = totalSize,
            TotalChunks = expectedChunks,
            ChunkSize = chunkSize,
            FileHash = string.IsNullOrEmpty(fileHash) ? null : fileHash.ToLowerInvariant(),
            CreatedAt = DateTime.UtcNow,
            LastUpdatedAt = DateTime.UtcNow
        };

        // 创建临时目录
        var sessionKey = GetSessionKey(roomCode, fileId);
        var tempDir = GetTempDirectory(roomCode, fileId);
        Directory.CreateDirectory(tempDir);

        _uploadSessions[sessionKey] = session;
        PersistSession(session);
        
        _logger.LogInformation("分片上传会话创建成功: FileId={FileId}, 临时目录={TempDir}", fileId, tempDir);
        return session;
    }

    /// <summary>
    /// 上传文件分片
    /// </summary>
    public async Task<ChunkUploadResponse> UploadChunkAsync(ChunkUploadRequest request)
    {
        var sessionKey = GetSessionKey(request.RoomCode, request.FileId);
        
        if (!_uploadSessions.TryGetValue(sessionKey, out var session))
        {
            throw new InvalidOperationException("上传会话不存在或已过期");
        }

        _logger.LogInformation("上传分片: FileId={FileId}, ChunkIndex={ChunkIndex}/{TotalChunks}, Size={ChunkSize}", 
            request.FileId, request.ChunkIndex, request.TotalChunks, request.ChunkSize);

        // 验证分片参数
        if (request.ChunkIndex < 0 || request.ChunkIndex >= session.TotalChunks)
        {
            throw new ArgumentOutOfRangeException(nameof(request.ChunkIndex), "分片索引超出范围");
        }

        // 分片大小必须与会话声明的分片边界一致：只限制单片上限不够，
        // 用小 totalSize 开会话、每片塞 MaxChunkSize 就能合并出远超大小上限的文件。
        var expectedChunkLength = Math.Min(session.ChunkSize, session.TotalSize - (long)request.ChunkIndex * session.ChunkSize);
        if (request.Chunk.Length != expectedChunkLength)
        {
            throw new ArgumentException($"分片大小与会话不一致: 期望 {expectedChunkLength} 字节，实际 {request.Chunk.Length} 字节");
        }

        var alreadyUploaded = session.UploadedChunks.ContainsKey(request.ChunkIndex);
        if (alreadyUploaded)
        {
            _logger.LogWarning("分片已存在，跳过写入: FileId={FileId}, ChunkIndex={ChunkIndex}", request.FileId, request.ChunkIndex);
        }
        else
        {
            // 保存分片文件：客户端超时重试时同一个分片会并发到达，两个请求同时用
            // FileShare.None 抢同一个文件名会直接 500。这里各写各的唯一临时文件再改名，
            // 先落盘者生效，后来者发现目标已存在就丢弃自己那份（内容等价）。
            // ponytail: 不做每分片加锁；同一分片并发写不同内容属于客户端错误，以先落盘者为准。
            var chunkFilePath = GetChunkFilePath(request.RoomCode, request.FileId, request.ChunkIndex);
            Directory.CreateDirectory(Path.GetDirectoryName(chunkFilePath)!);
            var tempChunkPath = $"{chunkFilePath}.{Guid.NewGuid():N}.tmp";

            try
            {
                using (var fileStream = new FileStream(tempChunkPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileBufferSize, FileOptions.Asynchronous))
                {
                    await request.Chunk.CopyToAsync(fileStream);
                }

                // 验证分片哈希（如果提供）：校验临时文件，坏数据不落到正式分片上
                if (!string.IsNullOrEmpty(request.ChunkHash))
                {
                    var actualHash = await ComputeFileHashAsync(tempChunkPath);
                    if (!string.Equals(actualHash, request.ChunkHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("分片哈希验证失败");
                    }
                }

                if (!File.Exists(chunkFilePath))
                {
                    try
                    {
                        // 不带 overwrite：目标已存在时抛 IOException，说明并发请求刚好写完同一个分片
                        File.Move(tempChunkPath, chunkFilePath);
                    }
                    catch (IOException) when (File.Exists(chunkFilePath) || session.UploadedChunks.ContainsKey(request.ChunkIndex))
                    {
                        _logger.LogWarning("分片已被并发请求写入，丢弃本次副本: FileId={FileId}, ChunkIndex={ChunkIndex}", request.FileId, request.ChunkIndex);
                    }
                }
            }
            catch (IOException) when (session.UploadedChunks.ContainsKey(request.ChunkIndex) || session.IsCompleted)
            {
                // 合并把临时目录收走后才到达的重复分片（超时重传）：文件已在最终位置，按成功处理
                _logger.LogWarning("合并已清理分片目录，忽略迟到的重复分片: FileId={FileId}, ChunkIndex={ChunkIndex}", request.FileId, request.ChunkIndex);
            }
            finally
            {
                // 成功改名后临时文件已不存在；被拒绝或丢弃时清掉自己那份
                if (File.Exists(tempChunkPath))
                {
                    File.Delete(tempChunkPath);
                }
            }

            // 记录分片信息
            session.UploadedChunks[request.ChunkIndex] = new ChunkInfo
            {
                Index = request.ChunkIndex,
                Size = request.Chunk.Length,
                Hash = request.ChunkHash,
                FilePath = chunkFilePath,
                UploadedAt = DateTime.UtcNow
            };
            session.LastUpdatedAt = DateTime.UtcNow;
        }

        // 检查是否所有分片都已上传（重复上传也允许触发合并，便于合并失败后重试）
        if (!session.IsCompleted &&
            session.UploadedChunks.Count == session.TotalChunks &&
            _mergingSessions.TryAdd(sessionKey, 0))
        {
            try
            {
                _logger.LogInformation("所有分片上传完成，开始合并: FileId={FileId}", request.FileId);

                if (!string.IsNullOrEmpty(request.FileHash))
                {
                    session.FileHash = request.FileHash;
                }

                var finalFilePath = await MergeChunksAsync(request.RoomCode, request.FileId);
                session.FinalFilePath = finalFilePath;
                session.IsCompleted = true;
            }
            finally
            {
                _mergingSessions.TryRemove(sessionKey, out _);
            }
        }

        // 分片进度以磁盘上的分片文件为准（重启时扫目录重建），这里只在会话完成时落盘；
        // 每片都重写整份快照是 O(分片数) 的写放大，大文件累计要写好几 GB。
        if (session.IsCompleted)
        {
            PersistSession(session);
        }

        var response = CreateUploadResponse(session, request.ChunkIndex);
        _logger.LogInformation("分片上传成功: FileId={FileId}, Progress={Progress}%", request.FileId, response.Progress);
        
        return response;
    }

    /// <summary>
    /// 获取上传状态
    /// </summary>
    public Task<UploadStatusResponse> GetUploadStatusAsync(string roomCode, string fileId)
    {
        var sessionKey = GetSessionKey(roomCode, fileId);
        
        if (!_uploadSessions.TryGetValue(sessionKey, out var session))
        {
            throw new InvalidOperationException($"上传会话不存在: {fileId}");
        }

        var uploadedIndexes = session.UploadedChunks.Keys.OrderBy(x => x).ToList();
        var missingIndexes = Enumerable.Range(0, session.TotalChunks)
            .Except(uploadedIndexes)
            .ToList();

        var progress = session.TotalChunks > 0 ? (double)uploadedIndexes.Count / session.TotalChunks * 100 : 0;

        return Task.FromResult(new UploadStatusResponse
        {
            Success = true,
            FileId = fileId,
            FileName = session.FileName,
            TotalSize = session.TotalSize,
            TotalChunks = session.TotalChunks,
            UploadedChunkIndexes = uploadedIndexes,
            MissingChunkIndexes = missingIndexes,
            Progress = Math.Round(progress, 2),
            IsCompleted = session.IsCompleted
        });
    }

    /// <summary>
    /// 删除上传会话和临时文件
    /// </summary>
    public Task CleanupUploadSessionAsync(string roomCode, string fileId)
    {
        var sessionKey = GetSessionKey(roomCode, fileId);
        
        if (_uploadSessions.TryRemove(sessionKey, out var session))
        {
            _logger.LogInformation("清理上传会话: FileId={FileId}", fileId);
            TryDeleteChunkDirectory(roomCode, fileId);
            DeleteSessionRecord(roomCode, fileId);
        }
        
        return Task.CompletedTask;
    }

    /// <summary>
    /// 清理过期的上传会话
    /// </summary>
    public Task CleanupExpiredSessionsAsync()
    {
        var expiredKeys = new List<string>();
        var cutoffTime = DateTime.UtcNow - _sessionTimeout;

        foreach (var kvp in _uploadSessions)
        {
            if (kvp.Value.LastUpdatedAt < cutoffTime)
            {
                expiredKeys.Add(kvp.Key);
            }
        }

        foreach (var key in expiredKeys)
        {
            if (_uploadSessions.TryRemove(key, out var session))
            {
                _logger.LogInformation("清理过期会话: FileId={FileId}, LastUpdated={LastUpdated}", 
                    session.FileId, session.LastUpdatedAt);
                TryDeleteChunkDirectory(session.RoomCode, session.FileId);
                DeleteSessionRecord(session.RoomCode, session.FileId);
            }
        }

        if (expiredKeys.Count > 0)
        {
            _logger.LogInformation("清理过期会话完成: 清理数量={Count}", expiredKeys.Count);
        }
        
        return Task.CompletedTask;
    }

    /// <summary>
    /// 计算文件MD5哈希值：分块异步读取 + 池化缓冲，不会长期占住线程池线程
    /// </summary>
    public async Task<string> ComputeFileHashFromStreamAsync(Stream stream)
    {
        var originalPosition = stream.CanSeek ? stream.Position : 0;
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = ArrayPool<byte>.Shared.Rent(FileBufferSize);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, FileBufferSize))) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (stream.CanSeek)
            {
                stream.Position = originalPosition;
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    #region 会话持久化

    /// <summary>
    /// 会话快照文件：state/sessions/{取件码}/{文件标识}.json
    /// </summary>
    private static string SessionPath(string roomCode, string fileId) =>
        Path.Combine(JsonFileStore.StateRoot, "sessions", roomCode, $"{fileId}.json");

    /// <summary>
    /// 把会话元数据写盘。分片文件本身还在 temp/chunks 下，这里只记进度。
    /// 只在建会话与上传完成时调用：上传过程中进度由磁盘分片兜底，每片重写会随分片数线性放大。
    /// </summary>
    private void PersistSession(ChunkUploadSession session)
    {
        if (!SafePath.IsValidCode(session.RoomCode) || !SafePath.IsValidFileName(session.FileId))
        {
            return;
        }

        try
        {
            JsonFileStore.Write(SessionPath(session.RoomCode, session.FileId), new UploadSessionRecord
            {
                FileId = session.FileId,
                RoomCode = session.RoomCode,
                FileName = session.FileName,
                TotalSize = session.TotalSize,
                TotalChunks = session.TotalChunks,
                ChunkSize = session.ChunkSize,
                FileHash = session.FileHash,
                UploadedChunkIndexes = session.UploadedChunks.Keys.OrderBy(i => i).ToList(),
                CreatedAt = session.CreatedAt,
                LastUpdatedAt = session.LastUpdatedAt,
                IsCompleted = session.IsCompleted,
                FinalFilePath = session.FinalFilePath
            });
        }
        catch (Exception ex)
        {
            // 落盘失败只影响重启后续传，当前进程内的上传照常
            _logger.LogWarning(ex, "保存上传会话失败: FileId={FileId}", session.FileId);
        }
    }

    /// <summary>
    /// 删除会话快照文件
    /// </summary>
    private static void DeleteSessionRecord(string roomCode, string fileId)
    {
        if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(fileId))
        {
            return;
        }

        JsonFileStore.Delete(SessionPath(roomCode, fileId));
    }

    /// <summary>
    /// 启动时恢复未过期的会话：分片文件还在的索引才算数；
    /// 房间已不存在或快照损坏的，连同分片目录一起清掉。
    /// </summary>
    private void LoadPersistedSessions()
    {
        var sessionsRoot = Path.Combine(JsonFileStore.StateRoot, "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var restored = 0;

        foreach (var file in Directory.EnumerateFiles(sessionsRoot, "*.json", SearchOption.AllDirectories))
        {
            var roomCode = Path.GetFileName(Path.GetDirectoryName(file)) ?? string.Empty;
            var fileId = Path.GetFileNameWithoutExtension(file);

            if (!SafePath.IsValidCode(roomCode) || !SafePath.IsValidFileName(fileId))
            {
                JsonFileStore.Delete(file);
                continue;
            }

            var record = JsonFileStore.Read<UploadSessionRecord>(file);
            if (record is null ||
                now - record.LastUpdatedAt > _sessionTimeout ||
                !_webrtcService.GetRoomStatus(roomCode).Exists)
            {
                JsonFileStore.Delete(file);
                TryDeleteChunkDirectory(roomCode, fileId);
                continue;
            }

            var session = new ChunkUploadSession
            {
                FileId = fileId,
                RoomCode = roomCode,
                FileName = record.FileName,
                TotalSize = record.TotalSize,
                TotalChunks = record.TotalChunks,
                ChunkSize = record.ChunkSize,
                FileHash = record.FileHash,
                CreatedAt = record.CreatedAt,
                LastUpdatedAt = record.LastUpdatedAt,
                IsCompleted = record.IsCompleted,
                FinalFilePath = record.FinalFilePath
            };

            // 进度以磁盘上的分片文件为准：上传过程中不再逐片重写快照，快照里的索引可能落后。
            // 一次目录扫描是 O(分片数)，比每片写一次 O(分片数) 的快照便宜一个量级。
            var chunkDir = GetTempDirectory(roomCode, fileId);
            if (Directory.Exists(chunkDir))
            {
                foreach (var chunkFile in Directory.EnumerateFiles(chunkDir, "chunk_*"))
                {
                    // 并发重传会留下 chunk_xxx.<guid>.tmp，解析不出整数索引，自然被跳过
                    var name = Path.GetFileName(chunkFile);
                    if (name.Length <= 6 || !int.TryParse(name.AsSpan(6), out var index) ||
                        index < 0 || index >= record.TotalChunks)
                    {
                        continue;
                    }

                    var chunkInfo = new System.IO.FileInfo(chunkFile);
                    session.UploadedChunks[index] = new ChunkInfo
                    {
                        Index = index,
                        Size = chunkInfo.Length,
                        FilePath = chunkFile,
                        UploadedAt = chunkInfo.LastWriteTimeUtc
                    };

                    if (chunkInfo.LastWriteTimeUtc > session.LastUpdatedAt)
                    {
                        session.LastUpdatedAt = chunkInfo.LastWriteTimeUtc;
                    }
                }
            }

            _uploadSessions[GetSessionKey(roomCode, fileId)] = session;
            restored++;
        }

        if (restored > 0)
        {
            _logger.LogInformation("已恢复分片上传会话: {Count} 个", restored);
        }
    }

    #endregion
}
