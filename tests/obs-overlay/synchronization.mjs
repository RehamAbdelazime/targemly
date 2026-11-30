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
    appendChild(child) { nodes.set(child.id, child); },
    remove() { nodes.delete(this.id); },
    classList: { contains(name) { return nodes.get('line').className.split(' ').includes(name); } }
});
for (const id of ['line', 'current-line', 'previous-line', 'zone-layer']) nodes.set(id, makeNode());
class FakeEvents { addEventListener(name, fn) { handlers.set(name, fn); } }
vm.runInNewContext(script, {
    document: { getElementById: id => nodes.get(id), createElement: makeNode, documentElement: { clientHeight: 1080 } },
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

const box = {left:.1,top:.1,right:.5,bottom:.3};
emit('zone', {slot:2,text:'مهمة',kind:'Mission',box,duration:5000});
emit('zone', {slot:3,text:'تنبيه',kind:'Notification',box,duration:5000});
const mission = nodes.get('zone-2'), notification = nodes.get('zone-3');
const timerCount = timers.size;
const mainSize = nodes.get('line').style.fontSize;
emit('zone-style', {slot:2,fontSize:54,background:25,bold:false,textColor:'cyan',alignment:'left'});
assert.equal(mission.style.fontSize,'5vh');
assert.equal(mission.style.background,'rgba(0,0,0,0.25)');
assert.equal(mission.style.fontWeight,'400');
assert.equal(mission.style.color,'#38BDF8');
assert.equal(mission.style.textAlign,'left');
assert.equal(notification.style.fontSize,'2.6vh');
assert.equal(nodes.get('line').style.fontSize,mainSize);
assert.equal(timers.size,timerCount,'style does not restart expiry');
emit('zone-clear',{slot:2});
emit('zone',{slot:2,text:'مهمة جديدة',kind:'Mission',box,duration:5000});
assert.equal(nodes.get('zone-2').style.fontSize,'5vh','style retained across captions');
emit('zone-style',{slot:2,reset:true});
assert.equal(nodes.get('zone-2').style.fontSize,'3vh');
assert.equal(nodes.get('zone-2').style.background,'');
assert.equal(nodes.get('zone-2').style.textAlign,'right');
emit('zone-style',{slot:4,fontSize:54,background:0,bold:true,textColor:'yellow',alignment:'center'});
emit('zone',{slot:4,text:'نص',kind:'Other',box,duration:5000});
assert.equal(nodes.get('zone-4').style.fontSize,'5vh','snapshot style can precede text');
console.log('Independent zone style checks passed');
