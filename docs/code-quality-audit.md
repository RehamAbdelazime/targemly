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
