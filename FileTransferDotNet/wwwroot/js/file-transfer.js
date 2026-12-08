// ============================================================================
// 文件发送页：WebRTC P2P 直传
// 流程：选择文件 -> 创建/自定义取件码 -> 加入信令房间等待接收方 ->
//       DataChannel 打开后按文件顺序逐个发送（控制消息 + 16KB 二进制分片）。
// 接收端逻辑在 file-transfer-receive.js，两页只加载各自需要的脚本。
// 通用工具函数（escapeHtml/showToast/normalizeCode/isValidCode/formatSize）
// 由 common.js 提供。
// ============================================================================

document.addEventListener('DOMContentLoaded', function () {
    'use strict';

    const dropZone = document.getElementById('dropZone');
    const fileInput = document.getElementById('fileInput');
    const folderInput = document.getElementById('folderInput');
    const selectFolderBtn = document.getElementById('selectFolderBtn');
    const uploadFileList = document.getElementById('uploadFileList');
    const startSendBtn = document.getElementById('startSendBtn');
    const sendRoomCodeInput = document.getElementById('sendRoomCode');
    const generateCodeBtn = document.getElementById('generateCodeBtn');

    // P2P 状态提示（等待对方 / 已连接 / 失败）
    const transferStatus = document.getElementById('transferStatus');
    const transferStatusText = document.getElementById('transferStatusText');

    // 分享面板：取件码存在时展示链接与二维码
    const sharePanel = document.getElementById('sharePanel');
    const sharePanelApi = window.createSharePanel ? window.createSharePanel({
        path: '/Receive',
        linkInputId: 'shareLinkInput',
        qrId: 'shareQr',
        copyBtnId: 'copyShareLinkBtn'
    }) : null;

    let selectedFiles = [];
    let isSending = false;
    let session = null;
    let sessionCode = null;
    // 目录上传时记录每个文件的相对路径（普通选择/拖拽为空字符串）
    const relativePaths = new Map();

    if (!dropZone || !fileInput || !startSendBtn) return;

    if (sendRoomCodeInput) {
        // 自定义取件码统一转大写，避免大小写导致找不到房间
        sendRoomCodeInput.addEventListener('input', function () {
            this.value = window.normalizeCode(this.value).replace(/[^A-Z0-9]/g, '');
            renderShare(this.value);
        });
    }

    /**
     * 取件码变化时刷新分享链接与二维码；链接指向接收页并带上 code 参数。
     */
    function renderShare(code) {
        if (!sharePanel || !sharePanelApi) return;

        if (!window.isValidCode(code)) {
            sharePanel.classList.add('d-none');
            return;
        }

        sharePanel.classList.remove('d-none');
        sharePanelApi.update(code);
    }

    /**
     * 顶部状态条：等待/连接/完成/失败共用，success 与 error 时隐藏转圈。
     */
    function setStatus(text, level) {
        if (!transferStatus) return;

        transferStatus.classList.remove('d-none', 'alert-info', 'alert-success', 'alert-warning', 'alert-danger');
        transferStatus.classList.add('alert-' + (level || 'info'));
        if (transferStatusText) transferStatusText.textContent = text;

        const spinner = transferStatus.querySelector('.spinner-border');
        if (spinner) spinner.classList.toggle('d-none', level === 'success' || level === 'error');
    }

    function renderUploadList() {
        if (!uploadFileList) return;

        uploadFileList.innerHTML = '';
        if (selectedFiles.length === 0) {
            uploadFileList.classList.add('d-none');
            startSendBtn.disabled = true;
            return;
        }

        uploadFileList.classList.remove('d-none');

        selectedFiles.forEach(function (file, index) {
            const relativePath = relativePaths.get(file) || '';
            const item = document.createElement('div');
            item.className = 'list-group-item file-item';

            // 文件名来自用户本地，必须先转义再拼 HTML
            item.innerHTML =
                '<div class="d-flex justify-content-between align-items-center gap-2">' +
                    '<div class="d-flex align-items-center gap-2 file-meta">' +
                        '<span class="file-icon"><i class="bi bi-file-earmark"></i></span>' +
                        '<div class="text-truncate">' +
                            '<div class="fw-semibold text-truncate">' + window.escapeHtml(file.name) + '</div>' +
                            (relativePath ? '<small class="text-muted d-block text-truncate"><i class="bi bi-folder2 me-1"></i>' + window.escapeHtml(relativePath) + '</small>' : '') +
                            '<small class="text-muted">' + window.formatSize(file.size) + '</small>' +
                        '</div>' +
                    '</div>' +
                    '<button type="button" class="btn btn-sm btn-outline-danger remove-file" data-index="' + index + '" aria-label="移除文件">' +
                        '<i class="bi bi-x-lg"></i>' +
                    '</button>' +
                '</div>' +
                '<div class="progress file-progress d-none" id="up-progress-' + index + '">' +
                    '<div class="progress-bar" role="progressbar" style="width:0%"></div>' +
                '</div>' +
                '<small class="text-muted mt-1 d-none" id="up-status-' + index + '"></small>';

            uploadFileList.appendChild(item);
        });

        uploadFileList.querySelectorAll('.remove-file').forEach(function (btn) {
            btn.addEventListener('click', function (event) {
                event.stopPropagation();
                if (isSending) return;
                const index = parseInt(btn.dataset.index, 10);
                relativePaths.delete(selectedFiles[index]);
                selectedFiles.splice(index, 1);
                renderUploadList();
            });
        });
    }

    function addFiles(files) {
        if (isSending || !files || files.length === 0) return;
        Array.from(files).forEach(function (file) {
            // webkitRelativePath 仅在目录选择时有值，形如 "photos/2024/a.jpg"
            relativePaths.set(file, file.webkitRelativePath || '');
        });
        selectedFiles = selectedFiles.concat(Array.from(files));
        renderUploadList();
        startSendBtn.disabled = false;
    }

    dropZone.addEventListener('click', function () { fileInput.click(); });

    // 支持键盘操作拖拽区
    dropZone.addEventListener('keydown', function (event) {
        if (event.key === 'Enter' || event.key === ' ') {
            event.preventDefault();
            fileInput.click();
        }
    });

    ['dragenter', 'dragover'].forEach(function (name) {
        dropZone.addEventListener(name, function (event) {
            event.preventDefault();
            dropZone.classList.add('drag-over');
        });
    });

    ['dragleave', 'drop'].forEach(function (name) {
        dropZone.addEventListener(name, function (event) {
            event.preventDefault();
            dropZone.classList.remove('drag-over');
        });
    });

    dropZone.addEventListener('drop', function (event) {
        addFiles(event.dataTransfer && event.dataTransfer.files);
    });

    fileInput.addEventListener('change', function (event) {
        addFiles(event.target.files);
        // 清空 value，允许再次选择同一个文件
        event.target.value = '';
    });

    if (folderInput && selectFolderBtn) {
        selectFolderBtn.addEventListener('click', function () { folderInput.click(); });
        folderInput.addEventListener('change', function (event) {
            addFiles(event.target.files);
            event.target.value = '';
        });
    }

    async function createRoom() {
        const response = await fetch('/api/create-room', { method: 'POST' });
        if (!response.ok) throw new Error('创建房间请求失败');
        const result = await response.json();
        if (!result.success) throw new Error(result.message || '创建房间失败');
        return result.roomCode;
    }

    if (generateCodeBtn && sendRoomCodeInput) {
        generateCodeBtn.addEventListener('click', async function () {
            generateCodeBtn.disabled = true;
            try {
                sendRoomCodeInput.value = await createRoom();
                renderShare(sendRoomCodeInput.value);
                window.showToast('已生成取件码：' + sendRoomCodeInput.value, 'success');
            } catch (error) {
                console.error(error);
                window.showToast('生成取件码失败：' + error.message, 'error');
            } finally {
                generateCodeBtn.disabled = false;
            }
        });
    }

    function setSendButton(loading, text) {
        startSendBtn.disabled = loading;
        startSendBtn.innerHTML = loading
            ? '<span class="spinner-border spinner-border-sm me-2"></span>' + text
            : '<i class="bi bi-send me-2"></i>开始发送';
    }

    function updateUploadProgress(index, percent, text) {
        const wrapper = document.getElementById('up-progress-' + index);
        const status = document.getElementById('up-status-' + index);

        if (wrapper) {
            wrapper.classList.remove('d-none');
            const bar = wrapper.querySelector('.progress-bar');
            if (bar) bar.style.width = Math.max(0, Math.min(100, percent)) + '%';
        }
        if (status) {
            status.classList.remove('d-none', 'text-danger');
            status.textContent = text || ('已发送 ' + percent + '%');
        }
    }

    /**
     * 按顺序发送全部文件。整个文件只走 start / 分片 / end 三段，
     * 接收端据此把分片拼成 Blob，不需要服务端参与。
     */
    async function sendAllFiles() {
        const total = selectedFiles.length;

        for (let index = 0; index < total; index++) {
            const file = selectedFiles[index];
            if (!session || !session.isChannelOpen()) throw new Error('数据通道已断开');

            session.sendControl({
                kind: 'start',
                index: index,
                total: total,
                name: file.name,
                path: relativePaths.get(file) || '',
                size: file.size
            });

            let sent = 0;
            let lastPercent = -1;

            while (sent < file.size) {
                if (!session.isChannelOpen()) throw new Error('数据通道已断开');

                const slice = file.slice(sent, Math.min(sent + session.chunkSize, file.size));
                const buffer = await slice.arrayBuffer();
                if (buffer.byteLength === 0) break;

                await session.sendChunk(buffer);
                sent += buffer.byteLength;

                // 16KB 一片，大文件会产生几万次回调，只在百分比变化时更新 DOM。
                const percent = file.size ? Math.min(100, Math.floor(sent * 100 / file.size)) : 100;
                if (percent !== lastPercent) {
                    lastPercent = percent;
                    updateUploadProgress(index, percent);
                }
            }

            session.sendControl({ kind: 'end', index: index });
            updateUploadProgress(index, 100, '发送完成');
        }

        session.sendControl({ kind: 'done', total: total });
        setStatus('全部文件已发送完成', 'success');
        setSendButton(false);
        isSending = false;
        window.showToast('全部文件已发送', 'success');
    }

    startSendBtn.addEventListener('click', async function () {
        if (isSending || selectedFiles.length === 0) return;

        // 上一轮会话还在时先关掉；服务端异步清理 sender 角色有延迟，
        // 沿用同一取件码会撞上"角色已被占用"，所以清空并换一个新房间。
        if (session) {
            session.close();
            session = null;
            if (sendRoomCodeInput && window.normalizeCode(sendRoomCodeInput.value) === sessionCode) {
                sendRoomCodeInput.value = '';
            }
            sessionCode = null;
        }

        let roomCode = window.normalizeCode(sendRoomCodeInput ? sendRoomCodeInput.value : '');
        if (roomCode && !window.isValidCode(roomCode)) {
            window.showToast('取件码需为 4-6 位字母或数字', 'error');
            return;
        }

        isSending = true;
        setSendButton(true, '准备发送...');

        try {
            const customCode = Boolean(roomCode);
            if (!roomCode) {
                roomCode = await createRoom();
                if (sendRoomCodeInput) sendRoomCodeInput.value = roomCode;
            }
            // 取件码确定后立刻展示分享链接与二维码，接收方才能扫码接入。
            renderShare(roomCode);

            if (typeof window.createWebRTCFileSession !== 'function') {
                throw new Error('P2P 传输组件未加载');
            }

            session = window.createWebRTCFileSession({
                role: 'sender',
                code: roomCode,
                // 自定义取件码没有经过 create-room，需要服务端补建房间。
                ensureRoom: customCode,
                onStatus: setStatus,
                onError: function (message) { window.showToast(message, 'error'); },
                onChannelOpen: function () {
                    setSendButton(true, '发送中...');
                    sendAllFiles().catch(function (error) {
                        console.error('发送中断:', error);
                        setStatus('发送中断：' + error.message, 'error');
                        setSendButton(false);
                        isSending = false;
                    });
                },
                onChannelClose: function () {
                    if (!isSending) return;
                    setStatus('连接已断开，发送中止', 'warning');
                    setSendButton(false);
                    isSending = false;
                }
            });

            setStatus('等待接收方输入取件码 ' + roomCode + ' 接入', 'info');
            await session.start();
            sessionCode = roomCode;
            window.showToast('取件码 ' + roomCode + '，等待对方接入后自动发送', 'success', 5000);
        } catch (error) {
            console.error(error);
            setStatus('发送失败：' + error.message, 'error');
            window.showToast('发送失败：' + error.message, 'error');
            if (session) session.close();
            session = null;
            isSending = false;
            setSendButton(false);
        }
    });

    // 离开页面时主动收尾，服务端会通过 SignalR 断线清理房间成员。
    window.addEventListener('beforeunload', function () {
        if (session) session.close();
    });
});
