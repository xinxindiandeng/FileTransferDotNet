/**
 * 分片上传工具类
 * 支持大文件分片上传、断点续传、进度监控等功能
 */
class ChunkUploader {
    constructor(options = {}) {
        // 默认配置
        this.config = {
            chunkSize: 2 * 1024 * 1024, // 2MB 分片大小
            maxConcurrent: 3, // 最大并发上传数
            retryLimit: 3, // 重试次数限制
            baseUrl: '', // API基础URL
            enableHash: true, // 是否启用文件哈希验证
            ...options
        };
        
        // 状态管理
        this.uploadSessions = new Map(); // 上传会话管理
        this.isUploading = false;
        
        // 事件回调
        this.onProgress = null;
        this.onSuccess = null;
        this.onError = null;
        this.onChunkProgress = null;
    }

    /**
     * 计算文件MD5哈希值（实现见 chunk-hasher.js）
     */
    async computeFileHash(file) {
        if (!this.config.enableHash) return null;
        return window.ChunkHasher.fileHash(file);
    }

    /**
     * 计算分片MD5哈希值（实现见 chunk-hasher.js）
     */
    async computeChunkHash(chunk) {
        if (!this.config.enableHash) return '';
        return window.ChunkHasher.chunkHash(chunk);
    }

    /**
     * 开始分片上传
     */
    async startUpload(file, roomCode, options = {}) {
        if (this.isUploading) {
            throw new Error('已有文件正在上传中');
        }

        try {
            this.isUploading = true;
            
            // 检查文件大小
            const maxSize = 1000 * 1024 * 1024; // 1GB
            if (file.size > maxSize) {
                throw new Error(`文件过大，最大支持 ${maxSize / (1024 * 1024)} MB`);
            }

            // 计算分片信息
            const chunkSize = options.chunkSize || this.config.chunkSize;
            const relativePath = options.relativePath || '';
            const totalChunks = Math.ceil(file.size / chunkSize);
            
            console.log(`开始分片上传: ${file.name}, 大小: ${(file.size / 1024 / 1024).toFixed(2)}MB, 分片数: ${totalChunks}`);

            // 计算文件哈希（异步进行，但如果需要去重，建议在开始会话前完成）
            // 为了确保服务端能进行去重，我们需要先计算哈希
            let fileHash = null;
            if (this.config.enableHash) {
                console.log('正在计算文件哈希...');
                fileHash = await this.computeFileHash(file);
                console.log('文件哈希计算完成:', fileHash);
            }

            // 开始上传会话
            const session = await this.startUploadSession(roomCode, file.name, file.size, chunkSize, fileHash, relativePath);
            
            // 检查是否秒传（服务端返回已完成）
            if (session.isCompleted) {
                console.log('文件秒传成功:', file.name);
                this.onProgress && this.onProgress(100);
                this.onSuccess && this.onSuccess({
                    fileId: session.fileId,
                    fileName: file.name,
                    fileSize: file.size,
                    duration: 0
                });
                return;
            }
            
            const uploadSession = {
                fileId: session.fileId,
                file: file,
                roomCode: roomCode,
                totalChunks: totalChunks,
                chunkSize: chunkSize,
                uploadedChunks: new Set(),
                failedChunks: new Set(),
                retryCount: new Map(),
                startTime: Date.now(),
                fileHash: fileHash
            };

            this.uploadSessions.set(session.fileId, uploadSession);

            // 检查已上传的分片
            await this.checkUploadStatus(uploadSession);

            // 开始并发上传分片
            await this.uploadChunks(uploadSession);

            this.onSuccess && this.onSuccess({
                fileId: session.fileId,
                fileName: file.name,
                fileSize: file.size,
                duration: Date.now() - uploadSession.startTime
            });

        } catch (error) {
            this.onError && this.onError(error);
            throw error;
        } finally {
            this.isUploading = false;
        }
    }

