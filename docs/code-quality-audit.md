# Code quality audit — lifecycle and persistence pass

Scope: existing functionality only. No new text classification or priority policy; no model, prompt, inference parameter, cache key, or database schema changes. Based on feature/subtitle-stability at 2b3dba9. This is a targeted review, not a completed line-by-line review of the repository.

## Findings and implemented fixes

| Finding | Impact | Fix |
|---|---|---|
| Concurrent SSE publishers could enqueue a clear after updating state but before the older subtitle was broadcast | Old subtitles may reappear in OBS | Update snapshot and enqueue under one state lock; bounded FIFO per connection; reconnect gets current snapshot |
| Listener could register a late HTTP connection after Stop | Stale connection retained | Check listener identity at SSE registration; idempotent Start and synchronized Stop |
| Reconnect awaited native UVC cleanup then unconditionally called Start | Disposed capture may reopen hardware | Generation check, disposed guard, per-run callback token, deferred CTS disposal |
| Old zone callbacks could update the UI after zone rebuild | Incorrect UI state | Check coordinator identity when dispatched |
| Archive import accepted some invalid JSON roots as completed, or threw before disposing connection | Import skipped or archive unavailable | Validate root shape, keep marker absent on malformed legacy input, dispose on constructor failure |
| WinRT OCR assumed packed pixels | Padded stride could produce incorrect OCR | Pack only when necessary; validate unsafe native copy dimensions and pointer |
| UI history clipping could split UTF-16 pairs | Invalid text at serialization boundary | Preserve surrogate pairs and bound loaded UI entries |
| Cache failures were silent | No explanation for memory-only fallback | Log error type, canonicalize cache path; keep existing timeout and disk retention |

## Remaining risks (not fixed by this pass)

- Archive.Append executes synchronous SQLite work (FULL durability) from the UI history callback. Measure UI stalls before changing durability; design a single owned writer with explicit shutdown/drain semantics.
- History.SaveHistory chains a full snapshot task per accepted subtitle; may accumulate on a slow disk. Coalesce snapshots without dropping permanent archive entries, after shutdown tests.
- Cache migration is synchronous on first access; cache lock serializes cold reads, writes and migration. Persistent storage is disabled for the process after a storage error; recovery needs a deliberate retry/persistence design. No disk eviction.
- Desktop capture can overlap a previous native capture on reconnect. Verify Windows capture ownership and source-switch timing before changing the loop.
- Windows OCR runs raw and white-text passes; changing this heuristic could reduce recognition quality. Benchmark against recorded frames before skipping any pass.
- Nano shared runtime serializes all requests. Do not change ordering, prompt, or context rules during this refactor without behavior regression evidence.
- SubtitlePipeline and AppController still concentrate multiple responsibilities; characterize existing behaviors with tests before extracting components.
- Remaining full-file review includes WPF event lifetimes, cloud adapters, packaging, native dependencies and security.

## Validation

Prior audit commits 6ad25e5 and 622f921 and persistence commit b3a72da passed the Windows portable build workflow as observed during review. Subsequent SSE and UVC commits require their own checks. Added smoke tests for padded BGRA, native null pointer, Unicode clipping, malformed/repaired legacy archive import, and loopback SSE FIFO/snapshot. No real GPU, UVC device, OBS render timing or translation-corpus benchmark was executed by this review. Keep PR draft until all checks and real-device validation are complete.

## Architecture and ownership follow-up

- `LatestSnapshotWriter<T>` owns a single worker and a single pending replaceable snapshot. UI history can coalesce obsolete disk writes; append-only archive entries are not coalesced. Shutdown closes submissions and waits up to two seconds for history, with a diagnostic on timeout. Permanent archive writes remain synchronous and durability unchanged.
- Controller server startup and disposal share an ownership lock; binding is synchronous and cannot restart after controller disposal. Failed controller start takes the same cleanup path as Stop. Stale pipeline metrics/status/recovery callbacks are checked against the current pipeline; paused/disposed callbacks are rejected.
- Manual region/screen work has separate operation tokens, separate mutable OCR reader instances, and guarded output publication. Native OCR may still finish after cancellation; results are rejected. Stop, source/pipeline replacement and disconnect invalidate pending work. PP-OCR model sessions remain shared through the existing service factory.
- `AutoSubtitleLocator` isolates auto-region state, throttling and OCR reader ownership per source. Learned region and band are published as a coherent immutable snapshot; no changes to classifier rules or sampling intervals. Pause/resume restores configured live zones; explicit Stop clears remaining subtitle output.
- New smoke coverage: bounded snapshot queue, snapshot failure recovery, cancellation-ignoring backend for manual region/screen, locator throttle and fresh source state. Windows portable workflows succeeded for 50c2892 and 5b9cf07; d5e2eb7 was in progress at last check. No physical capture, GPU or extended-run measurement performed.

