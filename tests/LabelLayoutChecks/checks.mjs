import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
const handlers = {};
let printed = 0, style, labelExists = true, contentStyle = {}, currentSize = 13;
const content = {
    style: new Proxy(contentStyle, {
        set(target, property, value) {
            target[property] = value;
            if (property === 'fontSize') currentSize = parseFloat(value) || 13;
            return true;
        }
    }),
    get scrollHeight() { return currentSize <= 12 ? 140 : 190; },
    get clientHeight() { return 150; }
};
const label = { querySelector: selector => selector === '.label-content' ? content : null };
const document = {
    fonts: { ready: Promise.resolve() },
    querySelector: () => labelExists ? label : null,
    getElementById: () => style,
    createElement: () => ({ remove() { style = undefined; } }),
    head: { appendChild(value) { style = value; } }
};
const window = { addEventListener(name, handler) { handlers[name] = handler; }, print() { printed++; } };
vm.runInNewContext(readFileSync(new URL('../../wwwroot/js/label-print.js', import.meta.url), 'utf8'),
    { window, document, Number, Math, parseFloat });
await window.papey.printShippingLabel();
assert.equal(printed, 1);
assert.equal(contentStyle.fontSize, '12px');
assert.match(style.textContent, /@page \{ size: 60mm 30mm; margin: 0; \}/);
assert.match(style.textContent, /width:60mm!important/);
assert.match(style.textContent, /height:30mm!important/);
assert.match(style.textContent, /padding:2mm!important/);
assert.match(style.textContent, /html,body\{direction:ltr!important/);
assert.match(style.textContent, /\.shipping-label\{[^}]*direction:rtl!important/);
assert.match(style.textContent, /\.no-print,#blazor-error-ui,dialog\{display:none!important;\}/);
handlers.afterprint();
assert.equal(style, undefined);
labelExists = false;
handlers.beforeprint();
assert.equal(style, undefined);
await window.papey.printShippingLabel();
assert.equal(printed, 1);
labelExists = true;
await window.papey.printShippingLabel();
assert.equal(printed, 2);
assert.equal(contentStyle.fontSize, '12px');
console.log('PASS: Shipping label forces a 3x6 cm (60x30 mm) landscape page, anchors RTL content inside the label, shrinks long text to fit, hides admin controls, and cleans up print-only CSS. No physical printing.');
