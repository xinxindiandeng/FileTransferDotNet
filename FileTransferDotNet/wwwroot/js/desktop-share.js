// ============================================================================
// 桌面共享：WebRTC + SignalR 信令
// 依赖：signalR（_Layout 全局引入）、common.js 的 showToast / copyText
// ============================================================================

document.addEventListener('DOMContentLoaded', function () {
    'use strict';

    // ------------------------------ 元素与状态 ------------------------------
    var startShareBtn = document.getElementById('startShareBtn');
    var shareInfo = document.getElementById('shareInfo');
    var shareCodeDisplay = document.getElementById('shareCodeDisplay');
    var copyShareCodeBtn = document.getElementById('copyShareCodeBtn');

    var joinCodeInput = document.getElementById('joinCodeInput');
    var joinShareBtn = document.getElementById('joinShareBtn');
    var controlPanel = document.getElementById('controlPanel');

    var videoContainer = document.getElementById('videoContainer');
    var remoteVideo = document.getElementById('remoteVideo');
    var connectionStatus = document.getElementById('connectionStatus');
    var stopShareBtn = document.getElementById('stopShareBtn');
    var fullscreenBtn = document.getElementById('fullscreenBtn');

    // 语音
    var micToggleBtn = document.getElementById('micToggleBtn');
    var micLabel = document.getElementById('micLabel');
    var remoteAudio = document.getElementById('remoteAudio');

    // 页面不含桌面共享 DOM 时不初始化
    if (!startShareBtn || !joinShareBtn) return;

    // 分享链接 + 二维码，扫码打开本页会自动填好分享码
    var sharePanel = window.createSharePanel({
        path: '/DesktopShare',
        linkInputId: 'shareLinkInput',
        qrId: 'shareQr',
        copyBtnId: 'copyShareLinkBtn'
    });

    if (typeof signalR === 'undefined') {
        toast('实时连接组件加载失败，请刷新页面', 'error');
        return;
    }

    // 公共 STUN 只用于探测公网地址；严格 NAT / 国内网络需在 appsettings.json 配置 TURN。
    // 服务端 /api/config/ice-servers 返回可配置列表，失败时沿用默认 STUN。
    var rtcConfig = {
        iceServers: [{ urls: 'stun:stun.l.google.com:19302' }]
    };

    fetch('/api/config/ice-servers')
        .then(function (res) { return res.ok ? res.json() : null; })
        .then(function (servers) {
            if (Array.isArray(servers) && servers.length > 0) {
                rtcConfig.iceServers = servers;
            }
        })
        .catch(function () { /* 忽略，使用默认 STUN */ });

    var peerConnection = null;
    var localStream = null;
    var voice = null;              // 语音模块，加入房间后初始化
    var roomCode = null;
    var role = null;              // 'sender' | 'receiver'
    var reconnectToken = null;    // 加入成功后下发，自动重连时凭它接管自己的角色
    var isRemoteDescriptionSet = false;
    var candidateQueue = [];
    var retryTimer = null;
    // perfect negotiation 状态：双方同时改轨道时避免 glare
    var makingOffer = false;
    var ignoreOffer = false;
    var isSettingRemoteAnswerPending = false;

    function toast(message, type) {
        if (typeof window.showToast === 'function') window.showToast(message, type);
    }

    function setStatus(text, variant) {
        if (!connectionStatus) return;
        connectionStatus.textContent = text;
        connectionStatus.className = 'badge bg-' + variant;
    }

    // ------------------------------ SignalR ------------------------------
    var connection = new signalR.HubConnectionBuilder()
        .withUrl('/signalr/desktop-share')
        .withAutomaticReconnect()
        .build();

    async function startConnection() {
        if (connection.state !== signalR.HubConnectionState.Disconnected) return;

        try {
            await connection.start();
            clearTimeout(retryTimer);
            setStatus('已连接服务', 'success');
        } catch (error) {
            console.error('SignalR 连接失败:', error);
            setStatus('连接失败', 'danger');
            clearTimeout(retryTimer);
            retryTimer = setTimeout(startConnection, 5000);
        }
    }

    startConnection();

    // 扫码/链接进入时自动填好分享码，是否加入仍由用户确认
    var initialCode = new URLSearchParams(window.location.search).get('code');
    if (initialCode && joinCodeInput) {
        joinCodeInput.value = window.normalizeCode(initialCode).replace(/[^A-Z0-9]/g, '');
    }

    connection.on('joined', function (data) {
        roomCode = data.roomCode;
        reconnectToken = data.reconnectToken;

        // 加入成功后两种角色都可以开语音
        if (micToggleBtn) micToggleBtn.classList.remove('d-none');

        if (role === 'sender') {
            if (shareInfo) shareInfo.classList.remove('d-none');
            if (shareCodeDisplay) shareCodeDisplay.value = roomCode;
            if (sharePanel) sharePanel.update(roomCode);
            startShareBtn.disabled = true;
            startShareBtn.innerHTML = '<i class="bi bi-broadcast me-2"></i>正在分享...';
            if (joinCodeInput) joinCodeInput.disabled = true;
            if (joinShareBtn) joinShareBtn.disabled = true;
            setStatus('等待观看者', 'primary');
        } else {
            if (controlPanel) controlPanel.classList.add('d-none');
            if (videoContainer) videoContainer.classList.remove('d-none');
            setStatus('正在连接视频', 'primary');
        }
    });

    connection.on('peer-joined', function () {
        if (role !== 'sender') return;
        // 只准备本地媒体，Offer 统一由 onnegotiationneeded 发出
        createPeerConnection();
    });

    connection.on('webrtc-message', async function (message) {
        try {
            if (!peerConnection) createPeerConnection();
            if (message.type === 'candidate' && message.candidate) {
                var candidate = new RTCIceCandidate(message.candidate);
                if (isRemoteDescriptionSet) {
                    try {
                        await peerConnection.addIceCandidate(candidate);
                    } catch (error) {
                        // 被忽略的 Offer 对应的 Candidate 添加失败是预期行为
                        if (!ignoreOffer) console.warn('添加 ICE Candidate 失败:', error);
                    }
                } else {
                    // 远端描述尚未设置时先缓存，避免 addIceCandidate 直接报错
                    candidateQueue.push(candidate);
                }
                return;
            }
            if (!message.sdp) return;
            // perfect negotiation：冲突时只有"礼貌方"（接收方）回滚自己的 Offer
            var description = { type: message.type, sdp: message.sdp };
            var readyForOffer = !makingOffer &&
                (peerConnection.signalingState === 'stable' || isSettingRemoteAnswerPending);
            var offerCollision = description.type === 'offer' && !readyForOffer;
            ignoreOffer = role !== 'receiver' && offerCollision;
            if (ignoreOffer) return;
            isSettingRemoteAnswerPending = description.type === 'answer';
            await peerConnection.setRemoteDescription(new RTCSessionDescription(description));
            isSettingRemoteAnswerPending = false;
            isRemoteDescriptionSet = true;
            await flushCandidates();
            if (description.type === 'offer') {
                var answer = await peerConnection.createAnswer();
                await peerConnection.setLocalDescription(answer);
                sendMessage({ type: 'answer', sdp: answer.sdp });
            }
        } catch (error) {
            console.error('处理 WebRTC 消息失败:', error);
        }
    });

    // 自动重连是新 connectionId，服务端房间成员已随旧连接清理，凭令牌重新入房
    connection.onreconnected(function () {
        if (!roomCode || !role) return;

        connection.invoke('JoinDesktopShareRoom', roomCode, role, reconnectToken).catch(function (error) {
            console.warn('重连后重新加入房间失败:', error);
        });
    });

    connection.on('error', function (data) {
        var message = typeof data === 'string' ? data : (data && data.message) || '发生未知错误';
        toast(message, 'error');
        // 加入被拒（码不存在/角色被占用）时必须放开按钮，否则用户改不了分享码只能刷新
        if (joinShareBtn) joinShareBtn.disabled = false;
    });

    async function flushCandidates() {
        while (candidateQueue.length > 0) {
            var candidate = candidateQueue.shift();
            try {
                await peerConnection.addIceCandidate(candidate);
            } catch (error) {
                if (!ignoreOffer) console.warn('添加 ICE Candidate 失败:', error);
            }
        }
    }

    // ------------------------------ 分享者 ------------------------------
    startShareBtn.addEventListener('click', async function () {
        startShareBtn.disabled = true;

        try {
            if (!navigator.mediaDevices || !navigator.mediaDevices.getDisplayMedia) {
                throw new Error('当前浏览器不支持屏幕共享');
            }
            localStream = await navigator.mediaDevices.getDisplayMedia({
                video: { cursor: 'always' },
                audio: false
            });
            // 用户通过浏览器原生按钮停止共享时同步收尾
            localStream.getVideoTracks()[0].onended = stopSharing;
            role = 'sender';
            var response = await fetch('/api/create-room', { method: 'POST' });
            if (!response.ok) throw new Error('创建房间失败');
            var data = await response.json();
            var code = data && data.roomCode;
            if (!code) throw new Error('创建房间返回异常');
            // SignalR 不支持可选参数，首次加入也要显式传 null 令牌
            await connection.invoke('JoinDesktopShareRoom', code, role, null);
        } catch (error) {
            console.error('开始分享失败:', error);
            releaseMedia();
            startShareBtn.disabled = false;
            toast('无法开始分享：' + error.message, 'error');
        }
    });

    // ------------------------------ 观看者 ------------------------------
    joinShareBtn.addEventListener('click', async function () {
        var code = window.normalizeCode(joinCodeInput ? joinCodeInput.value : '');
        if (!window.isValidCode(code)) {
            toast('请输入 4-6 位字母或数字分享码', 'error');
            return;
        }

        joinShareBtn.disabled = true;
        role = 'receiver';
        try {
            if (connection.state !== signalR.HubConnectionState.Connected) {
                await startConnection();
            }
            if (connection.state !== signalR.HubConnectionState.Connected) {
                throw new Error('实时连接未建立，请稍后重试');
            }
            // SignalR 不支持可选参数，首次加入也要显式传 null 令牌
            await connection.invoke('JoinDesktopShareRoom', code, role, null);
        } catch (error) {
            console.error('加入失败:', error);
            joinShareBtn.disabled = false;
            toast('加入失败：' + error.message, 'error');
        }
    });

    if (joinCodeInput) {
        joinCodeInput.addEventListener('input', function () {
            this.value = window.normalizeCode(this.value).replace(/[^A-Z0-9]/g, '');
        });
        joinCodeInput.addEventListener('keydown', function (event) {
            if (event.key === 'Enter') joinShareBtn.click();
        });
    }

    // ------------------------------ WebRTC 辅助 ------------------------------
    function createPeerConnection() {
        if (peerConnection) peerConnection.close();

        isRemoteDescriptionSet = false;
        candidateQueue = [];

        peerConnection = new RTCPeerConnection(rtcConfig);

        // 轨道变化（初始视频、麦克风开关）都由这里统一发起协商，走 perfect negotiation
        peerConnection.onnegotiationneeded = async function () {
            try {
                makingOffer = true;
                var offer = await peerConnection.createOffer();
                await peerConnection.setLocalDescription(offer);
                sendMessage({ type: 'offer', sdp: offer.sdp });
            } catch (error) {
                console.error('创建 Offer 失败:', error);
                toast('建立连接失败：' + error.message, 'error');
            } finally {
                makingOffer = false;
            }
        };

        peerConnection.oniceconnectionstatechange = function () {
            if (!peerConnection) return;

            var state = peerConnection.iceConnectionState;
            if (state === 'connected' || state === 'completed') {
                setStatus('正在观看', 'success');
            } else if (state === 'disconnected') {
                setStatus('连接中断', 'warning');
            } else if (state === 'failed') {
                setStatus('连接失败', 'danger');
            }
        };

        peerConnection.onicecandidate = function (event) {
            if (event.candidate) {
                sendMessage({ type: 'candidate', candidate: event.candidate });
            }
        };

        peerConnection.ontrack = function (event) {
            // 语音单独走 audio 元素，不能覆盖视频画面
            if (event.track.kind === 'audio') {
                if (!remoteAudio) return;
                remoteAudio.srcObject = event.streams && event.streams[0] ? event.streams[0] : new MediaStream([event.track]);
                remoteAudio.play().catch(function () { toast('浏览器拦截了声音，点击页面任意位置即可播放', 'info'); });
                return;
            }

            if (!remoteVideo) return;

            if (event.streams && event.streams[0]) {
                remoteVideo.srcObject = event.streams[0];
            } else {
                var stream = new MediaStream();
                stream.addTrack(event.track);
                remoteVideo.srcObject = stream;
            }

            remoteVideo.play().catch(function (error) {
                console.warn('自动播放被浏览器拦截:', error);
            });
        };

        if (localStream) {
            localStream.getTracks().forEach(function (track) {
                peerConnection.addTrack(track, localStream);
            });
        }

        // 麦克风先于连接开启时，把语音轨道一并放进初始 Offer
        if (voice) voice.attachTo(peerConnection);
    }

    // 语音通话：麦克风开关交给独立模块，轨道变化由 onnegotiationneeded 自动协商
    if (micToggleBtn) {
        voice = window.initDesktopVoice({
            button: micToggleBtn,
            label: micLabel,
            getPeerConnection: function () { return peerConnection; },
            ensurePeerConnection: function () { if (!peerConnection) createPeerConnection(); },
            toast: toast
        });
    }

    function sendMessage(message) {
        if (!roomCode || connection.state !== signalR.HubConnectionState.Connected) return;
        connection.invoke('SendWebRTCMessage', roomCode, message).catch(function (error) {
            console.error('发送信令失败:', error);
        });
    }

    // ------------------------------ 通用操作 ------------------------------
    function releaseMedia() {
        if (voice) voice.release();
        if (localStream) {
            localStream.getTracks().forEach(function (track) { track.stop(); });
            localStream = null;
        }
        if (peerConnection) {
            peerConnection.close();
            peerConnection = null;
        }
    }

    function stopSharing() {
        releaseMedia();

        // 服务端目前没有"离开房间"接口，重载页面会触发连接断开并清理房间成员，
        // 这也是最省事且不会留下僵尸房间的收尾方式。
        window.location.reload();
    }

    if (stopShareBtn) stopShareBtn.addEventListener('click', stopSharing);

    window.bindCopyButton(copyShareCodeBtn, function () {
        return shareCodeDisplay ? shareCodeDisplay.value : '';
    }, '已复制分享码');

    if (fullscreenBtn && remoteVideo) {
        fullscreenBtn.addEventListener('click', function () {
            if (remoteVideo.requestFullscreen) {
                remoteVideo.requestFullscreen();
            }
        });
    }

    window.addEventListener('beforeunload', function () {
        releaseMedia();
        try { connection.stop(); } catch (e) { /* 关闭期忽略 */ }
    });
});