Further architecture work: permanent archive writer needs a lossless queue/shutdown contract and measurements; `SubtitlePipeline` still needs characterization tests before extracting stabilization/queue/publication responsibilities; WPF dispatcher callbacks and capture-source races require real integration tests. Separate reader construction cost and OCR contention should be benchmarked. No new features, classifier logic, model or prompt modifications.

## SubtitlePipeline decomposition

- Extracted `SubtitleFrameReader` (raw OCR cache, original capture timestamp, scheduler, failure recovery) and `SubtitleReadingFilter` (existing ordered OCR cleanup). Session validity and state mutation still use the original pipeline gate; native OCR stays outside it. No OCR heuristic changes.
- Extracted `SubtitleRequestQueue` (bounded waiting FIFO, revision eviction, expiry, latest-only pruning). The orchestrator retains in-flight worker and cancellation ownership. Revision matching runs once per waiting entry rather than twice. No new cross-zone priority policy.
- Extracted `SubtitleRecall` (last translated pairs and time-limited repeated source lookup) and centralized normal engine/pack publication metadata and metrics. The existing display guards and timing policy remain in the orchestrator. Recall uses a single timestamp per operation.
- The main pipeline is 969 lines at 2c7bfa4 (previously 1104 lines), with four separately testable internal components. No public pipeline signature changes. Smoke project has explicit internal visibility for direct component tests.
- Added regression coverage for OCR cache reuse, transient OCR failure, native OCR completion after reset, FIFO capacity and expiry, latest-visible filtering, and recall replacement/eviction/reset.
- Windows portable checks passed for c6bcc91, b67c6c2 and 9dd5b72 at time of review. The recall/publication commit requires its own validation. Full performance measurements and physical-device integration are still pending.

Remaining: the hold/revision decision flow, in-flight worker and callback ordering still share pipeline state; further separation needs more characterization coverage. Permanent archive writes, dependency/security review, native lifecycle and long-duration profiling remain open. This pass is not an exhaustive repository review.

## Security, dependencies and reliability pass

### Implemented

- Provider HTTP clients that carry API keys now reject redirects, including Gemini's custom x-goog-api-key header. Windows DPAPI remains scoped to the current user; temporary plaintext serialization buffers are zeroed. Managed strings and the live JSON object still contain secrets while in use; this is not protection against a compromised local account.
- OBS SSE remains loopback-only and checks the actual listener port and local Host header, rejecting missing, duplicate or foreign Host values (DNS rebinding mitigation). Existing local OBS URLs remain valid; custom hostname aliases are no longer accepted. No remote service or CORS enabled; other local processes can still read the unauthenticated overlay.
- ModelStore validates relative manifest paths, HTTPS, hash format, positive sizes and duplicate paths. Download headers have a timeout; resumed ranges must match the manifest. Body writes are bounded by expected size. Existing same-size files are hash-verified when DownloadAsync runs; PP-OCR files are checked before native loading. A corrupt mandatory PP-OCR model disables the strong reader and preserves Windows OCR; a corrupt optional English model falls back to the generic model. Existing size-only status checks remain, so corruption may not be visible until actual load or explicit verification.
- Nano's known baseline model hash is verified before each new native runtime launch, asynchronously and cancellably, within the existing startup deadline. No prompt, model weights or inference configuration changes. This adds startup disk I/O; it is not in the per-line hot path.
- Updater refuses symbolic links/junctions in the source or target tree rather than copying data through them. Portable packaging rejects more private log, database journal and backup filenames. User data and rollback backup policy unchanged. These checks do not constitute a signed distribution or protection from concurrent malicious filesystem modification.
- CI runs a direct/transitive NuGet advisory report, uploads JSON, and warns on High/Critical findings. It does not block the build solely for an advisory; review before merge. Checkout no longer persists GitHub credentials. No speculative package upgrades.

### Remaining trust boundaries

