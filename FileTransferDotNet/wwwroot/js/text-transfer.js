// ============================================================================
// 文本传输逻辑
// 依赖：signalR（_Layout 中全局引入）、common.js 的 showToast / copyText
// 兼容：SendText / ReceiveText 独立页面只有一半 DOM，所有访问都判空。
// ============================================================================

document.addEventListener('DOMContentLoaded', function () {
    'use strict';

    var sendTextArea = document.getElementById('sendTextArea');
    var generateTextCodeBtn = document.getElementById('generateTextCodeBtn');
    var sendResult = document.getElementById('sendResult');
    var generatedTextCode = document.getElementById('generatedTextCode');
    // ReceiveText 页不加载 share-panel.js，只有发送页需要分享面板
    var textSharePanel = typeof window.createSharePanel === 'function' ? window.createSharePanel({
        path: '/ReceiveText',
        linkInputId: 'textShareLinkInput',
        qrId: 'textShareQr',
        copyBtnId: 'copyTextShareLinkBtn'
    }) : null;

    var receiveTextCode = document.getElementById('receiveTextCode');
    var fetchTextBtn = document.getElementById('fetchTextBtn');
    var receiveTextResult = document.getElementById('receiveTextResult');
    var receivedTextArea = document.getElementById('receivedTextArea');
    var copyTextBtn = document.getElementById('copyTextBtn');

    // 页面既没有发送元素也没有接收元素时，不建立无用连接
    if (!sendTextArea && !receiveTextCode) return;

    var currentRoomCode = null;
    var isSender = false;
    var debounceTimer = null;
    var lastSentText = null;
    var retryTimer = null;
    var maxTextLength = 100000; // 与服务端 TextHub 的上限保持一致

    function toast(message, type) {
        if (typeof window.showToast === 'function') window.showToast(message, type);
    }

    if (typeof signalR === 'undefined') {
        toast('实时连接组件加载失败，请刷新页面', 'error');
        return;
    }

    var connection = new signalR.HubConnectionBuilder()
        .withUrl('/textHub')
        .withAutomaticReconnect()
        .build();

    async function startConnection() {
        if (connection.state !== signalR.HubConnectionState.Disconnected) return;

        try {
            await connection.start();
            clearTimeout(retryTimer);
        } catch (error) {
            console.error('SignalR 连接失败:', error);
            clearTimeout(retryTimer);
            retryTimer = setTimeout(startConnection, 5000);
        }
    }

    startConnection();

    // ------------------------------ 服务端事件 ------------------------------
    connection.on('Connected', function (data) {
        if (data && data.role === 'sender') {
            sendCurrentText();
            toast('房间已创建，等待对方加入', 'success');
        } else if (data && data.role === 'receiver') {
            if (receiveTextResult) receiveTextResult.classList.remove('d-none');
            if (receivedTextArea) receivedTextArea.placeholder = '等待发送方发送文本...';
        }
    });

    connection.on('TextMessageReceived', function (data) {
        var content = data && data.payload ? data.payload.content : '';
        if (isSender || !receivedTextArea) return;

        receivedTextArea.value = content;
        receivedTextArea.classList.add('bg-white');
        setTimeout(function () { receivedTextArea.classList.remove('bg-white'); }, 400);
    });

    connection.on('OfflineMessages', function (data) {
        if (!receivedTextArea) return;
        var messages = data && data.payload;
        if (Array.isArray(messages) && messages.length > 0) {
            receivedTextArea.value = messages[messages.length - 1].content || '';
            if (receiveTextResult) receiveTextResult.classList.remove('d-none');
        }
    });

    connection.on('PeerJoined', function () {
        if (!isSender) return;

        sendCurrentText();

        // 在取件码旁显示一次"对方已连接"徽标
        if (generatedTextCode && !document.getElementById('peerStatus')) {
            var badge = document.createElement('span');
            badge.id = 'peerStatus';
            badge.className = 'badge bg-success ms-2';
            badge.innerText = '对方已连接';
            generatedTextCode.parentNode.appendChild(badge);
        }
    });

    connection.on('error', function (data) {
        var message = typeof data === 'string' ? data : (data && data.message) || '发生未知错误';
        console.error('Hub 错误:', data);
        toast(message, 'error');
        if (fetchTextBtn) fetchTextBtn.disabled = false;
    });

    // 自动重连拿到的是新 connectionId，服务端房间成员已随旧连接清理，必须重新加入才能继续同步。
    connection.onreconnected(function () {
        if (!currentRoomCode) return;

        connection.invoke('JoinTextRoom', currentRoomCode, isSender ? 'sender' : 'receiver').catch(function (error) {
            console.error('重连后重新加入房间失败:', error);
        });
    });

    // ------------------------------ 发送端 ------------------------------
    async function sendCurrentText() {
        if (!isSender || !currentRoomCode || !sendTextArea) return;
        if (connection.state !== signalR.HubConnectionState.Connected) return;

        var text = sendTextArea.value;
        if (text === lastSentText) return;
        if (text.length > maxTextLength) {
            toast('文本过长，最多 ' + maxTextLength + ' 个字符', 'error');
            return;
        }

        lastSentText = text;
        try {
            await connection.invoke('SendTextMessage', currentRoomCode, text);
        } catch (error) {
            console.error('发送文本失败:', error);
            lastSentText = null;
        }
    }

    if (generateTextCodeBtn && sendTextArea) {
        generateTextCodeBtn.addEventListener('click', async function () {
            generateTextCodeBtn.disabled = true;

            try {
                var response = await fetch('/api/text/create-room', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ expirationHours: 24 })
                });

                var result = null;
                try { result = await response.json(); } catch (e) { /* 非 JSON */ }
                if (!response.ok || !result || !result.success) {
                    throw new Error((result && result.message) || '创建房间失败');
                }

                currentRoomCode = result.roomCode;
                isSender = true;
                lastSentText = null;

                if (generatedTextCode) generatedTextCode.textContent = currentRoomCode;
                if (sendResult) sendResult.classList.remove('d-none');

                // 分享链接带上 code 参数，扫码打开接收页会自动填好取件码
                if (textSharePanel) textSharePanel.update(currentRoomCode);

                if (connection.state !== signalR.HubConnectionState.Connected) {
                    await startConnection();
                }

                // 连接仍未建立时给出明确提示，而不是静默失败
                if (connection.state !== signalR.HubConnectionState.Connected) {
                    throw new Error('实时连接未建立，请稍后重试');
                }

                await connection.invoke('JoinTextRoom', currentRoomCode, 'sender');
            } catch (error) {
                console.error(error);
                toast('生成失败：' + error.message, 'error');
            } finally {
                generateTextCodeBtn.disabled = false;
            }
        });
    }

    if (sendTextArea) {
        sendTextArea.addEventListener('input', function () {
            if (!currentRoomCode || !isSender) return;

            if (debounceTimer) clearTimeout(debounceTimer);
            debounceTimer = setTimeout(sendCurrentText, 600);
        });
    }

    // ------------------------------ 接收端 ------------------------------
    if (fetchTextBtn && receiveTextCode) {
        fetchTextBtn.addEventListener('click', async function () {
            var code = window.normalizeCode(receiveTextCode.value);
            if (!window.isValidCode(code)) {
                toast('请输入 4-6 位字母或数字取件码', 'error');
                return;
            }

            fetchTextBtn.disabled = true;
            isSender = false;
            currentRoomCode = code;

            try {
                if (connection.state !== signalR.HubConnectionState.Connected) {
                    await startConnection();
                }
                if (connection.state !== signalR.HubConnectionState.Connected) {
                    throw new Error('实时连接未建立，请稍后重试');
                }

                await connection.invoke('JoinTextRoom', code, 'receiver');
                // 成功后的 UI 切换统一放在 Connected 回调中，避免误报
            } catch (error) {
                console.error(error);
                toast('连接失败：' + error.message, 'error');
                fetchTextBtn.disabled = false;
            }
        });

        receiveTextCode.addEventListener('input', function () {
            this.value = window.normalizeCode(this.value).replace(/[^A-Z0-9]/g, '');
        });
        receiveTextCode.addEventListener('keydown', function (event) {
            if (event.key === 'Enter') fetchTextBtn.click();
        });
    }

    if (copyTextBtn && receivedTextArea) {
        window.bindCopyButton(copyTextBtn, function () {
            return receivedTextArea.value;
        }, '已复制到剪贴板');
    }

    // 页面关闭时主动断开，及时释放服务端连接
    window.addEventListener('beforeunload', function () {
        try { connection.stop(); } catch (e) { /* 忽略关闭期异常 */ }
    });
});
