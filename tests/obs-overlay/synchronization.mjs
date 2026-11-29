// SPDX-License-Identifier: AGPL-3.0-only
// Exercise the actual embedded OBS script with a minimal DOM and fake clock.
// This tests event/timer semantics, not Chromium layout or OBS paint.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
const html = fs.readFileSync(new URL('../../src/Targemly.Core/Resources/obs-overlay.html', import.meta.url), 'utf8');
const script = html.match(/<script>([\s\S]*?)<\/script>/)[1];
let clock = 10000, nextTimer = 0;
const timers = new Map(), handlers = new Map(), nodes = new Map();
const makeNode = () => ({
    style: {}, className: '', hidden: false, textContent: '',
    classList: { contains(name) { return nodes.get('line').className.split(' ').includes(name); } }
});
for (const id of ['line', 'current-line', 'previous-line', 'zone-layer']) nodes.set(id, makeNode());
class FakeEvents { addEventListener(name, fn) { handlers.set(name, fn); } }
vm.runInNewContext(script, {
    document: { getElementById: id => nodes.get(id), documentElement: { clientHeight: 1080 } },
    location: { search: '' }, URLSearchParams, EventSource: FakeEvents,
    Date: { now: () => clock },
    setTimeout(fn, delay) { const id = ++nextTimer; timers.set(id, { fn, at: clock + delay }); return id; },
    clearTimeout(id) { timers.delete(id); },
    console
});
function emit(name, data = {}) { handlers.get(name)({ data: JSON.stringify(data) }); }
function visible() { return nodes.get('line').className.includes('on'); }
function advance(ms) {
    clock += ms;
    for (const [id, timer] of [...timers]) if (timer.at <= clock) { timers.delete(id); timer.fn(); }
}
emit('open');
emit('subtitle', { text: 'أهلا', revision: 1, duration: 15000, expiresAt: clock + 200 });
assert.equal(visible(), true);
advance(199); assert.equal(visible(), true);
advance(1); assert.equal(visible(), false, 'delayed SSE cannot restart full display timer');
emit('subtitle', { text: 'قديم', revision: 2, duration: 15000, expiresAt: clock - 1 });
assert.equal(visible(), false, 'expired payload not displayed');
emit('subtitle', { text: 'جديد', revision: 4, duration: 15000, expiresAt: clock + 15000 });
emit('clear', { revision: 3 });
assert.equal(visible(), true, 'stale clear cannot erase newer caption');
emit('subtitle', { text: 'قديم', revision: 2, duration: 15000, expiresAt: clock + 15000 });
assert.equal(nodes.get('current-line').textContent, 'جديد', 'stale show rejected');
emit('error'); assert.equal(visible(), false, 'disconnect hides caption');
emit('open');
emit('subtitle', { text: 'رجع', revision: 1, duration: 15000, expiresAt: clock + 15000 });
assert.equal(visible(), true, 'restarted server can begin new revision sequence');
emit('clear', { revision: 2 }); assert.equal(visible(), false);
emit('subtitle', { text: 'قديم' , duration: 15000 }); assert.equal(visible(), true, 'legacy payload compatible');
console.log('OBS event synchronization checks passed');