- Native llama-server.exe and DLLs have no independently trusted pinned runtime manifest/signature available in this repository. The model SHA256 is known, but local runtime imports and developer packaging still trust the selected runtime folder. Do not claim full native supply-chain verification. A signed/pinned upstream or developer-approved runtime manifest and real-device compatibility test are required.
- Native port reservation/release still has a race with local processes; authentication and template checks are not independent proof of endpoint ownership. No proof of exploitable remote exposure was established.
- No full secret-history scan, code-signing verification, penetration test, native CVE inventory or physical Windows/OBS runtime exercise has been completed. NuGet audit covers advisory data for resolved packages only, not all native binaries or the self-contained runtime. Logs/history/cache retain dialogue locally by existing design; DPAPI protects the key store only. Retention/encryption policy changes are out of scope.
- Tests added for manifest path rejection, same-size model corruption, bounded oversized response, replacement of corrupt model, local Host validation, and Nano hash rejection before launch. Windows portable build for e4d3d28 passed. Later commits require their own results. No performance figures claimed.

## November 29 live recording regression: progressive dialogue

The supplied diagnostic log shows incomplete source strings sent as separate requests, including requests #8 and #9, and a complete TV caption incorrectly rejected as a worse reread in the earlier #4 sequence. Nano inference was fast (roughly 105–109 ms for #8/#9), so the experiment targets OCR confirmation rather than inference settings.

- Nano live path opts into adaptive progressive confirmation. Incomplete/unpunctuated text needs matching fresh OCR observations and 280 ms without normalized text changes. Growing fragments do not count as stable repetitions. A clean sentence with terminal punctuation retains the existing immediate fast path. Existing garbled-read safeguards remain.
- Character-level prefix extension (including within the final word) bypasses fuzzy duplicate/worse-reread rejection for unfinished captions, and is recognized for replacement and in-flight cancellation. Clipped prefixes of longer visible captions are suppressed when sufficiently similar.
- Regression coverage reproduces the remote and Stay close sequences, the actual punctuation-free final OCR reading, duplicate punctuation, cached reads, and an end-to-end fake-translator pipeline. Other translation engines retain their previous stabilization policy.
- This is an experimental behavior change, not a proof of sentence completion: a reveal pause longer than 280 ms may still yield a provisional result, and fluctuating OCR can postpone unpunctuated text. The existing blank/clear timing is intentionally unchanged for this test to avoid confounding the comparison and introducing flicker. Real-game/OBS paint timing and GPU behavior still require a new recording. No weights, prompt or inference parameters changed.

## Latency experiment: bounded exact-source speculative inference

The previous stabilization experiment passed CI (run 46274209172), but the user reported that the translated caption still appears too late. Keep the 280 ms publication threshold for now so this experiment changes one variable at a time. Nano alone may start one tentative inference after two matching fresh OCR reads and at least 90 ms of unchanged source, only for a structurally clean reading and when the confirmed pipeline is idle. The result is never displayed or committed to dialogue context until the stabilizer accepts the exact source in the same session. A changed or cleared source invalidates the slot. The confirmed pump reuses a matching result/task, otherwise cancels and drains the slot before invoking the engine. No additional speculative FIFO, no new runtime, no prompt/model change. The existing accepted-only ContinuationTranslator contract is required. New logs identify source confirmation age, speculative start/discard/hit and whether inference was ready when confirmed. Metrics for a hit use the speculative source frame and real inference interval; OBS paint remains unmeasured.

This overlaps part of the 280 ms confirmation with inference; it cannot know unseen words or guarantee early publication during a typewriter reveal. It does not change clear/blank policy or global Nano runtime scheduling across manual/live zones. Non-cooperative inference must drain; cancellation does not prove GPU work instantly stops. A confirmed translation may retry if speculative inference fails. Real hardware measurements and same-scene A/B are still required. Tests cover exact-source reuse without early display, source changes during in-flight speculation and no parallel engine requests in the main pipeline.

## Source ownership review: synchronization, not timeout tuning

No timing constants changed. Review identified independent state bugs: HybridReader's fuzzy memo could return older strong OCR as if it were a new read; fuzzy subtitle equality could indefinitely swallow a confirmed change in meaning; the old request remained eligible until the next request was enqueued even when a different source had already been corroborated; and accepted Nano context was committed outside the source-state lock. The Nano live path now requires fresh evidence for strong OCR results, requires independent confirmation for clean near-match conflicts, retires old source ownership (including pending work and display) before a corroborated new incomplete source is translation-ready, and commits accepted context inside the publication transaction. Adaptive restore requires an exact normalized source rather than a fuzzy match. OBS default clear handler already hides immediately; no overlay timer change. Other engines retain previous behavior.

Limits: OCR cannot prove a typewriter caption is finished or distinguish every true disappearance from an OCR miss. The existing quiet/blank thresholds remain unchanged. Re-running strong OCR instead of reusing an old result may cost CPU; real-device A/B required. Capture frame dropping, automatic region tracking, colored OCR, choice selection, shared Nano runtime and native cancellation remain separate review areas. No latest recording log was available; these are code-verified failure mechanisms, not attribution of every observed video symptom. Added deterministic tests for early retirement, non-cooperative stale completion, and near-match negation.

