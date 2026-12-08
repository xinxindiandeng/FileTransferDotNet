// ============================================================================
// 桌面共享：语音通话
// 由 desktop-share.js 初始化时调用 initDesktopVoice()，复用同一个 PeerConnection
// 与 SignalR 信令：开/关麦克风只增删音频轨道，重协商由主文件的
// onnegotiationneeded（perfect negotiation）统一处理。
// ============================================================================

/**
 * @param {{
 *   button: HTMLElement,
 *   label: HTMLElement|null,
 *   getPeerConnection: () => RTCPeerConnection|null,
 *   ensurePeerConnection: () => void,
 *   toast: (message: string, type?: string) => void
 * }} options
 */
window.initDesktopVoice = function (options) {
    'use strict';

    var micStream = null;
    var audioSender = null;

    function render() {
        var button = options.button;
        var enabled = !!micStream;

        button.classList.toggle('btn-success', enabled);
        button.classList.toggle('btn-outline-secondary', !enabled);
        button.setAttribute('aria-pressed', enabled ? 'true' : 'false');
        button.title = enabled ? '关闭语音' : '开启语音';

        var icon = button.querySelector('i');
        if (icon) icon.className = 'bi me-1 ' + (enabled ? 'bi-mic-fill' : 'bi-mic-mute');
        if (options.label) options.label.textContent = enabled ? '关闭语音' : '开启语音';
    }

    function stopStream() {
        if (micStream) {
            micStream.getTracks().forEach(function (track) { track.stop(); });
        }
        micStream = null;
        audioSender = null;
        render();
    }

    async function toggle() {
        var button = options.button;
        button.disabled = true;

        try {
            if (micStream) {
                // 关闭语音：移除发送轨道，主连接会自动重新协商
                var connection = options.getPeerConnection();
                if (audioSender && connection) {
                    connection.removeTrack(audioSender);
                    audioSender = null;
                }
                stopStream();
            } else {
                if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
                    throw new Error('当前浏览器不支持麦克风');
                }

                micStream = await navigator.mediaDevices.getUserMedia({ audio: true });

                // 可能先开语音、后收到 Offer，此时先把连接建好再挂轨道
                options.ensurePeerConnection();
                var pc = options.getPeerConnection();
                if (pc) {
                    audioSender = pc.addTrack(micStream.getAudioTracks()[0], micStream);
                }
                options.toast('语音已开启', 'success');
            }
        } catch (error) {
            console.error('切换麦克风失败:', error);
            // 失败时回滚到未开麦，避免 UI 显示已开启却没有声音
            stopStream();
            options.toast('无法使用麦克风：' + error.message, 'error');
        } finally {
            button.disabled = false;
            render();
        }
    }

    options.button.addEventListener('click', toggle);

    return {
        /** 连接重建后把已有麦克风轨道挂回新连接 */
        attachTo: function (pc) {
            if (micStream) audioSender = pc.addTrack(micStream.getAudioTracks()[0], micStream);
        },
        release: stopStream
    };
};
