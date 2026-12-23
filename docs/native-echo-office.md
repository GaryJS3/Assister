# Native Echo wake verification pilot

**Office now uses the [live assistant configuration](office-assistant.md) and can perform real actions.** The instructions below describe earlier diagnostic configurations for the same pinned device. The [development installation](office-duplex-results.md#office-development-installation) remains available for simulated requests. Keep the normal Assister service, EchoMuse controller, Kitchen and MBedroom running.

### Persistent Office installation

The [confirmed activation installation](realtime-progress.md#office-confirmed-activation) uses the dedicated `assisteroffice` build tag alongside `server` in the firmware fork. This pins the daemon to probe mode and isolates its endpoint, CA and token in `/data/local/etc/assister-office`. The endpoint list has one entry for 10.44.0.33 with both ports set to 18772 and mdns false. The build requires TLS, rejects plain pairing and waits for valid provisioning. The mute state remains in the existing device store. The server is enabled on Automation as `assister-office.service`. Watch `sudo journalctl -fu assister-office` for registration, local listening and recent score windows. A live process alone is insufficient.

Office's original slot A SHA-256 is `49a25bf65587b76facf232a58aa44f8e228a359fd8855702b7825e5716c36adf`. Slot B office-native-v3 SHA-256 is `242c2861cd948cc53c601eceac9ef0a03702a8e389bd1cc826085c4807f358f7`. The saved silent build `server_b.v2` SHA-256 is `b0ff6ddbfa61a0b5e68a82e09cccb8bb6490ba1322ae804d006184c6d03e744a`. Keep A intact. Issue certificates before building and set the client BuildUnix linker variable to the current Unix timestamp. That timestamp provides the TLS clock floor during early boot. The temporary process instructions below describe the earlier bench only.

The [systemd template](../tools/Assister.EchoProbe/assister-office.service) expects NativeEcho__DeviceId and NativeEcho__Token in the root-only office.env file. The installed unit sets the device ID directly. The key is a systemd credential. Use the self-contained Linux x64 publish directory and the two acoustic exports in oww. Verify both sockets, post-reboot telemetry and correct hardware mute state before attempting a speaker test.

As of the evening of 22 December, the active slot B contains the tagged development firmware. The original slot B hash above now identifies `server_b.v3`. The dedicated host uses a [development override](../tools/Assister.EchoProbe/development.conf). The feedback instructions below apply to the saved configuration.

### Confirmed wake feedback

Enable `NativeEcho__ConfirmedActivation=true` with an absolute `NativeEcho__WakeHistory` and `NativeEcho__FeedbackPort=10301`. Both peers must negotiate `assister_confirm_v1`. The authenticated data socket must identify with the current control epoch. Only a fresh verified crossing can light the listening ring and open a private session. The firmware rejects decisions older than 1.5 seconds. Its local buffer preserves a 260 ms lead plus speech during verification.

The controller accepts ordered 80 ms PCM frames (0x07, big-endian session and sequence) until a pause, a no-speech deadline or 6.4 seconds of audio. It sends `listen_close` before classifying feedback with Tiny.en. A short ambiguous correction can get one extra pass without the first four frames. Mute, disconnect and sequence gaps revoke the session. The device also enforces an eight-second limit. Disable confirmed activation and restart the service to return to silent verification while keeping Office pinned.

While the ring is listening, say “I didn't ask you”, “I'm not talking to you” or “false positive”. A direct correction ends the turn and records `false_positive`. “Cancel”, “Stop” and “Never mind” cancel without a label. Ordinary speech has no effects in this pilot. There is no follow-up window after the ring closes.

Run this from the workstation to see totals and the last ten reported wakes.

```powershell
ssh auto@10.44.0.33 'sudo -n /opt/assister-office/Assister.EchoProbe wake-report /var/lib/assister-office/wakes.jsonl'
```

The private JSONL file contains UTC time, device, candidate and session IDs, scores, fallback use, verification time, frame count and outcome. No transcript or audio is saved. Voiced turns go to Tiny.en on the trusted LAN even when the wake verifier did not need Whisper. The file is append-only with no automatic retention policy. Speaker trials use a separate file. Reports count explicit feedback only. Unlabelled wakes do not establish the true false-positive rate.

### Hardware bench setup

* Publish the isolated host with `dotnet publish tools/Assister.EchoProbe -c Release -r linux-x64 --self-contained true`. On Automation run as an unprivileged temporary process with a time limit. Set ASPNETCORE_URLS to the dedicated HTTPS listener. Configure Kestrel's default certificate and key from protected temporary files.
* Office on emOS v0.10 exposes a 115200 baud USB serial console. Match the USB serial to the controller inventory on every connection. ADB is absent. Back up /data/local/bin and /data/local/etc/echomuse over USB to a restricted directory. Verify the extracted binary and startup script against device hashes. The backup contains pairing secrets.
* The bench used a **disposable source copy** with Go references to `/data/local/etc/echomuse/` redirected to `/data/local/tmp/assister-office/` before cross-compilation. The ordinary build still reads production paths. Use a separate private directory and key pair for each trial. Check the transferred binary hash before marking it executable. Never install the isolated test binary as a boot slot.
* Verify the supervisor PID, child PID, executable path and active slot just before handoff. Run a detached, bounded device-side script that pauses the supervisor, terminates its child, confirms exit, runs the temporary process with the probe flag, and always resumes the supervisor after stopping the test process. Keep the installed slot and endpoint files intact. Allow time for the supervisor to restart the original service and recheck TLS and mute status in the controller inventory.

## Before connecting hardware

1. Preserve the running Office binary, its hash, boot configuration, device-specific settings, endpoint list and pairing material securely outside source control. Check disk space and prove an independent local recovery path. Office reported no previous firmware in the controller inventory. A failed native connection also removes access through the legacy controller shell.
2. Test a temporary process with automatic reversion before installing anything persistently. Use the fork branch `codex/assister-native-office` based on `e37a3548`, its pinned GoTinyAlsa submodule and the compiler from device/compiler. Build with the server tag and current BuildUnix. Do not change emOS or distribute the diagnostic binary as a fleet update.
3. Provide a dedicated lab CA and per-device token through private provisioning. Serve WSS with a certificate valid for the firmware's pinned name `echomuse-controller`. Avoid moving the shared controller's private key. Verify recovery of the original credentials. Use a device-local controller.json with one explicit endpoint (host, port, tls_port) and mdns false. Do not modify the fleet discovery list or advertise a second controller.
4. Confirm a trusted, non-recording Wyoming ASR endpoint. Wyoming receives candidate audio over TCP. Keep the hop local or on a protected network. Exclude request and socket bodies from diagnostics. The candidate may contain ambient speech even when it is rejected.

## Silent diagnostic mode and wire contract

* `NativeEcho__DeviceThreshold` controls both the threshold sent to the device and the lowest accepted candidate score. It defaults to 0.975. The Office trial sets 0.85, one frame, no sound. The scorer's two-second telemetry contains counters and peak scores. It can confirm local detection is active even when no candidates are submitted.
* In the isolated C# process set `NativeEcho__Enabled=true`, `NativeEcho__DeviceId` to the exact Office hardware ID from inventory (without the Assister provider prefix), `NativeEcho__Token` to the dedicated random link token (at least 32 characters), `NativeEcho__VerifierHost` and optionally `NativeEcho__VerifierPort` (10300). With the feature disabled neither native route is mapped. Supply TLS via the host's Kestrel configuration.
* Set `ASSISTER_WAKE_PROBE=1` only in the temporary firmware process. It requires paired TLS, `listen_session` and `assister_wake_probe_v1`. The normal microphone data writer is suppressed in probe mode. Unset the flag for legacy operation.
* Both sockets use X-EM-Token. The firmware registers on /control and identifies on /data. The probe rejects application audio on /data. The server waits for local listening and an explicit unmuted report before requesting the local wake loop. No /shell, OTA, pairing or discovery services are provided.
* A local Hey Jarvis crossing sends one JSON `wake_candidate` on /control. Its id is the device monotonic capture time in milliseconds. Its score accompanies base64 PCM16 little-endian mono at 16 kHz, exactly 20 × 80 ms ending at the crossing. A missing full window is dropped locally. No live microphone grant opens, playback continues and no activation cue is issued.
* The [C# probe](../src/Assister/Satellites/NativeEchoProbe.cs) accepts one control owner and increasing candidate IDs per connection. It asks Wyoming for English transcription with a two-second timeout. The diagnostic matches the first two words “hey jarvis” with punctuation and case normalized. It logs ID, score, result and verification duration. The firmware ignores `wake_probe_result` (match, reject or unavailable). No outcome starts a turn. This synchronous experiment does not measure production cancellation or handle commands.

## Choosing a verifier

The standalone host and Assister share the same probe handler. All modes are diagnostic. A match never activates the assistant.

* `NativeEcho__Verifier=Whisper` is the default and uses Wyoming as described above.
* `NativeEcho__Verifier=Hybrid` requires the Independent settings below and `NativeEcho__VerifierHost` (Wyoming ASR, port 10300 by default). The [router](../src/Assister/Voice/WakeVerification.cs) rejects independent v1 scores ≤0.10 and matches scores ≥0.99 locally. Set `NativeEcho__HybridAcceptScore` (0.5–1) to override the upper cutoff. Only scores strictly between the cutoffs send the same 1.6 s sample to Whisper. A timeout or transport failure returns unavailable. There is no fallback to the 0.5 verdict after a failure. The two-second Whisper timeout starts after local inference. Scores are model-specific and uncalibrated. Reassess the cutoffs if replacing the model.
* `NativeEcho__Verifier=Onnx` runs the original Office classifier with all three files below.
* `NativeEcho__Verifier=Independent` uses only the mel and embedding files below plus the bundled [v1 classifier](../src/Assister/models/hey-jarvis-independent-v1.onnx). Set `NativeEcho__IndependentModel` to override its path. It takes the minimum, maximum and mean of each embedding feature across the 20 frames, excludes the initial silence vector and accepts scores ≥0.5. It receives neither the device score nor the stock classifier output. Sharing the acoustic extractor can still correlate errors.

For both CPU options set `NativeEcho__ModelDirectory` to the directory containing the required Office exports. `NativeEcho__OnnxThreads` accepts 1–4 and defaults to one. Four worked best on the two tested VMs. These modes run without Wyoming. A missing model fails startup and an invalid score cannot confirm a wake.

| File from Office /data/local/share/echomuse/oww | SHA-256 |
|---|---|
| melspectrogram.onnx | ba2b0e0f8b7b875369a2c89cb13360ff53bac436f2895cced9f479fa65eb176f |
| embedding_model.onnx | 70d164290c1d095d1d4ee149bc5e00543250a7316b59f31d056cff7bd3075c1f |
| hey_jarvis_v0.1.onnx | 94a13cfe60075b132f6a472e7e462e8123ee70861bc3fb58434a73712ee0d2cb |

The [C# scorer](../src/Assister/Voice/OnnxWakeVerifier.cs) handles a complete 1.6 s candidate in isolation. Preserve 80 ms mel steps, the 480-sample overlap and raw PCM magnitudes. Batch the 76 × 32 embedding inputs and run the fixed-batch classifier over rolling 16 × 96 features. Use a silence embedding for absent history. Accept a peak of at least 0.975. Scores can differ from continuous detection when the detector saw additional context. Reusing the same classifier repeats some of its false positives. Keep the result diagnostic.

### Training the independent classifier

Use a fresh corpus directory. The [C# generator](../tools/Assister.EchoProbe/WakeCorpus.cs) sends scripted phrases to a Wyoming Piper host on port 10200. Check that it serves the specified voices. The generator resumes existing complete files by name. Clear the corpus or change the directory when changing scripts or voices. Synthesis may vary between runs.

```powershell
dotnet run -c Release --project tools/Assister.EchoProbe -- synthesize $env:PIPER_HOST ./data/corpus
dotnet run -c Release --project tools/Assister.EchoProbe -- train ./data/oww ./data/corpus ./data/trial.onnx
dotnet run -c Release --project tools/Assister.EchoProbe -- benchmark ./data/oww ./data/corpus/heldout $env:NativeEcho__VerifierHost - 1 4 ./data/trial.onnx
```

The [trainer](../tools/Assister.EchoProbe/WakeTraining.cs) reads only `train/*.pcm` with yes-/no- labels. It augments each clip three ways with timing, speed and gain changes. It fits class-balanced logistic regression on 288 standardized features, folds normalization into the weights and checks the exported ONNX model against the fitted equation. The benchmark accepts an optional independent model path after the thread count. Each local verifier runs its own complete feature extraction. To evaluate the shipped model, use the path below on any of the fixture directories.

### Replaying the comparison

Use PowerShell on Windows with System.Speech, the three listed voices in the script and FFmpeg. Choose a fresh output directory. The offsets in [Office replay results](office-wake-scores.csv) are specific to this corpus. If voices or rendering change, measure new crossings on the device before drawing conclusions.

```powershell
./tools/Assister.EchoProbe/New-WakeFixtures.ps1 -OutputDirectory ./data/wake-clips -OfficeScores docs/office-wake-scores.csv
dotnet run -c Release --project tools/Assister.EchoProbe -- benchmark ./data/oww ./data/wake-clips - - 3 4
dotnet run -c Release --project tools/Assister.EchoProbe -- benchmark ./data/oww ./data/wake-clips/candidates $env:NativeEcho__VerifierHost - 3 4 ./src/Assister/models/hey-jarvis-independent-v1.onnx
```

Use a dash to skip either the Wyoming host (port 10300) or the CTC model path. Specifying a host sends the test fixtures to that recognizer. Follow these arguments with rounds, ONNX keyword threads and optionally the independent model path. Each JSON line includes the expected label, outcome and elapsed milliseconds. Exclude round zero (one warmup per backend) and count unavailable outcomes separately. Timing starts after file loading, includes Wyoming connection and transcription, and excludes device detection and transport. Use nearest-rank percentiles. Repeated clips measure latency variation only.

The optional benchmark-only CTC control uses [Xenova's Wav2Vec2 base 960h export](https://huggingface.co/Xenova/wav2vec2-base-960h/tree/a19f851b3d42865797e410752b4c570c871e4825) with onnx/model_quantized.onnx (SHA-256 cd5040c147381580ed73258143dd8e0c28e800a09e74ee42ee2b3e8cb4d760a3). It uses two CPU threads and greedy decoding. After exploratory tests with clipped leading words, we checked for JARVIS as the first or second word. Whisper requires the phrase “hey jarvis”. The CTC results are exploratory and use the same fixtures used to select that rule.

### Hybrid comparison

Providing both the independent model and the Wyoming host adds the Hybrid row. It repeats feature extraction and times its own Wyoming request when needed. Filter to `Backend == "Hybrid"` and count `UsedWhisper` for the fallback rate. The separate Whisper control always sends every fixture to Wyoming during benchmarking. Use `benchmark-hybrid` with the same arguments to measure just Hybrid. Both commands accept an optional upper cutoff after the model path. Use 0.90 to reproduce the first trial.

```powershell
$model = './src/Assister/models/hey-jarvis-independent-v1.onnx'
./tools/Assister.EchoProbe/New-WakeFixtures.ps1 -Challenge -OutputDirectory ./data/challenge
dotnet run -c Release --project tools/Assister.EchoProbe -- benchmark ./data/oww ./data/challenge $env:NativeEcho__VerifierHost - 1 4 $model
./tools/Assister.EchoProbe/New-WakeCandidates.ps1 -FixtureDirectory ./data/corpus/heldout -OfficeScores ./docs/office-piper-scores.csv
dotnet run -c Release --project tools/Assister.EchoProbe -- benchmark ./data/oww ./data/corpus/heldout/candidates $env:NativeEcho__VerifierHost - 3 4 $model
```

Use the recorded offsets only for byte-identical Piper fixtures. For regenerated audio repeat the ARM replay below and replace the measurements with the new clip names, peaks and offsets. A blank crossing means the Echo sent no candidate. The reconstruction script requires a fresh candidates directory.

### Replaying a threshold sweep

The Office fork's temporary replay utility accepts `./office-sweep --sweep heldout/*.pcm challenge/*.pcm`. It loads a fresh scorer for each clip, pushes 55 frames with synthetic 80 ms timestamps and drains each frame's stats before continuing. It records the first frame at or above each bar in single-frame mode. The resulting timings describe audio position only. The procedure does not measure real-time CPU capacity or change the running detector. It assumes no prior refractory period, playback or competing wake.

The [Office sweep](office-threshold-sweep.csv) lists the peak, crossing offsets in ms and source hashes. Ms850 denotes the 0.85 bar. A zero means no crossing. Combine the matching 48 held-out Piper and 30 challenge PCM files in a fresh directory. Each distinct clip and offset produces one padded 1.6 s window, reused for any thresholds sharing that endpoint.

```powershell
./tools/Assister.EchoProbe/New-WakeCandidates.ps1 -Sweep -FixtureDirectory ./data/sweep -OfficeScores ./docs/office-threshold-sweep.csv
$env:NativeEcho__VerifierPort = '10300'
$model = './src/Assister/models/hey-jarvis-independent-v1.onnx'
dotnet run -c Release --project tools/Assister.EchoProbe -- benchmark-hybrid ./data/oww ./data/sweep/candidates $env:NativeEcho__VerifierHost - 3 4 $model 0.99
```

Join each nonzero offset to the benchmark name `<Clip>-<offset>`. Exclude round zero. For fallback timing filter to UsedWhisper. FallbackMs starts after independent scoring and includes routing, Wyoming I/O and transcription. Milliseconds includes independent scoring too. Both exclude Echo detection and device transport. To simulate intermittent use, set `ASSISTER_BENCH_PAUSE_MS=3000` for a separate run. The pause is outside the timer. Unset it before measuring consecutive requests.

## Interpreting wake diagnostics

In probe mode the firmware reports `wake_probe_stats` every two seconds on the authenticated control connection. It uses the existing scorer counters in place of the usual 30-second drain. The C# host records the UTC receipt time. Match a spoken trial to the surrounding windows, allowing for transmission and verification delay.

* Frames, warmup frames, drops, errors, peak score and threshold crossings cover one window. A low peak with healthy frame counts means the detector did not see a strong match. Missing windows require a connection and scorer check.
* Sent, missing, blocked and failed are cumulative during the process. Missing means a complete 20-frame sample was unavailable. Blocked includes stale detections and lost private state. Failed indicates a socket write error. Sent confirms a successful local write. Check the corresponding C# result to establish delivery. A crossing and its send can appear in adjacent windows.
* Scores below threshold do not send candidate audio. Do not lower the threshold based on unlabelled quiet-room measurements.

### Synthetic control

Build the firmware fork's `./tools/office_wake_replay` with the same ARM toolchain and server tag. Run it on Office with one synthetic 51,200-byte PCM file. It uses the installed keyword model and snapshot gate without opening a microphone, speaker or socket. The 55 frames include 20 silent lead-in frames, 20 fixture frames and 15 silent trailing frames. The reported endpoint is relative to the start of the fixture. To check ASR independently, replay the preceding 1,600 ms ending at that offset, padding the beginning or end with silence as needed. This bypasses room acoustics, hardware capture and AEC.

## Physical trial and recovery

Record deliberate wakes, missed wakes, TV dialogue and unrelated speech with timestamps and ground truth. Check mute, reconnect, a missing verifier, the absence of continuous PCM and the absence of cues on rejected wakes. Compare with server-only detection from the same position. Check whether the crossing comes too early for transcription. No assumption about accuracy follows from simulated transcripts.

Stop the temporary process, restore the original endpoint, trust material, environment and binary, then verify the original controller sees Office connected with its previous settings. Confirm ordinary wake, response, physical mute and the other rooms. Require independent recovery even if WSS never connected.
