# RealTime development log

[Architecture and rollout plan](realtime-pipeline.md) · [EchoMuse provider](echomuse-provider.md) · [Adaptive endpointing](voice-s3-adaptive-endpointing.md)

**December 25, local checks.** The [reliability review](reliability-2026-12-25.md) covers playback receipts,
progressive speech, cancellation, command replay and dedicated room isolation. Physical interruption
acceptance remains open. The installed Office results below predate this controller and host pair.

**Office assistant, 23 December UTC.** The [Office host](office-assistant.md) now routes verified speech to the running Assister coordinator. Actions are real. Restore the simulator before running any synthetic action matrices. Other rooms still use TurnBased.

**Earlier Phase 2B simulator, 23 December UTC.** The [development pair](office-duplex-results.md#office-development-installation) used simulated actions. A read-only check at 04:00 UTC found the expected host hashes, both Office connections and fresh wake telemetry.

The [second hour](office-duplex-results.md#repeat-one-hour-soak) completed 30 of 30 forecasts with zero software gaps or driver restarts. Only one of six stops reached quiet within 250 ms. [Stage 5](realtime-office-duplex-stages.md#5-decide-what-an-interruption-means) remains open. The [next comparison](office-duplex-results.md#isolating-the-hardware-buffer) keeps the larger network queue and varies only the hardware buffer. Both builds are local.

The published EchoMuse integration is on `codex/realtime-2a` at `e37a3548`. The native work is in the Assister `main` working tree based on `b4b662a` and the sibling `echomuse-assister` working tree on `codex/assister-native-office` based on `e37a3548`. Both have uncommitted changes.

## Office confirmed activation

This was the previous configuration. The feedback service and v3 firmware remain available for recovery.

On 22 December 2026 the [Office installation](native-echo-office.md#confirmed-wake-feedback) moved to milestone 3 with firmware v3 on slot B. The persistent C# service on Automation now grants bounded microphone sessions for feedback only. Local threshold 0.85 and Hybrid 0.10/0.99 remain unchanged. Both sockets reconnected after service restart and telemetry resumed. No speaker replies or command dispatch yet.

Earlier room trials missed “false positive” and background noise extended capture. We added adaptive endpointing and a selective retry without the wake tail. In the final six Zira speaker trials, “I didn't ask you”, “I'm not talking to you” and both “false positive” trials were labelled. “Cancel” cancelled and “What time is it?” counted as ordinary speech. Verification took 176–295 ms rounded, all via fallback. These trials used a pause after “Hey Jarvis”. They do not establish household accuracy, continuous-speech recall or visible ring timing. The household log started empty after testing.

## Office silent Hybrid pilot (previous stage)

The temporary 22 December trial was replaced with a persistent Office installation. The 24-hour rollback and temporary controller have been retired. During that stage Office remained silent and appeared offline in the legacy dashboard. Kitchen and MBedroom remain with EchoMuse.

Automation runs the isolated C# host as the enabled systemd service `assister-office.service` from `/opt/assister-office` on port 18772. WebSocket pings release stale ownership after abrupt disconnects. The dedicated TLS materials and environment file live in `/etc/assister-office`. Renew the certificate and device trust before 21 December 2031. Local detection uses 0.85, one frame, no cue, Hybrid 0.10/0.99 and four CPU threads. Only ambiguous candidate windows reach Tiny.en. No command dispatch or live audio grant.

Read status on Automation with `sudo journalctl -u assister-office -o cat`. Office uses slot B, built with tags `server,assisteroffice`, and its own TLS endpoint and credentials under `/data/local/etc/assister-office`. The original supervisor and slot A are intact. The supervisor retains its fast-crash recovery. For manual rollback on the verified Office console, confirm the saved slot A hash, switch the server link back to server_a and restart the device. Verify the original TLS link and mute status. A controller outage alone should keep the native build retrying the pinned address.

Dockhand manages the persistent `wyoming-tiny-en` stack on AI P4 (environment 5, ai3-p4). It exposes `10.0.0.43:10301` for Tiny.en, English, beam 1, CUDA int8_float32. Large remains on 10300. The model cache lives under `/home/ai/wyoming-data/tiny-en/models`. The service uses a non-root process and suppresses transcript text in logs. Wyoming TCP is unencrypted and should stay on the trusted network.

The host's loaded NVIDIA kernel module was 580.178.04 while its installed libraries were 580.196.07. The NVIDIA runtime failed initialization. This stack uses explicit GPU devices via runc and selects libcuda by kernel version. The 580.178.04 library was hash-checked against the working Large worker. The stack has a read-only mount for 580.196.07 as well. Other versions require updating the stack. Once the host driver and runtime are aligned, migrate this stack to the normal NVIDIA runtime and retest transcription before removing the compatibility mount.

## Office threshold and P4 sweep

**22 December 2026.** Use 0.85 with Hybrid 0.10/0.99 and Tiny.en for the next silent Office test. Keep existing settings until testing on household audio. The cutoffs were explored on the same synthetic data used to develop Hybrid. This trial cannot establish a household false wake rate.

[Hardware measurements](office-threshold-sweep.csv) · [Decisions by window](office-sweep-decisions.csv) · [Latency and counts](office-sweep-results.csv) · [Reproduction](native-echo-office.md#replaying-a-threshold-sweep)

Office scored the same 48 Piper and 30 challenge clips through its installed ARM model. The utility evaluated the first single-frame crossing at each threshold from one score stream per fixture. All 78 rounded peaks and 0.975 offsets matched the prior paced replay. We reconstructed 65 distinct clip/offset windows and joined the timed results back to each threshold. Counts below describe one pass. Reusing a window across bars does not add independent trials.

| Device bar | Intended sent /21 | Negatives sent /57 | Hybrid calls to Whisper | Tiny.en wakes kept /21 |
|---|---:|---:|---:|---:|
| 0.975 | 18 | 12 | 18 | 18 |
| 0.96 | 20 | 12 | 21 | 20 |
| 0.95 | 20 | 12 | 21 | 20 |
| 0.90 | 20 | 15 | 22 | 20 |
| 0.85 | 21 | 15 | 23 | 21 |
| 0.80 | 21 | 15 | 23 | 21 |
| 0.70 | 21 | 18 | 25 | 20–21 |

All hybrid configurations rejected every forwarded negative. At 0.70, Cori's command 02 crossed at 880 ms. Tiny.en on Automation using the direct network path matched once and rejected twice. Both small models on the P4 VM rejected it on every run. Large accepted it. At 0.85 the crossing was later and all matched. At 0.85 nine of the 21 intended wakes cleared the independent threshold locally.

### Fallback timing at 0.85

| CPU classifier / Whisper on Tesla P4 | Rounds | Whisper p50 / p95 ms | Deferred decision p50 / p95 ms | Deferred decisions under 200 ms |
|---|---:|---:|---:|---:|
| Automation / Large | 1 | 963 / 1020 | 1021 / 1085 | 0/23 |
| Automation / Tiny.en, direct LAN relay | 3 | 130 / 164 | 185 / 223 | 54/69 |
| P4 VM / Tiny.en | 3 | 86 / 146 | 122 / 185 | 66/69 |
| P4 VM / Base.en | 2 | 139 / 716 | 181 / 753 | 38/46 |

Every run used the Release C# verifier, four ONNX threads, English Wyoming faster-whisper, CUDA int8_float32 and beam size one. Tiny.en and Base.en ran as separate temporary workers inside the GPU-enabled container. Both held the NVIDIA device open. Host NVML and kernel driver versions still differed. The existing large service stayed running. The Automation test reached Tiny.en through a temporary TCP relay restricted to Automation. The P4 VM tests ran the entire benchmark on that VM with a local bridge connection. This changes both the CPU and network path.

CSV setup names are large, direct, tiny and base in table order. The additional tinynet and basenet diagnostics used two SSH forwards through the workstation and include that detour. The unique rows pool distinct windows across thresholds. Pipe-separated decisions are successive rounds. Timings use nearest rank, exclude warmup, and include Wyoming connection and transcription. Deferred decision time also includes the independent pass. All exclude device detection, Echo transport and playback. Consecutive calls can benefit from a warm GPU.

### Intermittent requests

With three seconds before each of the 23 deferred windows at 0.85, Tiny.en returned the correct decision in both placements. [Per-request measurements](office-sweep-spaced.csv) label Automation as directidle and the P4 VM as idle. The pause is excluded.

| Classifier host | Whisper p50 / p95 | Deferred decision p50 / p95 | Whisper under 200 ms | Decision under 200 ms |
|---|---:|---:|---:|---:|
| Automation | 139 / 158 ms | 200 / 215 ms | 23/23 | 12/23 |
| P4 VM | 135 / 186 ms | 180 / 242 ms | 23/23 | 18/23 |

The fallback itself met the target here. The combined p95 exceeded it on both hosts. Test longer idle intervals, competing load and actual room speech before changing defaults.

## Confidence-based Whisper fallback

**Office replay, 22 December 2026.** The C# diagnostic now supports Hybrid. Keep Whisper as the default. For silent Hybrid trials use the 0.10 reject and 0.99 accept cutoffs. Validate on new household examples before authorizing activation. The model can score a wrong phrase very highly.

[How to run](native-echo-office.md#hybrid-comparison) · [All decisions](hybrid-wake-results.csv) · [First-round timings](hybrid-wake-timings.csv) · [Piper hardware results](office-piper-scores.csv) · [Challenge hardware results](office-challenge-scores.csv)

Office ran 48 Piper and 30 Microsoft challenge fixtures through its installed model using the temporary ARM utility, 55 frames per clip with zero drops and errors. It triggered on 18/21 intended wakes and 12/57 negatives. The three misses were Cori scripts 02 and 04 and Mark’s music request. No server option can recover these misses. We reconstructed the 30 windows using the actual crossing offsets, including the left silence. This bypasses the room, microphone, AEC and device network path.

| Server verifier | Wakes kept /18 | False accepts /12 | Whisper calls /30 | Mean ms | p50 ms | p95 ms |
|---|---:|---:|---:|---:|---:|---:|
| Stock ONNX | 18 | 12 | 0 | 61.8 | 60.4 | 80.3 |
| Independent | 17 | 7 | 0 | 56.4 | 50.0 | 80.1 |
| Hybrid 0.90 | 18 | 1 | 13 | 469.4 | 65.1 | 1045.5 |
| Hybrid 0.99 | 18 | 0 | 18 | 639.9 | 991.0 | 1066.0 |
| Whisper | 18 | 0 | 30 | 969.5 | 967.0 | 1021.0 |

Hybrid 0.99 decided 10/18 intended wakes locally. On intended wakes alone it took 74.0 ms median, 490.2 ms mean and 1087.5 ms p95. Across all candidates it saved 40% of Whisper calls. The median across all candidates rose above Whisper because most candidates still took the extra local pass before transcription. A separate authenticated loopback WSS check verified local and fallback matches and rejections with identical reported device scores.

The initial 0.90 cutoff followed review of the earlier independent results. On 30 new **full** challenge clips it accepted five negatives, including “Hey Marvin” and “I asked Jarvis”. We then selected 0.99 and ran it separately. This is exploratory tuning on related data. On the Office windows, Mark’s “Hey, jars of honey” scored 0.9464 and passed at 0.90. Whisper rejected it at 0.99. No false-activation rate per hour can be inferred.

| Additional replays | Hybrid 0.90 errors / calls to Whisper | Hybrid 0.99 errors / calls to Whisper |
|---|---:|---:|
| 48 full Piper clips | 0 / 14 | 0 / 16 |
| 30 full challenge clips | 5 / 8 | 0 / 14 |
| 23 earlier Microsoft clips | 0 / 3 | 0 / 4 |
| 9 earlier Office windows | 0 / 1 | 0 / 2 |

Timing covers each verifier’s own inference on Automation (Release, four CPU threads) and any Wyoming round trip to Whisper large on ai3-p4. We excluded file reads, startup and round zero. The table uses the first measured round of each set with nearest-rank percentiles, giving every new candidate equal weight. The Piper candidate set and earlier Office windows each had three complete rounds with consistent decisions. Replacing a temporary binary interrupted the third Piper comparison round. We discarded the partial round and reran it. No measured verdict was unavailable. In the decisions CSV, candidates and novel denote the new Office Piper and challenge windows, heldout and challenge their full sources, and windows and clips the earlier comparison.

## Independent classifier v1

**22 December 2026 UTC.** Keep Whisper as the diagnostic default. The independent classifier meets the server timing goal on this bench. It rejected both known Office false wakes, but both local models accepted “Hey judge”, “Hey John” and “Hey Java” on held-out voices. Test with labelled household speech, TV, room noise and playback before enabling activation. Measure misses at each stage.

[Per-fixture decisions](independent-wake-results.csv) · [Training and replay](native-echo-office.md#training-the-independent-classifier) · [C# trainer](../tools/Assister.EchoProbe/WakeTraining.cs)

| Synthetic set | Verifier | Wakes accepted | Negatives accepted | p50 ms | p95 ms |
|---|---|---:|---:|---:|---:|
| Office candidates | Stock ONNX | 7/7 | 2/2 | 58.3 | 80.0 |
| Office candidates | Independent | 7/7 | 0/2 | 50.0 | 67.6 |
| Office candidates | Whisper | 7/7 | 0/2 | 962.3 | 994.2 |
| Microsoft full clips | Stock ONNX | 7/7 | 2/16 | 64.8 | 80.1 |
| Microsoft full clips | Independent | 7/7 | 2/16 | 52.2 | 72.8 |
| Microsoft full clips | Whisper | 7/7 | 0/16 | 952.7 | 1040.4 |
| Held-out Piper voices | Stock ONNX | 10/12 | 8/36 | 54.9 | 78.4 |
| Held-out Piper voices | Independent | 10/12 | 3/36 | 51.0 | 68.5 |
| Held-out Piper voices | Whisper | 12/12 | 0/36 | 957.7 | 1060.4 |

Office was offline. We reconstructed 1.6 s windows at the previous ARM replay's crossing offsets. The nine candidates include eight unique waveforms because two Zira positives coincide. They derive from the same 23 Microsoft clips. On full clips the independent classifier accepted “Hey harvest” twice and rejected both “Hey jar” triggers. Requiring both local models to agree on full clips would pass 7/7 positives and 0/16 negatives. On held-out Piper it would pass **8/12 positives and 3/36 negatives** because the models missed different wakes. This is a simulation on identical inputs. Device timing and continuous history can change those decisions.

Training used 240 synthetic clips from ten Piper voices, augmented to 960 windows. The 48 held-out clips use the same scripts with Bryce and Cori. In the CSV, two-digit suffixes are zero-based indices into the positive and negative lists in [WakeCorpus](../tools/Assister.EchoProbe/WakeCorpus.cs). No evaluation PCM file matched a training clip by SHA-256. Known confusions informed script selection. V1 uses the shared Office acoustic extractor with a separately trained logistic classifier. Its SHA-256 is `8eb4b21e3981f092eb7302476b55f75c6610f452bf25801fe82a9ba38eca4bb2`. Thresholds were fixed before evaluation at 0.5 for v1 and 0.975 for stock.

Automation ran the Release build with four CPU threads per local verifier and separate extraction. Each clip went through stock, independent and Wyoming Whisper large on ai3-p4 in order. Timing includes the Wyoming round trip, excludes model loading, file reads, one warmup per backend and Echo transport. Nearest-rank percentiles use three rounds for candidates and one for each other set. All 294 measured calls returned decisions. Repeats agreed. A local authenticated WSS replay with only the two acoustic exports and bundled v1 accepted “Hey Jarvis” and the crossing sample and rejected “Hey Travis” at identical device scores.

## C# ONNX wake verification · 2026-12-22 UTC

**Decision.** Keep Whisper as the diagnostic default. The selectable OpenWakeWord verifier meets the latency target on Automation but repeats the same false accepts as the device. A threshold increase cannot separate the nine candidates. One false “Hey jar” scored 0.98612 and one genuine “Hey Jarvis, lights on” scored 0.98192. Collect labelled household hard negatives before choosing or training an independent second stage.

[Reproduction instructions](native-echo-office.md#replaying-the-comparison) · [Per-clip scores and crossing times](office-wake-scores.csv) · [C# ONNX verifier](../src/Assister/Voice/OnnxWakeVerifier.cs)

Office stayed on its installed firmware. The separate ARM replay utility ran 23 synthetic fixtures through its installed model and ring. Each processed 55 frames with no drops or errors. All seven labelled positive fixtures and two of 16 negatives produced snapshots. Both negatives were “Hey jar” (Mark and Zira). The other fixtures included three voices, commands, confusable phrases and silence. The crossing-aligned Zira fixture is derived from the full Zira wake, so these are not independent examples. This trial did not measure room acoustics, real speaker recall or accidental activations per hour.

Reconstructed the 1.6-second windows ending at each of the nine observed crossings (880–1600 ms). Timed three serial rounds after one excluded warmup per backend, 27 requests each. Medians and nearest-rank p95 include inference and any Wyoming communication from Automation. Counts are per fixture, with the same outcomes across rounds.

| Candidate verifier | Median | p95 | Accepted positives | Rejected negatives |
|---|---:|---:|---:|---:|
| C# OpenWakeWord, four CPU threads | 62.9 ms | 76.5 ms | 7/7 | 0/2 |
| Wyoming Whisper large on ai3-p4 | 965.9 ms | 993.5 ms | 7/7 | 2/2 |
| Wav2Vec2 ONNX word check, experimental | 593.0 ms | 630.5 ms | 3/7 | 2/2 |

On all 23 full clips, three paired rounds gave ONNX 67.0 ms median and 79.4 ms p95 versus Whisper 952.7 ms and 1098.1 ms. One of 69 Whisper calls was unavailable at 2008 ms on a negative clip (included in timing). All other Whisper decisions matched their labels. ONNX repeated the two false positives in every round. The C# peak agreed with the rounded Office peak within 0.00001 on 22/23 fixtures. The remaining truncated fixture peaked later with the ARM tool's extra trailing silence. The C# verifier only sees the submitted window.

| CPU-only sweep, 69 calls per setting | 1 thread median / p95 | 2 threads | 4 threads |
|---|---:|---:|---:|
| Automation | 145 / 169 ms | 80 / 105 ms | 53 / 78 ms |
| ai3-p4 VM | 55 / 115 ms | 46 / 79 ms | 34 / 49 ms |

The sweep excludes model loading, network and Whisper. No CUDA ONNX run. The existing NVIDIA-runtime Whisper process had the Tesla P4 device open. Host nvidia-smi reported a 580.196 NVML / 580.178.04 kernel module mismatch. No driver or production service changes. A separate local WSS smoke test with ONNX alone matched the full and crossing-aligned Jarvis fixtures and rejected Travis. All 663 unit and 90 integration tests passed.

## Native implementation · 2026-12-21

[Pilot setup, protocol and recovery](native-echo-office.md) · [Socket tests](../tests/Assister.IntegrationTests/NativeEchoProbeTests.cs)

* Forked firmware locally on codex/assister-native-office from e37a3548. The opt-in path copies a bounded wake sample and returns before opening a session, animating the ring, ducking music or cutting a reply. The existing controller's 260 ms lead is unchanged outside the pilot.
* Go internal/client and internal/listen passed, including a TLS WebSocket snapshot test. The pinned compiler produced an ARM EABI5 diagnostic binary with SHA-256 `74a8d4e8aba0b653994e322e34db6bd9b8021085fc61f97c9c903c6249dcec5f`. This is a local server binary, not a tested OTA package.
* Added disabled-by-default native C# sockets and a Wyoming phrase check. Full .NET suite passed 659 unit and 90 integration tests. Eight probe cases cover authentication, fragmented candidates, exact PCM forwarding, phrase decisions, replay, device identity, mute, listening state and payload size. The test recognizer returns scripted text.
* The initial build left Office on the legacy controller. The temporary physical trial below followed. Command buffering, confirmed grants, duplex playback and RealTime remain open.

## Office direct connection and rollback · 2026-12-21 local time

The emOS USB serial console worked at 115200 baud on Windows. The serial matched Office. Archived the original bin and etc/echomuse directories outside the repo with restricted access. Verified server_a SHA-256 `49a25bf65587b76facf232a58aa44f8e228a359fd8855702b7825e5716c36adf` and the startup script against the device. The boot slot had no fallback binary.

* Ran a detached 150-second trial with a separate state and pairing directory. The isolated binary hash was `53a3e581bb263c127af96ccc70425c531032367af5b75d20a1c036ec9d0bc5b2`. The isolated C# host on Automation accepted both TLS sockets from Office for about 146 seconds. The firmware reported local listening with hey_jarvis_v0.1, AEC enabled, zero stalls and zero subscriber drops at 120 seconds. There was one startup AEC reference underrun. No overlapping playback was tested.
* **No physical wake candidate reached the verifier.** There was no confirmed count of spoken attempts. The test establishes connectivity and local capture only. Add counters for crossings, missing candidate windows and successful sends before the next labelled trial.
* The supervisor resumed automatically. Verified server_a, paired TLS, controller wake, unmuted Office and all three Echoes online in Assister. Removed the temporary host, device files and lab credentials.
* After Office disconnected from the probe, a separate synthetic WebSocket client replayed two 1.6-second Microsoft Zira clips twice through the native host and the configured Wyoming recognizer. “Hey Jarvis” matched in 1059 and 960 ms. “Hey Travis” was rejected in 953 and 959 ms. These are server verification times for repeated fixtures. The measured path exceeds the 200 ms target. Benchmark a dedicated small verifier before using full ASR for audible confirmation. All eight native integration cases passed again.

## Office wake-score pilot · 2026-12-21 local time

The second temporary firmware build (`a6fdde9bc0116c75291b320460898fb98babe1b2a4f47af856290e7f137d1c31`) reported two-second score windows to the isolated C# host. The Go client, listen and wakeword/shadow tests passed, along with all eight native C# integration cases.

* From 03:40:31 to 03:43:55 UTC on 22 December the host received 103 windows with 2,566 frames including 15 warmup frames. Peak 0.02520 against 0.975, zero crossings, zero scorer drops or errors and zero candidate sends, missing windows at crossings, blocked sends or write failures. The microphone clock reported no stalls or subscriber drops at 180 seconds. There were no confirmed spoken labels, so this cannot estimate recall or false-positive rate. Leave the threshold unchanged.
* The separate on-device replay tool ran synthetic Zira fixtures through the installed model. “Hey Jarvis” peaked at 0.99880 with one snapshot ending 960 ms into the fixture. “Hey Travis” peaked at 0.41924 with no crossing. Both processed all 55 frames. The positive repeat reproduced the peak and snapshot count.
* After the hardware trial, a WebSocket client reconstructed the positive candidate from 640 ms of silence and the first 960 ms of the fixture. The C# host matched it twice (1070 and 963 ms). A deliberately submitted full “Hey Travis” clip was rejected (953 ms). This path is still too slow for the 200 ms target. A spoken wake through the physical microphone and verifier remains unproven.
* Automatic recovery restored the installed binary, TLS connection, controller listening and unmuted state. All three rooms were online in Assister. Temporary device and host files and test credentials were removed.

## Office listening check · 2026-12-21

Dockhand Automation still mounts controller revision 4fb7be0a at /app. Office reported v2.18.0-ea.1, emOS v0.10, on-device wake capability and a hardware echo reference. The reference selection alone says nothing about echo cancellation quality.

For Office only, switched the device wake override from off to on. Three consecutive controller inventory reads one second apart reported `listen.state=local` and `streams=false`. Restored the original configuration, compared the returned device settings with the saved values and verified Office connected with `controller` and `streams=true`. This checks reported idle state. No packet trace, spoken wake, playback or firmware change was involved. The focused VoiceReplay, PipelineSettings, EchoMuseProvider and RealTimeTransportCapabilities suites passed (6 unit and 7 integration tests).

The original controller comparison below remains useful as a baseline. The native pilot above supersedes it for development.

1. Measure a harmless private TurnBased wake and reply. Verify the winning listen ID and closure. Check recording settings before the trial.
2. On the candidate controller, enable a one-shot probe for Office only. Count matching frames at controller ingress before the speech gate and separately at external delivery. Record gaps and playback boundaries without saving PCM. The deployed controller closes at end of speech and again if still open at playback (em_controller.py lines 2798 and 2868 at 4fb7be0a). Silence at Assister alone cannot identify a firmware problem.
3. Require closure on mute, expiry, disconnect or ownership loss. Check for stale frames and delayed playback reports. Measure audible interruption separately. Restore the device settings and repeat the ordinary v1 command. Consider a firmware change if the probe isolates a device limitation.

## First demonstration

On one private wake-activated Echo, say “turn on the kitchen lights”, pause, then say “actually, the living room instead”. Verify only the living-room action is dispatched to a simulated target. Interrupt the reply naturally and ask a follow-up. Verify speaker silence, preserved action history, one conversation, no extra wake within the grant, and zero microphone traffic after closure. Repeat the ordinary v1 command after rollback. Use configured Wyoming, deterministic intents, LLM and TTS.

## Progress and exit criteria

| Phase | State | Evidence or next task |
|---|---|---|
| 0 · Audit | Complete | [Deployment evidence and baseline](realtime-pipeline.md#evidence-and-baseline) at Assister 49cdf71. Repeat before rollout. |
| 0.5 · Measurements | Started | Four synthetic PCM replay cases. Add labelled recordings with consent, deterministic provider delays and an isolated effect sink. Physical baseline open. |
| 1 · Selection | Local, tested | Blazor controls, admin protection, SQLite, rollback and both activation paths. No v2 runner registered. Verify upgrades on a staging DB copy before rollout. |
| 2A · Upstream | Published and packaged candidate | [e37a3548](https://github.com/GaryJS3/EchoMuse/commit/e37a354858dbcefd576e61a1fe5936aab4fbbea5), v1 source and packaged scenarios, disposable migration and rollback. Combined coverage rerun and staging acceptance open. |
| 2B · Duplex | Isolated Office pilot | Concurrent capture, tagged playback, cancellation, expiry and link recovery exercised. Measure audible cutoff and verify physical mute. |
| 3 · Session MVP | Simulator only | Shared C# session, side question, resume and renewal exercised. Production ownership and history integration remain open. |
| 4A / 4B · Speculation and repair | Planned | STT first. Measure congestion, late results, corrections, conflicting intents and zero premature or duplicate actions. |
| 5 · Barge-in | Office trials | Echo-aware detection, ducking and stop verification enabled on Office. Repeat paused commands, playback-only negatives and acoustic measurements. |
| 6 / 7 · Optional models and hardening | Planned | Benchmark only after conventional providers work. Require multi-satellite soak, privacy audit and rollback rehearsal before any default change. |

## Operating the local build

1. Open **Devices → Default voice pipeline**. Use the existing device-management admin token over a trusted secure connection. Writes check browser origin and bearer credentials configured through ClientManagement:AdminToken or the existing client-management-admin-token.txt in the data directory. No token is included in status responses.
2. Choose TurnBased or stage RealTime and save. **Devices → satellite → Voice** shows default, requested policy and effective next activation. Inherit removes a device override. Explicit RealTime is disabled for current devices and rejected by the API. Reload the page to pick up another administrator's edits.
3. For fleet rollback check **Force TurnBased on all satellites** and save. Overrides remain stored. This affects subsequent activations. Use the existing stop control for an in-flight request. Clear the force flag only after reviewing the stored default.
4. GET /api/settings/voice-pipeline returns the global selection. Append ?satelliteId=office to resolve one satellite. PUT accepts a mode string and forceTurnBased boolean. Inherit is device-only. Global preference in SQLite wins over Voice:DefaultPipeline, then TurnBased. No schema changes to the Satellites row or wake-word JSON.

[Router and policy](../src/Assister/Voice/VoiceActivationRouter.cs) · [Devices component](../src/Assister/Components/Shared/PipelineSettings.razor) · [Migration](../src/Assister/Persistence/Migrations/VoicePipelinePreferences.cs)

## Results — 2026-12-12

| Check | Observation |
|---|---|
| dotnet test Assister.sln --no-restore | 654 unit and 82 integration passed, zero skipped. Includes [preferences and restart](../tests/Assister.IntegrationTests/PipelineSettingsTests.cs) and [settings change during simulated EchoMuse playback](../tests/Assister.IntegrationTests/EchoMuseProviderTests.cs). The next continuation recorded fallback and completed on v1. |
| node --test tests/browser/*.test.cjs | 20 passed. Existing JavaScript suite. |
| Local Edge, isolated database and fake ESPHome registration | Development and published Release under Production passed save global RealTime → verify inherited fallback → save local TurnBased. No live device commands. |
| [PCM replay](../tests/Assister.Tests/VoiceReplayTests.cs) | Speech ends at 600 ms. With 500 ms of quiet and then resumed speech, an old result at 1300 ms is ignored. A new incomplete result extends the endpoint to 3100 ms. Silence fallback with 950 ms configured fires at 960 ms of quiet on 20 ms frames. |
| Negative control | Simulated .99 completion arriving at 1000 ms ends the current active policy 100 ms before resumed speech. This test documents premature closure. It does not measure a deployed classifier or demonstrate RealTime recovery. |

Run the focused cases with the following command.

```powershell
dotnet test Assister.sln --filter "FullyQualifiedName~VoiceReplayTests|FullyQualifiedName~PipelineSettingsTests|FullyQualifiedName~EchoMuseProviderTests"
```

## Traps and decisions

* A Git image label hides the mounted fork. Check the controller runtime mount and firmware reports before claiming a capability.
* A local two-second ring is not two seconds of transmitted pre-roll. The private maximum includes speech and playback. An expired grant needs fresh authorization.
* Shadow observation ends with v1 capture. It cannot prove that an apparently complete turn would have stayed complete. Keep this future observer unable to execute, record, extend capture or play audio.
* The active UI is Blazor Devices. Editing satellites.js alone will miss it. Running the raw Debug DLL in Production returned HTTP 500 for the framework script in the local smoke test. Use Development or a published bundle for reproduction.
* Update the EF model snapshot with each migration. Omitting it caused a pending-model failure on startup during development. The corrected suite passed.
* Existing positional satellite inserts and wake-word replacement make adding a preference directly to that row risky. PipelinePreferences uses a separate row per override with deletion cascade.
* Never infer action cancellation from stopped speech. Guard all direct handlers and broker dispatch, preserve uncertain outcomes, and fence late speaker flushes by generation.
* Existing diagnostic capture defaults require an explicit RealTime exclusion. Never put raw microphone samples, credentials or private transcripts in this log.

## Measurement notebook

For each trial append date, commit and image, controller runtime, firmware and board, mode and privacy state, provider versions and load, scenario count, failures, clock sources, p50/p95, unexpected effects, decision and follow-up. Separate simulated, local, deployed and physical evidence.

Initial replay corpus target — 50 ordinary, 50 pauses, 50 corrections, 25 abandoned requests, 50 interruptions, 50 noise/echo, 25 follow-ups and 50 failure cases. These 350 planned scenarios are separate from the four synthetic detector cases. For physical trial counts and performance goals see [acceptance gates](realtime-pipeline.md#delivery-and-acceptance-gates).

## Phase 2A · EchoMuse release candidate

The local EchoMuse candidate is in the sibling worktree echomuse-realtime-2a on codex/realtime-2a. It integrates release commit b6486ea2 with the deployed fork base 4fb7be0a. Upstream separated wake, private listening, playback and turn persistence into different modules. The integration carries the external adapter through those boundaries and uses the upstream audio decoder and turn writer. HA-initiated conversations retain their explicit HA routing. Existing local edits in the October worktree and the December experiment branch are separate.

A real candidate controller process and simulated private Echo completed a v1 external turn with Home Assistant connected. The test checks the private grant closes, microphone PCM reaches the authenticated external client, the reply plays, the outcome is stored and HA receives no duplicate run. A disposable database advanced from schema 32 to 34, restarted, and was restored from the pre-v32 backup under the old controller. The external setting, approved device and history survived. Keep this backup separate from the migrated database because restoring it loses writes made after migration.

### Phase 2B · Physical validation

Use one isolated Echo and a test controller. Record the board, firmware, emOS, controller revision, listening state and wake settings. Capture time and frame counts at the controller and use a reference microphone for audible onset and silence.

1. Establish v1 parity with a normal wake, private capture close, response playback, clarification and a mute during capture.
2. Verify private idle produces zero microphone payloads. During a bounded private grant, compare frame counts before and during speaker playback. Report silence gating and gaps separately from closure.
3. Issue speaker flush during known playback and record control send and audible silence. Repeat while another response is ready to expose a late flush racing new playback.
4. Repeat with disconnect, lost ownership, a competing wake, device mute and grant expiry. Check the correct grant closes and no microphone payloads arrive after closure. Verify the indicators reflect actual listening state.
5. Record echo-only and near-end speech trials separately. Gate RealTime eligibility on observed concurrent capture, private closure and flush behavior on the tested board.

The simulated v1 turn uses upstream's normal end-of-input close. A bench experiment for persistent input through playback is still required. Recent fleet inventory showed older firmware than this release. Check actual negotiated capability and listening state on the chosen test device.

The release firmware handles speaker_flush as a callback without a generation identifier or an explicit flush receipt. A controller acknowledgement can confirm that it stopped sending old audio and submitted the flush. Acoustic silence and ordering against audio on the separate data socket still need measurement. Keep later audio fenced until the controller can justify releasing it.

### Candidate test results

- The focused controller suite passed 92 tests, including FFmpeg resampling and the new external turn persistence check.
- The full controller process scenario suite passed 13 tests. This includes the private Echo test with both the external client and HA connected.
- All 35 controller JavaScript test scripts passed. The dashboard scope check used the same SHA-256-pinned Babel download as CI.

For staging, build the candidate controller image with its pinned dependency set and run the v1 smoke test against that packaged runtime. The source-based tests exercised the real process and wire protocol. The deployed image currently uses a mounted October controller runtime, so copying candidate modules into that mount could pair the new code with older dependencies and assets. Verify the effective mount, image, reported version and a real TurnBased command when staging becomes available.
- The Linux full run passed 2,728 tests with four skips. Its coverage check flagged em_routes_system.py at 40.5% against 41%. Added a registered HTTP route test for reading, validating and persisting the backend preference. The subsequent focused run passed 59 tests and measured 64.3% on that module. The coverage floor was retained. A combined report after the test addition remains to be run.
- The staged patch passes whitespace checks against the upstream release. At this point in the sequence the upstream merge was staged. The packaged build and published commit are recorded below. Physical validation remains open.

## Phase 2B · Admission groundwork

Added a C# transport capability contract with tests for missing protocol negotiation, independent audio, playback generation fencing, private listening and a current device microphone grant. The contract clamps the proposed lifetime to the remaining grant. The next transport implementation must populate evidence per device on each authenticated connection and compute the remaining time at admission. The current activation router still admits TurnBased only.

The controller waits for playback_stats after normal end of stream, with a timeout backstop. That report carries no external generation identifier. A fresh controller Event cannot distinguish a delayed device report from the current response. The bench needs to exercise cancellation near end of stream, an old report arriving during the next response, and control/data ordering. Record controller cancellation, flush submission and measured acoustic silence separately.

The initial local Docker connection failed because the Linux engine was stopped. Gary started it and the packaged validation below followed. Physical capture and flush tests remain open.

### Packaged controller validation

Docker Desktop built the staged candidate tree aedf65d2b2845b7843f42d9c27a60341e95735a1 as echomuse:rt2b-local, image index sha256:893a6ab9f90f036ee92111d7f525a327ccd46e08ce0a4d938a4d93c26883da87. The first Windows archive build passed file hashes but failed the filename inventory comparison. Mark controller/build-downloads.sha256 as LF in Git and archive with core.autocrlf=false. The successful build retained both checks.

The test image extends that image with pytest, aioesphomeapi and the scenario harness. The harness launches em_start.py from the packaged image, uses isolated temporary databases and loopback only, and publishes no ports. The unchanged tone fixtures yielded 4 passes and 9 failures with the packaged Silero model. The external turn specifically ended with no_speech_timeout. For the follow-up test, Windows System.Speech generated “What time is it right now in the kitchen?” and FFmpeg converted it to 16 kHz mono signed PCM16. The fixture replaced the tone in the temporary harness. The private external turn passed with the packaged speech gate enabled and HA connected. The generated audio and harness changes are local test inputs.

The spoken-fixture run passed nine of ten voice and reconnect checks. The remaining byte-for-byte HA check used a 1.6 s fake HA listen duration inherited from the shorter tone. Scaling that duration to the actual fixture plus 160 ms made the focused rerun pass with the byte equality assertion intact. Results span two runs. The candidate container has not exercised a physical microphone, playback overlap or speaker flush.

### Private grant boundary

The packaged v1 external scenario injects private PCM tagged with the just-closed device session, first before sending the reply and again after playback starts. The authenticated external peer received the expected playback and completion messages with no further audio. The focused test passed with the spoken fixture and bundled Silero. This checks the external wire boundary after closure.

The release firmware routes local wake PCM through listen.Gate and applies speaker-reference AEC in the microphone pipeline. The candidate controller explicitly closes the grant at input completion and again before playback if still open. For a bench duplex probe, attach a bounded frame counter to the winning private grant and retain it across input completion and one short reply. The probe should report frame counts before, during and after playback, then release the same grant on expiry, mute or disconnect. Measure audible flush separately with a reference microphone. Keep the ordinary v1 close behavior as the control condition. A simulator can exercise the transport sequence but cannot establish AEC performance, frame continuity or acoustic silence on the device.

The EchoMuse candidate is published on origin/codex/realtime-2a at e37a354858dbcefd576e61a1fe5936aab4fbbea5. The remote branch was verified against the local merge commit. The earlier local controller image uses the same controller runtime with the final stale-frame assertion supplied by the separate test image. Production remains on its existing controller.

### Kitchen background music

Kitchen reported online with firmware v2.17.0 and one microphone channel. Current status provides no evidence of an active private-listening grant or duplex eligibility. Nearby music is available for a TurnBased endpointing baseline and later for the private duplex trial on a compatible setup. Use a harmless spoken request and compare wake, capture end, final text and playback timing against the same request in quiet. A music-only period can provide false wake observations, but a test with no observed wake does not establish immunity.

### Fleet comparison and physical-test readiness

| Device | Connection | Firmware | Reported microphone channels | Streaming playback | Endpoint ownership |
|---|---|---|---:|---|---|
| Kitchen | Online | v2.17.0 | 1 | Enabled | Semantic shadow, controller commits |
| MBedroom | Online | v2.17.0 | 1 | Enabled | Semantic shadow, controller commits |
| Office | Online | v2.18.0-ea.1 | 1 | Enabled | Semantic shadow, controller commits |
| HA Voice 0a587e | Offline | Unknown | 1 | Unavailable | Provider or manual |

Office has the newest reported Echo firmware in this snapshot. All three Echoes are older than firmware 2.20.0 and none reports sufficient negotiated private duplex evidence. Treat Office as a candidate for the isolated hardware bench, subject to capability verification. Kitchen has nearby music according to Gary, so it is useful for a noisy-room trial. MBedroom and Office can provide quiet comparison trials. Repeat each condition on the same device for a controlled noise comparison because room acoustics and firmware differ.

A harmless “What time is it?” request with the usual wake word was proposed for the TurnBased timing baseline. No corresponding spoken test was confirmed during this conversation. No physical duplex, echo rejection, barge-in or acoustic flush result was measured.

### Handoff and outstanding verification

- Assister local implementation includes the pipeline settings, SQLite migration, activation router, PCM replay tests and RealTimeTransportCapabilities contract. The 736 .NET tests and 20 browser tests passed in Phase 1. Two new transport contract tests passed in a separate focused run.
- EchoMuse source branch is published at e37a354858dbcefd576e61a1fe5936aab4fbbea5. The local Docker label identifies the staged tree used for the package. The final stale-frame assertion was exercised in the derived local test image. Preserve this distinction when reproducing the package.
- The source suite passed 2,728 tests with four skips. The coverage failure was addressed by a focused real-route test. Re-run whole-suite coverage on the published commit before declaring coverage parity. The packaged speech-fixture scenario results were split across runs because the longer fixture required a longer fake HA listening window. Keep fixture generation and duration adjustment reproducible in the next harness revision.
- Implement the bounded, explicitly enabled private grant probe and negotiated transport on the candidate controller. Verify hardware support, actual private listening, mic frame continuity, mute and disconnect, device cap, speaker flush delay and stale playback reports before enabling a RealTime runner. Use the ordinary v1 turn as the control case.
- Gary authorized pushing a new controller for this work. The candidate branch was pushed. No live controller deployment or firmware upgrade was performed in this session.
