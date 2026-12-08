// ============================================================================
// 全站通用脚本
// 职责：导航高亮、HTML 转义、轻量 Toast、剪贴板复制。
// 其余页面脚本都依赖这里暴露的 window.escapeHtml / window.showToast。
// ============================================================================

(function () {
    'use strict';

    /**
     * 转义 HTML，凡是要拼进 innerHTML 的用户数据（文件名、文本）都必须先过这里，
     * 否则恶意文件名可以注入 <img onerror=...> 造成存储型 XSS。
     */
    window.escapeHtml = function (value) {
        return String(value ?? '').replace(/[&<>"']/g, function (ch) {
            return {
                '&': '&amp;',
                '<': '&lt;',
                '>': '&gt;',
                '"': '&quot;',
                "'": '&#39;'
            }[ch];
        });
    };

    /**
     * 取件码统一去空格转大写，避免大小写/空白导致找不到房间。
     */
    window.normalizeCode = function (value) {
        return (value || '').trim().toUpperCase();
    };

    /**
     * 取件码格式校验（4-6 位字母或数字），需与服务端 SafePath 校验保持一致。
     */
    window.isValidCode = function (code) {
        return /^[A-Z0-9]{4,6}$/.test(code);
    };

    /**
     * 字节数格式化为人类可读大小。
     */
    window.formatSize = function (bytes) {
        if (!bytes) return '0 B';
        var units = ['B', 'KB', 'MB', 'GB', 'TB'];
        var index = Math.min(Math.floor(Math.log(bytes) / Math.log(1024)), units.length - 1);
        return (bytes / Math.pow(1024, index)).toFixed(index === 0 ? 0 : 2) + ' ' + units[index];
    };

    /**
     * 轻量 Toast，替代打断式 alert。
     * @param {string} message 提示内容（按纯文本处理，不会解析 HTML）
     * @param {'info'|'success'|'error'} type 类型
     * @param {number} timeout 自动关闭时间（毫秒）
     */
    window.showToast = function (message, type, timeout) {
        var stack = document.querySelector('.toast-stack');
        if (!stack) {
            stack = document.createElement('div');
            stack.className = 'toast-stack';
            document.body.appendChild(stack);
        }

        var toast = document.createElement('div');
        toast.className = 'app-toast is-' + (type || 'info');
        toast.setAttribute('role', 'status');

        var icon = type === 'success' ? 'bi-check-circle-fill'
            : type === 'error' ? 'bi-exclamation-octagon-fill'
                : 'bi-info-circle-fill';

        toast.innerHTML = '<i class="bi ' + icon + '"></i><span></span>';
        // 使用 textContent 而不是拼接 HTML，避免提示内容本身成为注入点。
        toast.querySelector('span').textContent = message;

        stack.appendChild(toast);

        var life = typeof timeout === 'number' ? timeout : 2600;
        window.setTimeout(function () {
            toast.style.opacity = '0';
            toast.style.transform = 'translateY(6px)';
            window.setTimeout(function () { toast.remove(); }, 180);
        }, life);
    };

    /**
     * 复制文本，优先使用异步剪贴板 API，失败时回退到临时 textarea。
     * @returns {Promise<boolean>}
     */
    window.copyText = function (text) {
        if (navigator.clipboard && window.isSecureContext) {
            return navigator.clipboard.writeText(text).then(function () { return true; }).catch(function () {
                return fallbackCopy(text);
            });
        }
        return Promise.resolve(fallbackCopy(text));
    };

    /**
     * 把文本（通常是分享链接）渲染成二维码。
     * 页面需先引入 qrcode.min.js；库缺失或容器不存在时静默跳过，不影响主流程。
     */
    window.renderQr = function (container, text) {
        if (!container || !text || typeof QRCode === 'undefined') return;
        container.innerHTML = '';
        new QRCode(container, {
            text: text,
            width: 160,
            height: 160,
            correctLevel: QRCode.CorrectLevel.M
        });
    };

    /**
     * 给"复制"按钮绑定通用逻辑：取文本、写剪贴板、Toast 反馈。
     * @param {HTMLElement|null} button 复制按钮
     * @param {() => string} getText 返回要复制的文本
     * @param {string} okMessage 复制成功提示
     */
    window.bindCopyButton = function (button, getText, okMessage) {
        if (!button) return;

        button.addEventListener('click', function () {
            var text = typeof getText === 'function' ? getText() : '';
            if (!text) return;

            Promise.resolve(window.copyText ? window.copyText(text) : false).then(function (ok) {
                window.showToast(ok ? okMessage : '复制失败，请手动复制', ok ? 'success' : 'error');
            });
        });
    };

    function fallbackCopy(text) {
        var textarea = document.createElement('textarea');
        textarea.value = text;
        textarea.setAttribute('readonly', '');
        textarea.style.position = 'fixed';
        textarea.style.opacity = '0';
        document.body.appendChild(textarea);
        textarea.select();

        var ok = false;
        try {
            ok = document.execCommand('copy');
        } catch (e) {
            ok = false;
        }
        textarea.remove();
        return ok;
    }

    // 自动高亮当前导航项（使用精确路径匹配，避免 /Send 命中 /SendText）
    document.addEventListener('DOMContentLoaded', function () {
        var path = window.location.pathname.replace(/\/+$/, '') || '/';
        document.querySelectorAll('.navbar-nav .nav-link').forEach(function (link) {
            var href = (link.getAttribute('href') || '').replace(/\/+$/, '') || '/';
            if (href === path) {
                link.classList.add('active');
                link.setAttribute('aria-current', 'page');
            }
        });
    });
})();
