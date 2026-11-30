# Nano Local — integration alpha

Baseline: Jais-3-0.9B, V1 Epoch 2, Q4_K_M; 666194592 bytes; SHA256 e12058621c3bf274a6eb7c9a67b9cae8a7f33c9c1122be3ed9fc6fa6eb2334a0. Use the already tested llama.cpp b12774 Vulkan runtime. Full portable builds resolve the pinned Nano release; inference remains fully offline.

This is a developer alpha, not a release or a new training run. Targemly.exe defaults to Nano Local; Translation settings explicitly selects Nano or Gemini and saves the choice. No launch script is needed. Legacy settings without an explicit engine choice migrate to Nano. Nano uses English OCR to Egyptian Arabic. One child process, bound to loopback with a per-session auth key, one generation slot, 512 context, 2 threads. It starts at Start Translation and is killed at Stop/normal exit. No online translation fallback. The exact benchmark template and deterministic decoding settings are used. Previous displayed English lines are bounded context; only verified per-game character gender is supplied. The local engine does not request JSON arrays or translate dialogue history again. Full-screen regions are translated sequentially. Long inputs may fail rather than be silently truncated.

## Build on the development Windows PC

From a checkout of this branch, double-click Build-Portable.cmd. The model version and SHA256 are locked in scripts/nano-release.lock.json. The canonical release is RehamAbdelazime/TargemlyAI:nano-v1.0.0. The full builder first checks the persistent archive cache under %LOCALAPPDATA%\Targemly\NanoCache\nano-v1.0.0. On a cold cache it reuses a verified ZIP in Downloads or the WSL setup backup, then tries authenticated Windows or default-WSL GitHub CLI. Private release access requires an existing login; no tokens are stored or copied by the builder. If neither CLI can access the release, the error provides its exact browser download URL; put the unchanged ZIP in Downloads and rerun. The builder checks the pinned archive size and SHA256 before extraction and checks the model and runtime executable hashes. No previous EXE picker. Temporary extracted assets are removed after packaging, while the versioned ZIP remains cached for subsequent fresh source downloads. Existing portable folders are preserved. CI continues to use -AppOnly; it cannot access the private model release. Existing model/runtime overrides remain explicit developer-only inputs with integrity checks. For a separate explicit alpha build:

    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build_nano_alpha.ps1

The script checks model SHA256, runs prompt/response smoke checks, publishes self-contained Windows x64, and packages your local model/runtime. Existing output directories are not overwritten; use -OutputPath to build a fresh folder. Optional -Model, -Runtime, -Device parameters. No Python, WSL, Ollama or teacher model is used at inference. Initial .NET restore may need internet on the dev machine. OCR model auto-download is suppressed in Nano mode; Windows English OCR must be installed. Existing optional PP-OCR can be provisioned separately.

## Acceptance checklist

- Close any previous Targemly instance (same OBS overlay port 8791). Launch Targemly.exe. Confirm Nano Local is selected and installed in Translation settings.
- Complete capture setup without a Gemini key. Confirm the Nano Local indicator, actual English capture/OCR, Egyptian Arabic output and OBS overlay.
- Disconnect internet; repeat. Confirm no remote translation calls.
- Start/stop/restart and exit; verify only the owned llama-server.exe process disappears and its VRAM is released.
- On the RTX 2060 compare OBS stats in equal-length idle/recording windows before and after enabling Nano. Measure total GPU VRAM, process RAM, whole-system CPU, translation latency and dropped/rendering/encoding frames. Current 3070 Ti standalone benchmark is not this end-to-end result.
- Confirm missing files or failed Vulkan initialization do not trigger any cloud translation.
- If the device index differs, check the runtime's --list-devices and edit nano/device.txt with the correct Vulkan device name. Do not disable OBS safety limits to force acceptance.

Known limitations: alpha only, no online model download UI, no automatic GPU budget enforcement, no crash-proof Windows job object, no performance telemetry added yet; context and actual streaming quality must be validated. Not all legacy help/guide labels are rewritten. V2 remains rejected; no additional data or teacher is required to build this alpha.
