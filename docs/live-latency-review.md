# Live subtitle latency review — Nano Local baseline

Reviewed source: main 32d4d7ce8dc57b243865bfeb59785d96a1e49d7f, with subtitle-stability scheduler changes. This is a static review, not a Windows performance measurement.

## Findings and decisions

| Priority | Location | Finding | Decision |
|---|---|---|---|
| High | ReadScheduler / SubtitlePipeline | Previous-frame comparison could miss cumulative small changes; cached blank could persist; cached read timestamp used to be replaced by current frame time. | Fixed in 162c483; empty reuse 300 ms for Nano, comparison to last OCR, original capture timestamp. |
| High | WindowsOcrReader / ReadingFallback | Every normal Windows OCR read includes both raw and white-text preprocessing/OCR. Deep fallback can repeat this at 2x scale for strip and full crop (up to six recognitions). | Benchmark single-pass fast path with selective rescue; do not remove quality fallback blindly. |
| High | SubtitleStabilizer / ReadScheduler | Reused OCR text can count as another stabilizing observation. Incomplete text may be translated after only two frames; garbled candidate waits at least 700 ms. | Introduce fresh-read confirmation and bounded progressive reveal policy as a separately tested change. Avoid simply increasing all waits. |
| High | SubtitlePipeline | Strict on-screen result rejection means obsolete queued requests cannot be shown, yet some could still be inferred. Old OCR completion could repopulate cache after reset. | Skip obsolete queued work in strict live mode; guard session before scheduling, publishing read cache and accepting filtered results. |
| High | LineMetrics / SubtitleServer / OBS | TotalMs measures capture delivery to server dispatch (not source appearance or actual rendered OBS frame). Broadcast starts asynchronous writes. | Record delivery-to-queue, queue, inference and result-to-dispatch. Future end-to-end measurement by frame-aligned recording. |
| Medium | AppController / History / Desktop overlay | Synchronous archive write and history UI rebuild happen before desktop-overlay event. | Dispatch desktop subtitle event before history update; ignore stale callbacks for replaced pipeline. OBS server already dispatches earlier. |
| Medium | DesktopCaptureStreamSession / WindowCaptureService | GDI PrintWindow is synchronous, with fallback captures and full-frame allocation; direct capture uses realtime newest frame, but copies full BGRA. | Measure per-source acquisition and allocations before changing backends. |
| Medium | AppController.TryFindSubtitles / HybridReader | Auto region scans whole frame periodically; optional PP-OCR runs synchronously as rescue. Both can compete for CPU. | Compare manual crop versus auto, with same clip; measure optional OCR cost. |
| Medium | NanoRuntime | cache_prompt=false and serialized generation; several dialogue turns can queue against one native slot. | Only benchmark prefix caching if it preserves output and memory. Do not increase model size/parallel slots. |
| Medium | OBS overlay | Handler renders received text immediately; timers clear/retain old text, not a fixed delay before showing. Browser/OBS compositing is unmeasured. | Measure visual onset using same recorded frames, not a server timestamp alone. |

## Acceptance protocol

Use the same local gameplay clip, resolution, subtitle region, capture mode and OBS recording settings. Compare main with the feature branch, with warm model and at least 100 independent subtitle transitions; record first visible English, complete readable English and first matching Arabic separately. Report median/P95, missing captions, revisions per utterance, OCR errors, whole-process-tree CPU/RAM/VRAM, and OBS render/encode lag. Include quick dialogue, progressive reveal, bright backgrounds and choices. Test a manual region first, then automatic separately. A faster result with more mistranslations or missing captions is not a pass.

Targets (not measured guarantees): P95 <=500 ms from complete readable source to correct rendered Arabic on the streaming PC; no regression in quality or OBS frame loss; preserve model size and resource budget. No training changes in this branch.


## Additional hardening pass

Implemented in the draft PR:
- Fresh OCR observations only for Nano candidate confirmation. Pending candidates have a 120 ms reuse limit; cached blank reads have a 300 ms reuse limit. These are scheduler targets, not end-to-end guarantees.
- Pooled integral-image scratch memory and removed a per-pixel temporary array without changing the OCR threshold algorithm. Added deterministic pixel-by-pixel equivalence tests (strided inputs, different sizes and radii).
- Guarded source-session callbacks and startup completion; restart rebuilds the subtitle pipeline rather than retaining the old source's OCR cache.
- Desktop capture reconnect uses its own token and pacing state; explicit monitor selection does not switch to another screen.
- GDI monitor capture checks native return values, deselects the bitmap before GetDIBits, and releases resources in finally.
- Bounded OBS transport writes (16 pending per client, 2-second deadline), one encoding per broadcast, HTTP headers before events, and unchanged-style suppression.
- Atomic settings replacement, fixed log flush timeout signaling, incremental history UI updates, fewer repeated DPAPI reads, skipped character profile lookup for unlabeled dialogue and native queue telemetry.

## Scope and outstanding work

This pass is a targeted static source review of the capture, OCR, stabilization, translation, OBS transport/rendering, UI/history, storage, runtime and build paths. The repository inventory contains 158 tracked files at the initial review revision; a complete manual line-by-line review of every file has NOT been completed. No Windows gameplay, end-to-end OBS paint or streaming CPU/VRAM benchmark has been performed here.

Unvalidated/deferred: selective OCR rescue, native capture backend replacement, full-screen/window GDI refactor, background durable archive writer and backpressure, auto-region learner reset across source changes, cancellation stress testing, crash-proof Windows Job Object ownership, runtime binary integrity validation, prompt caching, full Gemini/legacy/cache regression suite and broader architecture cleanup. Keep the current model and existing translation output logic; do not ship or merge until CI and representative runtime measurements pass.
