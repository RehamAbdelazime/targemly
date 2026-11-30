// SPDX-License-Identifier: AGPL-3.0-only
// Evaluate application dispatch, not actual OBS presentation. Media windows
// must be annotated on the exact clean input clip before the run.
import fs from 'node:fs';
import { pathToFileURL } from 'node:url';
const norm = s => s.trim().replace(/\s+/gu, ' ').toLowerCase();
const fail = message => { throw new Error(message); };
const finite = n => Number.isFinite(n);
export function evaluate(log, manifest) {
    if (manifest.version !== 1 || !/^[a-f0-9]{64}$/i.test(manifest.videoSha256) ||
        !Array.isArray(manifest.windows) || !manifest.windows.length) fail('Invalid timeline manifest');
    const lines = log.split(/\r?\n/).filter(Boolean);
    const frames = [], events = [], confirmations = [];
    let hash, footer, seq = 0, first = true, endSeen = false;
    for (const line of lines) {
        const record = /^\[[^\]]+\] \[seq=(\d+)\] (.*)$/u.exec(line);
        if (!record || Number(record[1]) !== ++seq) fail('Missing, duplicate or unsequenced trace line');
        if (endSeen) fail('Unexpected data after replay end');
        const msg = record[2];
        let m;
        if (first) {
            first = false;
            m = /^replay start: engine=NanoLocal; sha256=([A-Fa-f0-9]{64});/.exec(msg);
            if (!m) fail('Missing replay start');
            hash = m[1].toLowerCase();
        }
        if ((m = /^replay frame: index=(\d+); media=(\d+(?:\.\d+)?); capture=(\d+)$/.exec(msg))) {
            const frame = { index: +m[1], media: +m[2], tick: +m[3] };
            const prior = frames.at(-1);
            if (frame.index !== frames.length || (prior && (prior.media >= frame.media || prior.tick > frame.tick)))
                fail('Nonmonotonic or missing frame');
            frames.push(frame);
        } else if ((m = /^#(\d+) trace show: session=(\d+); tick=(\d+); capture=(\d+); version=(\d+); duration=(\d+); source=("(?:[^"\\]|\\.)*"); target=("(?:[^"\\]|\\.)*")$/.exec(msg))) {
            events.push({ kind: 'show', request: +m[1], session: +m[2], tick: +m[3],
                capture: +m[4], version: +m[5], duration: +m[6], source: JSON.parse(m[7]), target: JSON.parse(m[8]) });
        } else if ((m = /^trace clear: session=(\d+); tick=(\d+); version=(\d+)$/.exec(msg))) {
            events.push({ kind: 'clear', session: +m[1], tick: +m[2], version: +m[3] });
        } else if ((m = /^#(\d+) trace confirm: session=(\d+); capture=(\d+); tick=(\d+); source=("(?:[^"\\]|\\.)*")$/.exec(msg))) {
            confirmations.push({ request: +m[1], session: +m[2], capture: +m[3], tick: +m[4], source: JSON.parse(m[5]) });
        } else if ((m = /^replay end: exit=(\d+); clock=(\d+)$/.exec(msg))) {
            footer = { exit: +m[1], tick: +m[2] }; endSeen = true;
        } else if (/^(?:#\d+ )?trace (?:show|clear|confirm):/.test(msg)) fail('Malformed display/confirmation trace');
    }
    if (hash !== manifest.videoSha256.toLowerCase()) fail('Video SHA256 mismatch');
    if (!footer || footer.exit !== 0 || frames.length < 2) fail('Incomplete or unsuccessful replay');
    if (events.some((e,i) => i && e.tick < events[i-1].tick)) fail('Nonmonotonic display events');
    const tickAt = media => {
        const f = frames.find(f => f.media >= media);
        if (!f || media < frames[0].media) fail('Annotation outside delivered frame range');
        return f.tick;
    };
    let lastEnd = -Infinity;
    const ids = new Set();
    const windows = manifest.windows.map(w => {
        if (typeof w.id !== 'string' || !w.id || ids.has(w.id) || typeof w.source !== 'string' ||
            !finite(w.start) || !finite(w.end) || w.start < lastEnd || w.end <= w.start ||
            (w.allowedPrefixes !== undefined && (!Array.isArray(w.allowedPrefixes) || w.allowedPrefixes.some(x => typeof x !== 'string' || !norm(x)))))
            fail('Invalid or overlapping annotation window');
        lastEnd = w.end; ids.add(w.id);
        return { ...w, from: tickAt(w.start), to: tickAt(w.end) };
    });
    const rows = windows.map((w, index) => {
        if (w.to <= w.from) fail('Window shorter than delivered frame resolution');
        const expected = norm(w.source), allowed = new Set([expected, ...(w.allowedPrefixes ?? []).map(norm)]);
        const old = new Set(windows.slice(0,index).map(x => norm(x.source)).filter(Boolean));
        let active = null;
        for (const e of events) {
            if (e.tick > w.from) break;
            active = e.kind === 'show' ? e : null;
        }
        const inside = events.filter(e => e.tick > w.from && e.tick < w.to);
        let cursor = w.from, exactMs = 0, staleMs = 0, unexpectedMs = 0, blankMs = 0, firstExact = null;
        function account(until) {
            if (active && active.tick + active.duration <= cursor) active = null;
            const visibleEnd = active ? Math.min(until, active.tick + active.duration) : cursor;
            const visibleMs = Math.max(0, visibleEnd - cursor);
            const source = active ? norm(active.source) : '';
            if (visibleMs && active.target.trim() && expected && source === expected) {
                exactMs += visibleMs;
                firstExact ??= cursor;
            } else if (visibleMs && !allowed.has(source)) {
                if (old.has(source)) staleMs += visibleMs;
                else unexpectedMs += visibleMs;
            }
            blankMs += until - cursor - visibleMs;
            cursor = until;
        }
        for (const e of inside) { account(e.tick); active = e.kind === 'show' ? e : null; }
        account(w.to);
        const shows = events.filter(e => e.kind === 'show' && e.tick >= w.from && e.tick < w.to);
        const exactShows = shows.filter(e => norm(e.source) === expected);
        const confirmed = confirmations.some(e => e.tick >= w.from && e.tick < w.to && norm(e.source) === expected);
        return { id: w.id, source: w.source, start: w.start, end: w.end, durationMs: w.to-w.from,
            confirmed, exactSourceDispatchMs: exactMs, missing: !!expected && exactMs === 0,
            firstExactDispatchLatencyMs: firstExact === null ? null : firstExact-w.from,
            stalePriorSourceMs: staleMs, unexpectedSourceMs: unexpectedMs, blankMs,
            duplicateExactDispatches: Math.max(0, exactShows.length - 1),
            outputs: shows.map(e => ({ source: e.source, target: e.target, tick: e.tick, captureToDispatchMs: e.tick-e.capture })) };
    });
    const spoken = rows.filter(r => norm(r.source));
    const latency = spoken.map(r => r.firstExactDispatchLatencyMs).filter(x => x !== null).sort((a,b)=>a-b);
    return { videoSha256: hash, frames: frames.length, traceLines: seq,
        scope: 'Annotated windows; exact source dispatch only, not translation accuracy or OBS paint',
        coverage: spoken.length ? (spoken.length-spoken.filter(r=>r.missing).length)/spoken.length : null,
        missing: spoken.filter(r=>r.missing).length,
        p95FirstExactDispatchMs: latency.length ? latency[Math.ceil(.95*latency.length)-1] : null,
        stalePriorSourceMs: rows.reduce((s,r)=>s+r.stalePriorSourceMs,0),
        unexpectedSourceMs: rows.reduce((s,r)=>s+r.unexpectedSourceMs,0),
        duplicateExactDispatches: rows.reduce((s,r)=>s+r.duplicateExactDispatches,0), rows };
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    try {
        const [trace, timeline, output] = process.argv.slice(2);
        if (!trace || !timeline || !output) fail('Usage: node evaluate-replay.mjs replay.log timeline.json report.json');
        const report = evaluate(fs.readFileSync(trace,'utf8'), JSON.parse(fs.readFileSync(timeline,'utf8')));
        fs.writeFileSync(output, JSON.stringify(report,null,2)+'\n', {flag:'wx'});
        console.log('Report written: '+output);
    } catch (e) { console.error(e.message); process.exitCode=1; }
}
