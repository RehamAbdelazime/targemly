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
