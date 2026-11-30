// SPDX-License-Identifier: AGPL-3.0-only
import assert from 'node:assert/strict';
import { evaluate } from '../../scripts/evaluate-replay.mjs';
const hash='a'.repeat(64);
const manifest={version:1, videoSha256:hash, windows:[
    {id:'a',start:0,end:1,source:'Hello.'},
    {id:'b',start:1,end:2,source:'Can I help?'},
    {id:'blank',start:2,end:3,source:''}
]};
const records=[
    'replay start: engine=NanoLocal; sha256='+hash+'; start=0; length=3; clock=1000',
    'replay frame: index=0; media=0.000; capture=1000',
    '#1 trace confirm: session=0; capture=1000; tick=1050; source="Hello."',
    '#1 trace show: session=0; tick=1100; capture=1000; version=1; duration=15000; source="Hello."; target="أهلا"',
    '#1 trace show: session=0; tick=1300; capture=1000; version=2; duration=15000; source="Hello."; target="أهلا"',
    'replay frame: index=1; media=1.000; capture=2000',
    'trace clear: session=0; tick=2200; version=3',
    'replay frame: index=2; media=2.000; capture=3000',
    '#2 trace show: session=0; tick=3100; capture=2000; version=4; duration=100; source="Can I help?"; target="أساعدك؟"',
    'replay frame: index=3; media=3.000; capture=4000',
    'replay end: exit=0; clock=4100'
];
const log = records.map((r,i)=>'[2026-11-30 00:00:00.000] [seq='+(i+1)+'] '+r).join('\n');
const report=evaluate(log,manifest);
assert.equal(report.coverage,.5);
assert.equal(report.missing,1);
assert.equal(report.p95FirstExactDispatchMs,100);
assert.equal(report.stalePriorSourceMs,300);
assert.equal(report.duplicateExactDispatches,1);
assert.equal(report.rows[2].blankMs,900);
assert.throws(()=>evaluate(log.replace('[seq=4]','[seq=44]'),manifest),/sequence/);
assert.throws(()=>evaluate(log.split('\n').slice(0,-1).join('\n'),manifest),/Incomplete/);
assert.throws(()=>evaluate(log,{...manifest,videoSha256:'b'.repeat(64)}),/SHA256/);
assert.throws(()=>evaluate(log,{...manifest,windows:[{id:'x',start:0,end:5,source:'Hello.'}]}),/outside/);
console.log('Replay evaluator checks passed');