    /**
     * 开始上传会话
     */
    async startUploadSession(roomCode, fileName, totalSize, chunkSize, fileHash = null, relativePath = '') {
        const formData = new FormData();
        formData.append('roomCode', roomCode);
        formData.append('fileName', fileName);
        formData.append('totalSize', totalSize.toString());
        formData.append('chunkSize', chunkSize.toString());
        if (fileHash) {
            formData.append('fileHash', fileHash);
        }
        if (relativePath) {
            formData.append('relativePath', relativePath);
        }

        const response = await fetch(`${this.config.baseUrl}/api/files/start-chunk-upload`, {
            method: 'POST',
            body: formData,
            mode: 'cors',
            credentials: 'same-origin'
        });

        if (!response.ok) {
            const errorText = await response.text();
            throw new Error(`开始上传会话失败: ${errorText}`);
        }

        return await response.json();
    }

    /**
     * 检查上传状态
     */
    async checkUploadStatus(uploadSession) {
        try {
            const response = await fetch(
                `${this.config.baseUrl}/api/files/upload-status?roomCode=${uploadSession.roomCode}&fileId=${uploadSession.fileId}`,
                {
                    method: 'GET',
                    mode: 'cors',
                    credentials: 'same-origin'
                }
            );

            if (response.ok) {
                const status = await response.json();
                if (status.success) {
                    // 标记已上传的分片
                    status.uploadedChunkIndexes.forEach(index => {
                        uploadSession.uploadedChunks.add(index);
                    });
                    
                    console.log(`断点续传: 已上传 ${status.uploadedChunkIndexes.length}/${uploadSession.totalChunks} 个分片`);
                }
            }
        } catch (error) {
            console.warn('检查上传状态失败:', error);
            // 不阻塞上传流程
        }
    }

    /**
     * 并发上传分片
     */
    async uploadChunks(uploadSession) {
        const { file, totalChunks, chunkSize } = uploadSession;
        const pendingChunks = [];

        // 准备待上传的分片
        for (let i = 0; i < totalChunks; i++) {
            if (!uploadSession.uploadedChunks.has(i)) {
                pendingChunks.push(i);
            }
        }

        console.log(`需要上传 ${pendingChunks.length} 个分片`);

        // 并发控制
        const concurrentLimit = this.config.maxConcurrent;
        const uploadPromises = [];

        for (let i = 0; i < pendingChunks.length; i += concurrentLimit) {
            const batch = pendingChunks.slice(i, i + concurrentLimit);
            const batchPromises = batch.map(chunkIndex => this.uploadChunk(uploadSession, chunkIndex));
            
            await Promise.all(batchPromises);
            
            // 更新总体进度
            this.updateProgress(uploadSession);
        }
    }

