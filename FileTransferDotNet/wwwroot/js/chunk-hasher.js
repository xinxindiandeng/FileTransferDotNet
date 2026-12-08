// ============================================================================
// 文件 / 分片 MD5 计算（依赖 spark-md5.min.js）
// 从 chunk-uploader.js 抽离：哈希逻辑与上传调度互不相关，分开后各自可读。
// ============================================================================

(function () {
    'use strict';

    // 增量读取块大小，避免把大文件整体读入内存
    var HASH_CHUNK_SIZE = 2 * 1024 * 1024;

    window.ChunkHasher = {
        /**
         * 增量计算整个文件的 MD5。
         * @param {File} file
         * @returns {Promise<string>}
         */
        fileHash: function (file) {
            return new Promise(function (resolve, reject) {
                var blobSlice = File.prototype.slice || File.prototype.mozSlice || File.prototype.webkitSlice;
                var chunks = Math.ceil(file.size / HASH_CHUNK_SIZE);
                var currentChunk = 0;
                var spark = new SparkMD5.ArrayBuffer();
                var reader = new FileReader();

                reader.onload = function (e) {
                    spark.append(e.target.result);
                    currentChunk++;

                    if (currentChunk < chunks) {
                        loadNext();
                    } else {
                        resolve(spark.end());
                    }
                };

                reader.onerror = function () {
                    reject(new Error('文件读取失败'));
                };

                function loadNext() {
                    var start = currentChunk * HASH_CHUNK_SIZE;
                    var end = (start + HASH_CHUNK_SIZE) >= file.size ? file.size : start + HASH_CHUNK_SIZE;
                    reader.readAsArrayBuffer(blobSlice.call(file, start, end));
                }

                loadNext();
            });
        },

        /**
         * 计算单个分片的 MD5；失败时返回空串，服务端按“无哈希”处理。
         * @param {Blob} chunk
         * @returns {Promise<string>}
         */
        chunkHash: function (chunk) {
            return chunk.arrayBuffer()
                .then(function (buffer) {
                    var spark = new SparkMD5.ArrayBuffer();
                    spark.append(buffer);
                    return spark.end();
                })
                .catch(function (error) {
                    console.warn('分片MD5计算失败:', error);
                    return '';
                });
        }
    };
})();
