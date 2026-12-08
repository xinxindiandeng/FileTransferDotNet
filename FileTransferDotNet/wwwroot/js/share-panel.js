// ============================================================================
// 分享面板：把取件码渲染成分享链接 + 二维码
// 文件 / 文本 / 桌面共享三个发送端页面共用；页面没有二维码库时会自动跳过绘制。
// 依赖：common.js 的 renderQr / bindCopyButton（必须先于本文件引入）
// ============================================================================

/**
 * 绑定页面上的分享面板。
 * @param {{path: string, linkInputId: string, qrId: string, copyBtnId?: string}} config
 *        path 为接收页路径，例如 '/Receive'、'/ReceiveText'
 * @returns {{update: (code: string) => string}|null} update 返回生成好的链接
 */
window.createSharePanel = function (config) {
    'use strict';

    var linkInput = document.getElementById(config.linkInputId);
    var qrBox = document.getElementById(config.qrId);
    var copyBtn = config.copyBtnId ? document.getElementById(config.copyBtnId) : null;

    // 页面上没有对应元素时不初始化，调用方按需判空
    if (!linkInput && !qrBox) return null;

    function update(code) {
        var link = window.location.origin + config.path + '?code=' + encodeURIComponent(code);
        if (linkInput) linkInput.value = link;
        window.renderQr(qrBox, link);
        return link;
    }

    window.bindCopyButton(copyBtn, function () {
        return linkInput ? linkInput.value : '';
    }, '已复制分享链接');

    return { update: update };
};
