// ============================================================================
// 文件接收页：WebRTC P2P 直传
// 流程：输入取件码 -> 加入信令房间等待发送方 -> 收到 Offer 后建立 DataChannel ->
//       按 start / 二进制分片 / end 组装 Blob，用户点"保存"落盘。
// 发送端逻辑在 file-transfer.js，两页只加载各自需要的脚本。
// 通用工具函数（escapeHtml/showToast/normalizeCode/isValidCode/formatSize）
// 由 common.js 提供。
// ============================================================================

document.addEventListener('DOMContentLoaded', function () {
    'use strict';

    const receiveCodeInput = document.getElementById('receiveCode');
    const startReceiveBtn = document.getElementById('startReceiveBtn');
    const receiveStatus = document.getElementById('receiveStatus');
    const receiveStatusText = document.getElementById('receiveStatusText');
    const receiveFileList = document.getElementById('receiveFileList');
    const batchActions = document.getElementById('batchActions');
    const saveAllBtn = document.getElementById('saveAllBtn');

    if (!receiveCodeInput || !startReceiveBtn || !receiveFileList) return;

    let session = null;
    let connecting = false;
    // 已接收文件列表；chunks 在拼成 Blob 后会清空以释放引用。
    let entries = [];
    // 当前正在接收的文件（协议保证单文件顺序传输）
    let incoming = null;

    receiveCodeInput.addEventListener('input', function () {
        this.value = window.normalizeCode(this.value).replace(/[^A-Z0-9]/g, '');
    });
    receiveCodeInput.addEventListener('keydown', function (event) {
        if (event.key === 'Enter') startReceiveBtn.click();
    });

    function setStatus(text, level) {
        if (!receiveStatus) return;

        receiveStatus.classList.remove('d-none', 'alert-info', 'alert-success', 'alert-warning', 'alert-danger');
        receiveStatus.classList.add('alert-' + (level || 'info'));
        if (receiveStatusText) receiveStatusText.textContent = text;

        const spinner = receiveStatus.querySelector('.spinner-border');
        if (spinner) spinner.classList.toggle('d-none', level === 'success' || level === 'error');
    }

    /**
     * 文件名来自对端，去掉路径部分再用于 download 属性，避免落到目录外。
     */
    function safeFileName(name) {
        const clean = String(name || '').split(/[\\/]/).pop();
        return clean || 'file';
    }

    function renderList() {
        receiveFileList.innerHTML = '';
        receiveFileList.classList.toggle('d-none', entries.length === 0);

        entries.forEach(function (entry) {
            const item = document.createElement('div');
            item.className = 'list-group-item file-item';
            item.id = 'rx-item-' + entry.index;

            item.innerHTML =
                '<div class="d-flex align-items-center gap-2">' +
                    '<span class="file-icon"><i class="bi bi-file-earmark-arrow-down"></i></span>' +
                    '<div class="flex-grow-1 text-truncate">' +
                        '<div class="fw-semibold text-truncate">' + window.escapeHtml(entry.name) + '</div>' +
                        (entry.path ? '<small class="text-muted d-block text-truncate"><i class="bi bi-folder2 me-1"></i>' + window.escapeHtml(entry.path) + '</small>' : '') +
                        '<small class="text-muted">' + window.formatSize(entry.size) + '</small>' +
                    '</div>' +
                    '<button type="button" class="btn btn-outline-primary btn-sm save-btn' + (entry.done ? '' : ' d-none') + '" data-index="' + entry.index + '">' +
                        '<i class="bi bi-download me-1"></i>保存' +
                    '</button>' +
                '</div>' +
                '<div class="progress file-progress mt-2' + (entry.done ? ' d-none' : '') + '" id="rx-progress-' + entry.index + '">' +
                    '<div class="progress-bar" role="progressbar" id="rx-bar-' + entry.index + '" style="width:' + (entry.percent || 0) + '%"></div>' +
                '</div>' +
                '<small class="text-muted mt-1" id="rx-status-' + entry.index + '">' +
                    (entry.done ? '接收完成' : '等待数据...') +
                '</small>';

            receiveFileList.appendChild(item);
        });

        receiveFileList.querySelectorAll('.save-btn').forEach(function (btn) {
            btn.addEventListener('click', function () {
                const index = parseInt(btn.dataset.index, 10);
                saveEntry(entries.find(function (item) { return item.index === index; }));
            });
        });
    }

    function updateProgress(entry, percent) {
        const bar = document.getElementById('rx-bar-' + entry.index);
        const status = document.getElementById('rx-status-' + entry.index);

        entry.percent = percent;
        if (bar) bar.style.width = percent + '%';
        if (status) {
            status.textContent = '接收中 ' + percent + '% · ' + window.formatSize(entry.received) + ' / ' + window.formatSize(entry.size);
        }
    }

    /**
     * 整个文件的分片都收齐后拼成 Blob。
     * ponytail: 单文件完整驻留内存，超大文件受浏览器内存限制；
     * 需要更大文件时改用 File System Access API 边收边写盘，这里先不做。
     */
    function finishEntry(entry) {
        const blob = new Blob(entry.chunks, { type: 'application/octet-stream' });
        entry.chunks = [];
        entry.blobUrl = URL.createObjectURL(blob);
        entry.done = true;

        const progress = document.getElementById('rx-progress-' + entry.index);
        const row = document.getElementById('rx-item-' + entry.index);
        const status = document.getElementById('rx-status-' + entry.index);

        if (progress) progress.classList.add('d-none');
        if (row) {
            const btn = row.querySelector('.save-btn');
            if (btn) btn.classList.remove('d-none');
        }
        if (status) {
            status.classList.remove('text-danger');
            status.textContent = '接收完成';
        }

        updateSaveAll();
    }

    function updateSaveAll() {
        if (!batchActions || !saveAllBtn) return;
        const doneCount = entries.filter(function (entry) { return entry.done; }).length;
        batchActions.classList.toggle('d-none', doneCount === 0);
        saveAllBtn.disabled = doneCount === 0;
    }

    function handleControl(message) {
        if (!message) return;

        if (message.kind === 'start') {
            incoming = {
                index: typeof message.index === 'number' ? message.index : entries.length,
                name: safeFileName(message.name),
                path: message.path || '',
                size: message.size || 0,
                received: 0,
                percent: 0,
                chunks: [],
                blobUrl: null,
                done: false
            };
            entries.push(incoming);
            renderList();
            setStatus('正在接收 ' + incoming.name, 'info');
        } else if (message.kind === 'end') {
            if (incoming) finishEntry(incoming);
            incoming = null;
        } else if (message.kind === 'done') {
            setStatus('全部文件接收完成，点击保存写入本地', 'success');
            window.showToast('全部文件接收完成', 'success');
        }
    }

    function handleChunk(buffer) {
        if (!incoming) return;

        incoming.chunks.push(buffer);
        incoming.received += buffer.byteLength;

        const percent = incoming.size
            ? Math.min(100, Math.floor(incoming.received * 100 / incoming.size))
            : 100;

        // 16KB 一片，只在百分比变化时更新 DOM。
        if (percent !== incoming.percent) updateProgress(incoming, percent);
    }

    function saveEntry(entry) {
        if (!entry || !entry.blobUrl) return;

        const link = document.createElement('a');
        link.href = entry.blobUrl;
        link.download = entry.name;
        document.body.appendChild(link);
        link.click();
        link.remove();
    }

    if (saveAllBtn) {
        saveAllBtn.addEventListener('click', function () {
            const ready = entries.filter(function (entry) { return entry.done; });
            // 浏览器会拦截过快的连续下载，逐个错开 200ms 触发。
            ready.forEach(function (entry, i) {
                window.setTimeout(function () { saveEntry(entry); }, i * 200);
            });
        });
    }

    async function startReceive() {
        const code = window.normalizeCode(receiveCodeInput.value);
        if (!window.isValidCode(code)) {
            window.showToast('请输入 4-6 位字母或数字取件码', 'error');
            return;
        }
        if (connecting) return;

        connecting = true;
        startReceiveBtn.disabled = true;
        startReceiveBtn.innerHTML = '<span class="spinner-border spinner-border-sm me-2"></span>连接中...';

        // 换取件码重连时清空上一轮结果，避免保存到错误房间的文件。
        if (session) {
            session.close();
            session = null;
            // 服务端异步清理 receiver 角色有延迟，立即重连会被判为"角色被占用"。
            // ponytail: 固定等 300ms 覆盖本机/局域网；若仍失败，再点一次即可。
            await new Promise(function (resolve) { window.setTimeout(resolve, 300); });
        }
        entries = [];
        incoming = null;
        renderList();
        updateSaveAll();
        setStatus('正在连接取件码 ' + code + '...', 'info');

        try {
            if (typeof window.createWebRTCFileSession !== 'function') {
                throw new Error('P2P 传输组件未加载');
            }

            session = window.createWebRTCFileSession({
                role: 'receiver',
                code: code,
                onStatus: setStatus,
                onError: function (message) { window.showToast(message, 'error'); },
                onControl: handleControl,
                onChunk: handleChunk,
                onChannelClose: function () {
                    setStatus('连接已断开，已接收的文件仍可保存', 'warning');
                    startReceiveBtn.disabled = false;
                    startReceiveBtn.innerHTML = '<i class="bi bi-arrow-repeat me-2"></i>重新连接';
                }
            });

            await session.start();
            startReceiveBtn.innerHTML = '<i class="bi bi-hourglass-split me-2"></i>等待发送方';
        } catch (error) {
            console.error(error);
            setStatus('连接失败：' + error.message, 'error');
            window.showToast('连接失败：' + error.message, 'error');
            if (session) session.close();
            session = null;
            startReceiveBtn.disabled = false;
            startReceiveBtn.innerHTML = '<i class="bi bi-plug me-2"></i>连接并接收';
        } finally {
            connecting = false;
        }
    }

    startReceiveBtn.addEventListener('click', startReceive);

    // 离开页面时释放 Blob 与连接；已下载的部分不受影响。
    window.addEventListener('beforeunload', function () {
        entries.forEach(function (entry) {
            if (entry.blobUrl) URL.revokeObjectURL(entry.blobUrl);
        });
        if (session) session.close();
    });
});
