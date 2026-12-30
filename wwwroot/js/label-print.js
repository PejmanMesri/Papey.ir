(function () {
    'use strict';
    var styleId = 'papey-label-paper-size';
    function getLabel() {
        return document.querySelector('.shipping-label[data-print-ready="true"]');
    }
    function fitLabel(label) {
        var content = label.querySelector('.label-content');
        if (!content) return;
        var sizes = [18, 17, 16, 15, 14, 13, 12, 11, 10, 9, 8];
        content.style.fontSize = '';
        for (var i = 0; i < sizes.length; i++) {
            content.style.fontSize = sizes[i] + 'px';
            if (content.scrollHeight <= content.clientHeight) return;
        }
    }
    function prepare() {
        var label = getLabel();
        if (!label) return false;
        fitLabel(label);
        var style = document.getElementById(styleId);
        if (!style) {
            style = document.createElement('style');
            style.id = styleId;
            (document.head || document.body).appendChild(style);
        }
        style.textContent = '@page { size: 76.2mm 152.4mm; margin: 0; }' +
            '@media print {' +
            'html,body{direction:ltr!important;width:76.2mm!important;min-width:0!important;max-width:76.2mm!important;height:152.4mm!important;min-height:0!important;margin:0!important;padding:0!important;background:white!important;overflow:hidden!important;}' +
            '.shipping-label{display:block!important;position:static!important;float:none!important;transform:none!important;direction:rtl!important;color:black!important;background:white!important;visibility:visible!important;opacity:1!important;width:76.2mm!important;max-width:76.2mm!important;min-width:0!important;height:152.4mm!important;max-height:152.4mm!important;margin:0!important;padding:4mm!important;box-sizing:border-box!important;overflow:hidden!important;page-break-after:avoid!important;break-after:avoid!important;}' +
            '.no-print,#blazor-error-ui,dialog{display:none!important;}' +
            '}';
        return true;
    }
    function clear() { document.getElementById(styleId)?.remove(); }
    window.addEventListener('beforeprint', prepare);
    window.addEventListener('afterprint', clear);
    window.papey = window.papey || {};
    window.papey.printShippingLabel = async function () {
        if (document.fonts) await document.fonts.ready;
        if (!prepare()) return false;
        window.print();
        return true;
    };
})();