## End-to-end synchronization architecture, step 1: frame ownership and real Nano replay

The previous isolated OCR/translator tests and a green CI run did not establish correct real-game timing. Do not tune any numeric threshold as a substitute for observing the complete path. The live capture boundary now owns one active frame and one replaceable newest pending frame (not a FIFO). A worker consumes the latest pending frame immediately when its current read finishes. A lease/generation prevents an old worker from draining a replacement session; captured pipeline-session tokens are also validated before reading. Pause/disconnect invalidate pending observations without allowing overlapping reads on the same reader. Existing stuck-reader watchdog remains unchanged. OCR cache is invalidated on a changed crop or frame resolution, even when the reduced signatures happen to be identical.

Real-video replay previously forced Gemini without a key, wrote to the regular translation history, and slept an arbitrary four seconds at EOF. Replay now forces Nano, preserves the saved crop/settings in memory, disables production history writes, logs per-frame media time and raw/filtered/reused OCR observations, and drains the latest frame/translation before shutdown using the existing watchdog as a safety bound. Example from a portable Windows folder with installed Nano and FFmpeg:

`Targemly.exe --replay "C:\\captures\\clean-game.mp4" --ffmpeg "C:\\tools\\ffmpeg.exe" --log "C:\\captures\\nano-replay.log"`

Use an original game-only recording, not one with an Arabic overlay burned into it. Capture and replay are not identical: replay retains the existing 1920x1080/15 FPS decoding, cannot reproduce the physical capture card pacing or OBS browser paint, and the saved region must match the source composition. The diagnostic log is bounded/rotated; keep test clips short. Use a new log filename for each run (replay refuses to append to an existing file). Native Windows/Nano device replay has not been executed in CI. The next architectural step is to unify source revision/visibility/translation ownership and validate real traces against annotated ground truth (first readable source, final source, display/clear and missing or stale captions); do not claim zero latency or all captions recovered before those measurements.

## End-to-end synchronization architecture, step 2: authoritative confirmed-source revisions

Nano live subtitles now have an explicit `LiveSubtitleLifecycle` owning the confirmed request and published result. The previous owner is retired (including queued/in-flight work) independently of new inference. Each confirmation/restoration creates a new request identity; an A→B→A sequence cannot reactivate the original A request. An exact immediate dropout can reuse the just-retired displayed result, but an intervening confirmed source invalidates that recall. Legacy ordered/pack paths retain their existing behavior. The desktop overlay receives immutable versioned show/clear transactions from the same source ownership path as OBS and rejects out-of-date queued UI callbacks. This is dispatch validation, not measurement of browser/desktop paint. 

Cached OCR observations no longer change the adaptive stabilizer's text/visibility/signature state. A fresh blank prompts fresh confirmation using the existing scheduler's pending policy. No timing constants changed. Nano live context is committed only for accepted results, reset invalidates staged replies by generation and clears the inner context, and preceding dialogue stays in the context field instead of being concatenated into the current translation target. Gemini retains its previous continuation behavior. Tests cover ABA, late clear/show versions, exact dropout recall, cached blanks, independent context and late reset completions. 

Open: source readiness and OCR accuracy still use heuristics; speculative inference remains bounded but not centrally arbitrated across manual/live-zone callers; browser paint and actual replay are not measured; strict visibility can drop captions that end before OCR/inference complete. No claim of full end-to-end latency resolution until real Windows replay and gameplay measurements.

## End-to-end step 3: global Nano inference admission

One native runtime previously used an undifferentiated semaphore for initialization, dialogue, one-shot screen/region and automatic live zones. Replace the admission boundary with explicit caller classes: initialization, live dialogue, manual, automatic zones, with FIFO inside each class. A queued cancellation removes its waiter immediately; a grant/cancel race must release its lease exactly once. Running work is not preempted merely because a higher priority request arrives. The existing cancellation/deadline and native single-slot configuration are preserved. Dialogue speculation inherits the dialogue class because its exact-source result may become the confirmed request while waiting; the main pipeline already limits speculation to one slot and cancels invalid source work. No timing constants changed. Priority is admission order, not a guarantee of GPU cancellation or a latency bound; a running side request may still delay dialogue, and sustained dialogue can starve lower-priority work. Native HTTP abort behavior and physical replay still require measurement. Added deterministic ordering, cancellation, double-dispose and concurrent grant/cancel stress checks.
