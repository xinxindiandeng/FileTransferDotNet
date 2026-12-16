// ============================================================================
// 文件传输 P2P 会话：SignalR 交换信令 + WebRTC DataChannel 直传文件内容
//
// 角色约定（与桌面共享一致）：
//   sender   —— 建 DataChannel 并主动发 Offer，是"非礼貌方"
//   receiver —— 只应答，是"礼貌方"，冲突时回滚自己的描述
//
// 数据协议（同一个有序可靠通道）：
//   控制消息  JSON 字符串：{kind:'start'|'end'|'done', ...}
//   文件内容  二进制 ArrayBuffer 分片，顺序紧跟在 start 之后
//
// 端到端加密由 WebRTC DTLS 自带，这里不做任何应用层加密或密钥交换。
// 依赖：signalr.min.js（_Layout 全局引入）
// ============================================================================

(function () {
    'use strict';

    // 16KB 接近 SCTP 单条消息的安全值，再大浏览器可能拆包或直接报错。
    var CHUNK_SIZE = 16 * 1024;
    // 发送端缓冲高/低水位：积压超过 1MB 就暂停读文件，降到 256KB 再继续。
    var BUFFER_HIGH = 1024 * 1024;
    var BUFFER_LOW = 256 * 1024;
    var DEFAULT_ICE = [{ urls: 'stun:stun.l.google.com:19302' }];

    /**
     * 创建一个文件传输会话。
     * @param {{
     *   role: 'sender'|'receiver',
     *   code: string,
     *   ensureRoom?: boolean,
     *   onStatus?: (text: string, level?: string) => void,
     *   onError?: (message: string) => void,
     *   onChannelOpen?: () => void,
     *   onChannelClose?: () => void,
     *   onControl?: (message: object) => void,
     *   onChunk?: (buffer: ArrayBuffer) => void
     * }} config
     */
    window.createWebRTCFileSession = function (config) {
        config = config || {};

        var role = config.role;
        var code = (config.code || '').toUpperCase();
        var onStatus = config.onStatus || function () {};
        var onError = config.onError || function () {};
        var onChannelOpen = config.onChannelOpen || function () {};
        var onChannelClose = config.onChannelClose || function () {};
        var onControl = config.onControl || function () {};
        var onChunk = config.onChunk || function () {};

        var connection = null;
        var pc = null;
        var dc = null;
        var joined = false;
        var closed = false;
        var joinError = null;
        var creatingPeer = null;
        var reconnectToken = null;

        // perfect negotiation 状态，和 desktop-share.js 同一套处理方式。
        var makingOffer = false;
        var ignoreOffer = false;
        var isSettingRemoteAnswerPending = false;
        var isRemoteDescriptionSet = false;
        var candidateQueue = [];

        // ICE 配置只取一次；接口失败时退回公共 STUN，保证内网直连仍可尝试。
        var icePromise = fetch('/api/config/ice-servers')
            .then(function (res) { return res.ok ? res.json() : null; })
            .then(function (servers) {
                return Array.isArray(servers) && servers.length > 0 ? servers : DEFAULT_ICE;
            })
            .catch(function () { return DEFAULT_ICE; });

        // ------------------------------ 信令连接 ------------------------------

        function buildConnection() {
            var conn = new signalR.HubConnectionBuilder()
                .withUrl('/signalr/file-transfer')
                .withAutomaticReconnect()
                .build();

            conn.on('joined', function (data) {
                joined = true;
                reconnectToken = data && data.reconnectToken;

                // 传输中重连不要覆盖进度提示
                if (!(dc && dc.readyState === 'open')) {
                    onStatus(role === 'sender' ? '等待接收方输入取件码接入' : '等待发送方接入', 'info');
                }

                // 接收方可能已经在房间里：主动查一次，避免错过 peer-joined。
                if (role === 'sender') checkPeerOnline();
            });

            // 自动重连是新 connectionId，服务端房间成员已随旧连接清理，凭令牌重新入房。
            conn.onreconnected(function () {
                if (closed || !joined) return;

                conn.invoke('JoinDesktopShareRoom', code, role, reconnectToken).catch(function (error) {
                    console.warn('重连后重新加入房间失败:', error);
                });
            });

            conn.on('peer-joined', function () {
                if (closed) return;

                if (role === 'sender') {
                    // 只有 sender 建通道并协商；每次新对端都重建连接，兼容对方刷新页面。
                    onStatus('接收方已接入，正在建立 P2P 连接', 'info');
                    createPeerConnection();
                } else {
                    onStatus('发送方已接入，等待建立连接', 'info');
                }
            });

            conn.on('webrtc-message', handleSignalMessage);

            conn.on('error', function (data) {
                var message = typeof data === 'string' ? data : (data && data.message) || '发生未知错误';
                if (!joined) joinError = message;
                onStatus(message, 'error');
            });

            conn.onclose(function () {
                // 通道一旦建好就不再依赖信令，断线只在"还没连上"时才是致命问题。
                if (!closed && !(dc && dc.readyState === 'open')) {
                    onStatus('信令连接已断开，请刷新页面重试', 'error');
                }
            });

            return conn;
        }

        function checkPeerOnline() {
            // 通道已打通说明 P2P 正常，重连触发的 joined 不应把连接推倒重建
            if (dc && dc.readyState === 'open') return;

            fetch('/api/room-info?code=' + encodeURIComponent(code))
                .then(function (res) { return res.ok ? res.json() : null; })
                .then(function (info) {
                    if (closed || !info || !info.receiverOnline) return;
                    createPeerConnection();
                })
                .catch(function () { /* 查询失败就依赖后续 peer-joined */ });
        }

        function sendSignal(message) {
            if (!connection || connection.state !== signalR.HubConnectionState.Connected) return;
            connection.invoke('SendWebRTCMessage', code, message).catch(function (error) {
                console.warn('发送信令失败:', error);
            });
        }

        // ------------------------------ WebRTC 协商 ------------------------------

        function createPeerConnection() {
            // 并发消息可能同时触发创建，复用在途的 Promise。
            if (creatingPeer) return creatingPeer;

            if (pc) {
                try { pc.close(); } catch (e) { /* 关闭期忽略 */ }
                pc = null;
            }
            dc = null;
            isRemoteDescriptionSet = false;
            candidateQueue = [];
            makingOffer = false;
            ignoreOffer = false;
            isSettingRemoteAnswerPending = false;

            creatingPeer = icePromise.then(function (servers) {
                if (closed) return;

                var peer = new RTCPeerConnection({ iceServers: servers });
                pc = peer;

                peer.onicecandidate = function (event) {
                    if (event.candidate) {
                        sendSignal({ type: 'candidate', candidate: event.candidate });
                    }
                };

                peer.onconnectionstatechange = function () {
                    if (peer !== pc) return;
                    var state = peer.connectionState;
                    if (state === 'connected') {
                        onStatus('P2P 已直连', 'success');
                    } else if (state === 'disconnected') {
                        onStatus('连接中断，正在尝试恢复', 'warning');
                    } else if (state === 'failed') {
                        onStatus('P2P 连接失败，严格 NAT 下需在服务端配置 TURN', 'error');
                    }
                };

                if (role === 'sender') {
                    // 建通道会触发 negotiationneeded，Offer 由它统一发出。
                    peer.onnegotiationneeded = handleNegotiationNeeded;
                    attachChannel(peer.createDataChannel('files', { ordered: true }));
                } else {
                    peer.ondatachannel = function (event) { attachChannel(event.channel); };
                }
            }).then(function () {
                creatingPeer = null;
            }, function (error) {
                creatingPeer = null;
                onError('创建连接失败：' + (error && error.message ? error.message : error));
            });

            return creatingPeer;
        }

        async function handleNegotiationNeeded() {
            if (!pc || role !== 'sender') return;

            try {
                makingOffer = true;
                var offer = await pc.createOffer();
                await pc.setLocalDescription(offer);
                sendSignal({ type: 'offer', sdp: offer.sdp });
            } catch (error) {
                onError('创建 Offer 失败：' + error.message);
            } finally {
                makingOffer = false;
            }
        }

        async function handleSignalMessage(message) {
            try {
                if (!pc) await createPeerConnection();
                if (!pc) return;

                if (message.type === 'candidate' && message.candidate) {
                    var candidate = new RTCIceCandidate(message.candidate);
                    if (isRemoteDescriptionSet) {
                        try {
                            await pc.addIceCandidate(candidate);
                        } catch (error) {
                            // 被忽略的 Offer 对应的 Candidate 失败是预期行为。
                            if (!ignoreOffer) console.warn('添加 ICE Candidate 失败:', error);
                        }
                    } else {
                        // 远端描述还没设置时先缓存，等 setRemoteDescription 之后再补。
                        candidateQueue.push(candidate);
                    }
                    return;
                }

                if (!message.sdp) return;

                var description = { type: message.type, sdp: message.sdp };
                var readyForOffer = !makingOffer &&
                    (pc.signalingState === 'stable' || isSettingRemoteAnswerPending);
                var offerCollision = description.type === 'offer' && !readyForOffer;

                // 只有接收方是礼貌方，冲突时让出发送方的 Offer。
                ignoreOffer = role !== 'receiver' && offerCollision;
                if (ignoreOffer) return;

                isSettingRemoteAnswerPending = description.type === 'answer';
                await pc.setRemoteDescription(new RTCSessionDescription(description));
                isSettingRemoteAnswerPending = false;
                isRemoteDescriptionSet = true;
                await flushCandidates();

                if (description.type === 'offer') {
                    var answer = await pc.createAnswer();
                    await pc.setLocalDescription(answer);
                    sendSignal({ type: 'answer', sdp: answer.sdp });
                }
            } catch (error) {
                onError('处理信令失败：' + (error && error.message ? error.message : error));
            }
        }

        async function flushCandidates() {
            while (candidateQueue.length > 0) {
                var candidate = candidateQueue.shift();
                try {
                    await pc.addIceCandidate(candidate);
                } catch (error) {
                    if (!ignoreOffer) console.warn('添加 ICE Candidate 失败:', error);
                }
            }
        }

        // ------------------------------ 数据通道 ------------------------------

        function attachChannel(channel) {
            dc = channel;
            // 二进制统一收成 ArrayBuffer，省掉 Blob 读取的一次异步拷贝。
            dc.binaryType = 'arraybuffer';
            dc.bufferedAmountLowThreshold = BUFFER_LOW;

            dc.onopen = function () {
                onStatus('P2P 已直连，开始传输', 'success');
                onChannelOpen();
            };

            dc.onclose = function () {
                onStatus('数据通道已关闭', 'warning');
                onChannelClose();
            };

            dc.onerror = function () {
                onError('数据通道发生错误，传输可能已中断');
            };

            dc.onmessage = function (event) {
                if (typeof event.data === 'string') {
                    var message = null;
                    try { message = JSON.parse(event.data); } catch (e) { return; }
                    onControl(message);
                } else {
                    onChunk(event.data);
                }
            };
        }

        function isChannelOpen() {
            return !!dc && dc.readyState === 'open';
        }

        function sendControl(message) {
            if (!isChannelOpen()) return false;
            dc.send(JSON.stringify(message));
            return true;
        }

        /**
         * 发送一个二进制分片；积压超过高水位时等待降到低水位再返回，
         * 避免把整个文件一次性灌进浏览器发送缓冲导致内存暴涨。
         */
        async function sendChunk(buffer) {
            if (!isChannelOpen()) throw new Error('数据通道已断开');
            dc.send(buffer);

            if (dc.bufferedAmount > BUFFER_HIGH) {
                await waitForDrain();
            }
        }

        function waitForDrain() {
            return new Promise(function (resolve) {
                var channel = dc;
                var done = false;

                function finish() {
                    if (done) return;
                    done = true;
                    channel.removeEventListener('bufferedamountlow', finish);
                    channel.removeEventListener('close', finish);
                    resolve();
                }

                channel.addEventListener('bufferedamountlow', finish);
                // 通道中途关闭时也要解掉等待，否则发送循环会永远挂住。
                channel.addEventListener('close', finish);
            });
        }

        // ------------------------------ 生命周期 ------------------------------

        async function start() {
            if (typeof signalR === 'undefined') {
                throw new Error('实时连接组件未加载');
            }

            // 自定义取件码没有走 create-room，显式建房（该接口受限流约束）。
            if (config.ensureRoom) {
                try {
                    await fetch('/api/create-room?code=' + encodeURIComponent(code), { method: 'POST' });
                } catch (e) {
                    /* 建房失败交给后面的加入流程报错 */
                }
            }

            connection = buildConnection();
            try {
                await connection.start();
            } catch (error) {
                throw new Error('连接信令服务失败：' + error.message);
            }

            // SignalR 不支持可选参数，首次加入也要显式传 null 令牌
            await connection.invoke('JoinDesktopShareRoom', code, role, null);

            if (!joined) {
                throw new Error(joinError || '加入房间失败');
            }
        }

        function close() {
            closed = true;

            if (dc) {
                try { dc.close(); } catch (e) { /* 关闭期忽略 */ }
                dc = null;
            }
            if (pc) {
                try { pc.close(); } catch (e) { /* 关闭期忽略 */ }
                pc = null;
            }
            if (connection) {
                try { connection.stop(); } catch (e) { /* 关闭期忽略 */ }
            }
        }

        return {
            chunkSize: CHUNK_SIZE,
            start: start,
            isChannelOpen: isChannelOpen,
            sendControl: sendControl,
            sendChunk: sendChunk,
            close: close
        };
    };
})();