    /**
     * 上传单个分片
     */
    async uploadChunk(uploadSession, chunkIndex) {
        const { file, fileId, roomCode, chunkSize, totalChunks } = uploadSession;
        const start = chunkIndex * chunkSize;
        const end = Math.min(start + chunkSize, file.size);
        const chunk = file.slice(start, end);

        let retryCount = 0;
        const maxRetries = this.config.retryLimit;

        while (retryCount <= maxRetries) {
            try {
                console.log(`上传分片 ${chunkIndex + 1}/${totalChunks} (${(chunk.size / 1024).toFixed(1)}KB)`);

                // 计算分片哈希
                const chunkHash = await this.computeChunkHash(chunk);

                // 准备表单数据
                const formData = new FormData();
                formData.append('chunk', chunk, `chunk_${chunkIndex}`);
                formData.append('roomCode', roomCode);
                formData.append('fileId', fileId);
                formData.append('fileName', file.name);
                formData.append('chunkIndex', chunkIndex.toString());
                formData.append('totalChunks', totalChunks.toString());
                formData.append('chunkSize', chunk.size.toString());
                formData.append('totalSize', file.size.toString());
                formData.append('chunkHash', chunkHash);
                
                // 如果是最后一个分片，添加文件哈希
                if (chunkIndex === totalChunks - 1 && uploadSession.fileHash) {
                    formData.append('fileHash', uploadSession.fileHash);
                }

                const response = await fetch(`${this.config.baseUrl}/api/files/upload-chunk`, {
                    method: 'POST',
                    body: formData,
                    mode: 'cors',
                    credentials: 'same-origin'
                });

                if (!response.ok) {
                    const errorText = await response.text();
                    throw new Error(`HTTP ${response.status}: ${errorText}`);
                }

                const result = await response.json();
                
                if (!result.success) {
                    throw new Error(result.message || '分片上传失败');
                }

                // 标记分片上传成功
                uploadSession.uploadedChunks.add(chunkIndex);
                uploadSession.failedChunks.delete(chunkIndex);

                // 分片进度回调
                this.onChunkProgress && this.onChunkProgress({
                    chunkIndex,
                    totalChunks,
                    chunkSize: chunk.size,
                    progress: result.progress
                });

                return result;

            } catch (error) {
                retryCount++;
                console.warn(`分片 ${chunkIndex} 上传失败 (尝试 ${retryCount}/${maxRetries + 1}):`, error.message);

                if (retryCount <= maxRetries) {
                    // 等待重试
                    await this.delay(1000 * retryCount); // 递增延迟
                } else {
                    // 超过重试限制
                    uploadSession.failedChunks.add(chunkIndex);
                    throw new Error(`分片 ${chunkIndex} 上传失败: ${error.message}`);
                }
            }
        }
    }

    /**
     * 更新进度
     */
    updateProgress(uploadSession) {
        const { totalChunks } = uploadSession;
        const uploadedCount = uploadSession.uploadedChunks.size;
        const progress = Math.round((uploadedCount / totalChunks) * 100);
        
        this.onProgress && this.onProgress({
            fileId: uploadSession.fileId,
            progress,
            uploadedChunks: uploadedCount,
            totalChunks,
            speed: this.calculateUploadSpeed(uploadSession)
        });
    }

    /**
     * 计算上传速度
     */
    calculateUploadSpeed(uploadSession) {
        const elapsed = Date.now() - uploadSession.startTime;
        const uploadedBytes = uploadSession.uploadedChunks.size * uploadSession.chunkSize;
        return uploadedBytes / (elapsed / 1000); // bytes per second
    }

    /**
     * 格式化速度显示
     */
    formatSpeed(bytesPerSecond) {
        if (bytesPerSecond < 1024) return `${bytesPerSecond.toFixed(0)} B/s`;
        if (bytesPerSecond < 1024 * 1024) return `${(bytesPerSecond / 1024).toFixed(1)} KB/s`;
        return `${(bytesPerSecond / 1024 / 1024).toFixed(1)} MB/s`;
    }

    /**
     * 暂停上传
     */
    pauseUpload(fileId) {
        const session = this.uploadSessions.get(fileId);
        if (session) {
            session.paused = true;
        }
    }

    /**
     * 恢复上传
     */
    async resumeUpload(fileId) {
        const session = this.uploadSessions.get(fileId);
        if (session && session.paused) {
            session.paused = false;
            await this.uploadChunks(session);
        }
    }

    /**
     * 取消上传
     */
    async cancelUpload(fileId) {
        const session = this.uploadSessions.get(fileId);
        if (session) {
            try {
                // 清理服务器端的上传会话
                await fetch(`${this.config.baseUrl}/api/files/cleanup-upload/${fileId}?roomCode=${session.roomCode}`, {
                    method: 'DELETE',
                    mode: 'cors',
                    credentials: 'same-origin'
                });
            } catch (error) {
                console.warn('清理上传会话失败:', error);
            }
            
            this.uploadSessions.delete(fileId);
        }
    }

    /**
     * 延迟工具函数
     */
    delay(ms) {
        return new Promise(resolve => setTimeout(resolve, ms));
    }
}