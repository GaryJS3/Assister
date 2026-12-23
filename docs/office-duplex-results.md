# Office duplex bench, 22–23 December 2026 UTC

**Historical simulator results.** Office now runs the [live assistant configuration](office-assistant.md). Restore simulator mode before replaying scripted action trials. The small number of trials and the observed echo failures rule out wider rollout. See the [requirements](realtime-office-duplex.md), [stages](realtime-office-duplex-stages.md) and [individual scripted trials](office-duplex-trials.csv).

## Office development installation

On 23 December the Office supervisor launched the current tagged firmware from slot B at 02:28 UTC. Automation restarted the current Linux x64 host at 02:27 UTC from `/opt/assister-duplex` under the existing `assister-office.service`. Its [persistent override](../tools/Assister.EchoProbe/development.conf) lives at `/etc/systemd/system/assister-office.service.d/development.conf`. The original service directory still supplies the acoustic models and TLS certificate. There is one Office owner. Keep the development pair running between sessions. No timed revert is installed.

| Active artifact | SHA-256 |
| --- | --- |
| Office server_b | ac5c464ff539954d7baf0d6ff42871d525673a3f4a2bd4e0bd3db69ac7e0dd66 |
| Assister.dll | 2248e53b83268678ad7c0e15cb3e834cb0a7168bb33d1eb5124eedffde010460 |
| Assister.EchoProbe.dll | cc3c01124aa872ac9b353010719fc5b10e12056ec3eee182e49fee48087544a6 |

The development grant lasts at most 18 seconds before the renewal policy applies. The device threshold remains 0.85. Wake verification and ordinary recognition still use Tiny.en on port 10301. Office enables early restore, early stop and the optional stop check on port 10300. See [stop and acknowledgment timing](#stop-and-acknowledgment-timing). `NativeEcho__PilotVoiceDivisor` divides only outgoing simulator PCM. The supported range is 2–24 with a default of 10. Office uses 4 following the [USB microphone trials](#usb-microphone-trials).

The USB identity matched the service. The device reported local listening, unmuted status and both authenticated sockets. At 20:59 UTC a deliberate service restart recovered the socket pair in about six seconds and wake telemetry resumed. No power cycle was tested. The initial PC speaker attempts produced no wake crossing. The [later retry](#pc-speaker-retry) reached the simulator.

The Release solution passed 742 unit and component tests and 109 integration tests. The new pilot socket case feeds the attenuated response back at microphone rate, checks the next independent utterance on separate recognition and stop verification ports, then checks for capture closure and tagged cancellation. This covers the protocol without establishing acoustic performance.

**Recovery when requested.** The previous feedback binary is saved as `/data/local/bin/server_b.v3` with the [original slot B hash](native-echo-office.md#persistent-office-installation). Slot A and the original host under `/opt/assister-office` remain intact. Verify the USB identity, supervisor, running child and hashes first. Stop only the dedicated service, remove only its development override and reload systemd. Preserve the development binary, copy the verified v3 binary to a temporary sibling, check its executable mode and hash, and rename it over server_b. Keep the boot link on server_b. Terminate the verified child gracefully so its existing supervisor starts v3. Start the dedicated service and check both sockets, local listening, mute status and a known wake. No recovery is needed between development tests.

### PC speaker retry

At 21:17–21:19 UTC, Zira spoke “Hey Jarvis”, paused 400 ms after synthesis playback returned and asked “What's the forecast?” through the PC default output. All eight attempts crossed the device threshold. Hybrid verification granted five sessions. The first three wakes at normal rate yielded one grant. One faster wake (+1) was rejected. All four subsequent wakes at rate −1 were accepted. Only the wake rate changed. This short sequence cannot establish an optimal rate. The retry recognizer stayed off and the pilot used the settings above.

| UTC grant | PC input during forecast | Observed result |
| --- | --- | --- |
| 21:17:13 | None | One forecast, zero gaps. A volume dip was requested 89 ms before completion. Two ignored detections and no additional request. |
| 21:18:28 | “Actually, tomorrow” at 6.26 s from PC start | Lowered reply 18 during playback, classified a correction and played tomorrow under reply 19 with zero gaps. Two requests total. |
| 21:18:52 | “Stop” at 5.91 s | One ignored detection, then Stop at 6,716 ms of grant time. Session closed at 6,739 ms with one request. The 23 ms interval excludes recognition and does not measure audible cutoff. |
| 21:19:07 | “Mm-hmm” at 6.11 s | Failed. The simulator selected time and replaced the forecast. No transcript was saved to determine the source of the error. |
| 21:19:30 | “Mm-hmm” at 6.12 s | Ignored the interruption, restored volume after 1,554 ms and finished the original reply with zero gaps. One request total. |

No synchronized room recording was made. These observations motivated the [acknowledgment retest](#acknowledgment-retest).

### Acknowledgment retest

The C# detector now allows two samples of clock drift when tracking a match and subtracts up to three early reflections. During playback it requests lower volume after two consecutive strong frames (at least 1.5 times the speech threshold) or four consecutive quieter speech frames. Two isolated loud frames can still reach ASR. The Echo also has an independent provisional volume dip. The host logs changes in the device's reported volume state separately from its own requests.

While a reply or its echo tail overlaps speech, time requests need a recognizable question or instruction. An isolated “time” remains available outside playback. The text filter recognizes repeated acknowledgments and short acknowledgments joined to a fragment of the reply. Explicit corrections and stop commands retain their own handling.

The first host build at 21:28 UTC still lowered the forecast in one of two no-interruption trials. Its “Mm-hmm” trial restored the reply correctly. The stronger sustained-speech requirement went live at 21:31 UTC. In two further no-interruption trials the host never requested a dip, but the device independently reported one near the end of reply 22. Both overlapping “Mm-hmm” trials restored the forecast. One early acknowledgment preceded playback and was excluded. One correction was ignored with one reported playback gap. A repeat switched to tomorrow. A direct time question and a stop both worked.

At 21:37 UTC the Office development firmware was updated in slot B. The previous tagged build remains in `server_b.duplex1` (SHA-256 `af774e38d3ca63085b3c3f827b75a8b2690d0210b57ed0817c6320f574241408`). Slot A and the saved feedback image are unchanged. The firmware now requires two adjacent 160 ms microphone batches for marginal speech, still responds to a strong voice in one batch and ignores residuals when no audio remains queued. Provisional dips expire after 480 ms unless the host takes over. Speaker settings, wake thresholds and optional stop verification stayed unchanged.

For the final run, Zira used rate −1 for the wake alone. The PC waited for the forecast selection log and another 1,250 ms before speaking over the Echo. The [repeatable trial script](../tools/Assister.EchoProbe/Invoke-OfficeConversation.ps1) uses the same sequence and prints decisions and timing without a reference microphone. Run it from this Windows workstation with the isolated development service active. Allow each 18-second session to close before starting another.

| Final pair, 21:37–21:40 UTC | Result |
| --- | --- |
| Forecast alone, replies 17 and 22 | Both completed with one request each. Neither the device nor the host reported a volume dip. |
| “Mm-hmm”, replies 18 and 21 | Both retained the original reply and one request. The host received volume restoration reports 1,607 and 1,593 ms after the respective lowered-volume reports. |
| “What time is it?”, replies 19–20 | The time answer replaced the forecast. Two requests total. |
| “Actually, tomorrow”, replies 23–24 | The correction switched to the tomorrow forecast. Two requests total. |
| “Stop”, reply 25 | Recognized at 6,643 ms. Session closed at 6,663 ms with one request and no acknowledgment. |

All seven verified on the first attempt. Six normal completion reports showed zero gaps. The 20 ms stop interval starts after recognition and ends at host session closure. Neither this interval nor the reported volume changes establish audible timing. These are short trials from one position. Repeat across speakers, levels and positions before estimating reliability.

The final Release solution passed 761 unit and component tests and 109 integration tests. The Office fork passed eight Go package suites. Duplex, listening, client and speaker tests also passed with the race detector.

### USB microphone trials

The quiet pilot voice came in part from a 20 dB cut in the host's outgoing PCM. The Office override now divides samples by 4, an increase of 7.96 dB relative to dividing by 10. The Echo hardware setting, PC speaker level and USB microphone gain stayed fixed. The PC's USB microphone was beside the Echo. No raw audio or recognition text was saved.

Run in PowerShell 7 on the PC with Zira and ffmpeg installed. The microphone option enables DirectShow metering. Without it the script still runs the conversation trials. Verbose output includes the PC origin time and 50 ms RMS readings.

```powershell
./tools/Assister.EchoProbe/Invoke-OfficeConversation.ps1 -Verbose `
    -Microphone 'Microphone (USB PnP Audio Device)' `
    -Trials 'Baseline','Mm-hmm.','Actually, tomorrow.','Stop ... the tea timer.','Mm-hmm.','What time is it?','Baseline','Stop.'
```

Only the uninterrupted trials are suitable for comparing reply levels. The PC wake and question window was 0–3.9 s from PC start. The reply window was 5.7–10.2 s. Room noise was around −48 dBFS and the PC prompt was around −22.6 dBFS. These fixed-window readings include pauses and depend on placement. They do not measure sound pressure in the room.

| Divisor in trial order | Forecast window RMS, dBFS | Observations |
| --- | --- | --- |
| 10 | −34.3 | Original setting. |
| 5 | −30.4 | No dip. |
| 3 | −26.6, −26.8, −29.4, −27.7 | The third trial had two unintended dips. One started on the Echo and one on the host. |
| 4 | −29.0, −28.3 | Both forecasts completed without dips or extra requests. The median was about 5.7 dB above the original trial. |

The first early restore experiment accepted any provisional result the simulator would ignore. That allowed a brief rise between “actually” and “tomorrow.” The next build accepted only an explicit acknowledgment. For a lowered reply and at most 12 voiced frames it sent one copy to the same LAN recognizer after 320 ms of quiet, with a 500 ms timeout. Resumed speech, a completed phrase or a changed reply invalidated the check. This build always waited for recognition after 880 ms of quiet before changing the request or stopping listening.

#### Explicit acknowledgments, 21:57–22:01 UTC

All 12 PC wakes verified on the first attempt. Each trial started with a forecast. All ten normal completion reports had zero gaps. The two standalone stops closed without a spoken response. No real device actions were enabled. The extra trials used `-Trials 'Okay.','Yeah.','Uh huh.','Stop.'`.

| Input during forecast | Device and simulator results |
| --- | --- |
| No interruption, twice | One request each. No volume changes. |
| “Mm-hmm”, twice | Same reply retained. Full recognition restored volume after 1,572 and 2,304 ms. |
| “Okay”, “Yeah”, “Uh huh” | Same reply retained. Early restoration after 632, 678 and 610 ms respectively. |
| “Actually, tomorrow” | One dip, then a correction to tomorrow without an intermediate rise. |
| “Stop … the tea timer” with a requested 400 ms break | The simulator selected the named command and answered. The session stayed open. |
| “What time is it?” | One dip, then the simulated time replaced the forecast. |
| “Stop”, twice | Host session closure 41 and 59 ms after classification. |

Volume times run from receipt of the device's lower-volume report to its restored-volume report. Across the five acknowledgments the median was 678 ms and the nearest-rank 95th percentile was 2,304 ms. “Mm-hmm” still needs work. The simulator retained the correct reply in both trials but neither reached the fast path.

For the two stops, short SSH clock exchanges put Automation about 297 ms ahead of the PC. Subtracting that offset and the PC origin from the journal's stop decision placed it at 7,961 and 7,970 ms into the traces. The first six consecutive 50 ms bins at or below −42 dBFS (rounded RMS) began at 8,206 and 8,145 ms respectively. Estimated decision to quiet was **245 and 175 ms** (median 210 ms, nearest-rank 95th percentile 245 ms). The threshold is about 4–6 dB above the room floor. The PC began issuing the stop prompts at 6,177 and 6,207 ms, well before the decisions. These estimates include mic and driver timing uncertainty. Speech pauses can also look quiet. Two trials cannot establish the 250 ms reliability target.

The Release solution passed 767 unit and component tests and 110 integration tests. The pilot socket test now covers divisors 10 and 4. The host tests check that the preview retains the original frames across a pause and cannot dispatch a request or close the grant.

### Stop and acknowledgment timing

The current Office override enables `NativeEcho__EarlyStop` separately from `NativeEcho__EarlyRestore`. Both default to false. The host takes at most one copy after four quiet 80 ms frames during a lowered reply. It retains the complete phrase and the 500 ms preview timeout. A preview applies only to its original utterance, grant and reply. Resumed speech invalidates it.

* A literal normalized “stop” can close the session after nine consecutive quiet frames (720 ms). The pause overlaps the recognition work. Speech resuming after eight quiet frames still goes through full recognition, as do corrections and longer commands. A longer pause could still split a named request.
* An explicit acknowledgment can restore gain as soon as the preview arrives. This includes variants like “M-H-M” and an acknowledgment joined to an exact reply fragment. For a possible hum, the detector also checks for at least two low-frequency frames among five to eleven voiced frames. A short unsupported two- or three-word result with no recognized topic or command cue can then restore gain after six quiet frames (480 ms). This heuristic can misidentify other short speech. It never commits an intent. Volume reduction requires fresh sustained speech after restoration.
* The existing optional second recognizer is enabled on Office after a supervised comparison. It checks only eligible unresolved full results and keeps the original stop scope. It can be slower than the primary recognizer. It recovered one standalone stop and did not run on the missed timer request in the final group.

During tuning, two early standalone stops used the preview. One of two paused timer commands was ignored. Suppressing quiet audio around the edges of preview clips did not fix “mm-hmm” and was removed. No transcripts or room audio were saved.

#### Early stop comparison, 22:14–22:21 UTC

Zira spoke through the PC speakers with the USB mic beside Office. Eleven trials ran with the optional second recognizer off and six with it on. All 17 sessions closed. All 13 normal completion reports had zero gaps. Counts below include misses. Timing distributions include only successful detections.

| Test | Check off | Check on |
| --- | --- | --- |
| “Stop” | 2/3 stopped, one ignored. The last volume dip to decision took 840 and 796 ms. | 2/2 stopped. One took 960 ms. The second recognizer recovered the other in 2,247 ms from the last dip. The device also dipped once before that interruption. |
| “Mm-hmm” | 3/3 kept the forecast. Restoration took 984, 1,595 and 1,120 ms. | 2/2 kept the forecast. Restoration took 1,176 and 984 ms. |
| “Stop … the tea timer” with a 400 ms requested break | Both ignored. Neither closed the grant. | One ignored, one named request. Neither closed the grant. |
| Other controls | One uninterrupted forecast without dips. “Okay” restored in 629 ms. “Actually, tomorrow” switched to tomorrow without a rebound. | No other controls. |

The previous two stops took 1,092 and 1,131 ms from the last device dip report to the host decision. The three early stops had a median of 840 ms. Including the recovered stop, the median was 900 ms and nearest-rank p95 was 2,247 ms. The PC speech call to decision took 1,489, 1,516, 1,544 and 2,877 ms (median 1,530 ms). That includes PC synthesis and playback startup. The five “mm-hmm” restorations had a median of 1,120 ms and p95 of 1,595 ms, compared with 1,572 and 2,304 ms in the earlier pair.

With the same USB threshold and clock comparison as above, the four stop decisions preceded sustained quiet by roughly 314, 320, 296 and 284 ms (median 305 ms, p95 320 ms). These estimates exceed the proposed 250 ms target. Noise, syllable timing and USB buffering limit precision. Shorter recognition does not by itself flush hardware buffers sooner. Repeat with more voices and positions before making reliability claims. The paused timer misses and slow fallback remain open.

The Release solution passed 782 unit and component tests and 110 integration tests. Tests cover recognition during the pause, a continuation after eight quiet frames, high- versus low-frequency input, command fragments and a lone residual frame after restoring gain.

### Paused commands and smaller playback buffer

At 22:31 UTC Office started the smaller-buffer firmware in slot B. The previous firmware is saved as `server_b.duplex2` (SHA-256 `39af68c43c9ae1ab6619f2356b74c1ff49b110f399c590ba440906db96961680`). The hashes of slot A and the saved feedback build still match the recovery record. The Office build writes two 1,024-frame halves per mixer block. The live ALSA parameters showed 4,096 frames at 48 kHz (85 ms), down from 8,192 (171 ms). The default build still uses 8,192. Network packets and mixer blocks remain 2,048 frames. Receipts exclude one block in the writer plus the entire hardware buffer until drain completes.

Four preliminary trials used this firmware with the previous host. The baseline and paused timer completed. One standalone stop was ignored and one required the second recognizer. The USB signal reached full scale later in the latter trial, so it could not isolate when the Echo went quiet. The kernel logged an underflow during the timer reply. These four trials are separate from the combined results below.

The host installed at 22:35 UTC marks an internal pause after at least three quiet frames (240 ms) with at least two voiced frames on each side. The detector keeps the original frames. An unresolved overlapping request with two to eight words can receive a second pass over the full audio. The retry must be an explicit named stop and agree on the stop verb or the recognized object. It cannot replace a recognized object with another or collapse a paused request into a global stop. A pause long enough to end the utterance can still split the command.

#### Combined trials, 22:35–22:41 UTC

The PC spoke 15 times using the same voice and volume. All sessions closed. The ten normal completion receipts reported zero software gaps. One forecast completed while the host was waiting for a second pass. Only the simulator's named-command category was recorded, so these results do not establish exact target transcription or control of a real timer or fan.

| PC input | Result |
| --- | --- |
| “Stop … the tea timer” with 400 ms requested pause | 4/4 named commands. Two used the retry. No global stops. |
| “Stop … the kitchen fan” and “Stop … the tea timer” with 500 ms requested pause | 2/2 named commands. The fan trial used the retry. No global stops. |
| Standalone “Stop” | 6/6 closed without a spoken response. All six used the early result. |
| Forecast alone, “Mm-hmm”, “Actually, tomorrow” | One each. Uninterrupted forecast, volume restored after 973 ms, and correction to tomorrow respectively. |

Use the [PC speaker script](../tools/Assister.EchoProbe/Invoke-OfficeConversation.ps1) with `-PauseMs 500 -Trials 'Stop ... the kitchen fan.','Stop ... the tea timer.','Stop.'` for the longer pauses. The break specifies a synthesis request. Actual gaps can vary.

The PC clock trailed Automation by about 293 ms. Using the same six-bin USB quiet threshold as before, the stop decisions preceded quiet by approximately **229, 173, 155, 143, 583 and 239 ms**. Median 201 ms, nearest-rank p95 583 ms. Five of six were within 250 ms, below the 95% target. The 583 ms trial had a pre-wake room level of −37.2 dBFS, already above the −42 dBFS quiet threshold. It is included. These are room-level estimates and include microphone buffering. The earlier median was 305 ms across four stops. The two small samples do not establish a reliability rate.

ALSA still reported underflows, usually around four seconds after normal completions. The previous firmware also logged underflows. One reply had an unrequested brief dip during a named-command response. Check the driver and longer uninterrupted playback before considering the smaller buffer for other devices. Office remains on the development build. Release tests passed (792 unit/component and 110 integration). The device passed the default speaker and duplex tests, eight Office-tagged suites and four race-enabled suites.

### Hardware underflows and exact targets

#### Speaker investigation

The previous 85 ms firmware is saved as `server_b.duplex3` (SHA-256 `530960c46f16089008bc36f1e2c10ad8d6d5836f7963824bd8d9e42b689944e3`). A temporary diagnostic build timed the mixer, echo and level callbacks, amp mute, hardware writes and loop intervals. The PC asked for the forecast, interrupted a second forecast with a paused tea timer request, then interrupted a third with a standalone stop. Both normal completions reported zero software gaps. Both showed a kernel `mtk_pcm_I2S0dl1_pointer underflow` and ALSA restart about 4.1 seconds after the last voice block. Neither showed a loop interval over 60 ms or an obvious stall in the measured steps. The cancelled forecast had no restart.

The duplex reader now zero-pads the short last mono packet to 2,048 frames before mixing. Wire offsets and final receipts count only the original samples. The 48 kHz stereo hardware ring remains at four 1,024-frame periods. Tests check the silence and played counts for tails of 1, 321, 1,024 and 2,047 samples. The diagnostic instrumentation was removed.

The first four padded trials (two forecasts, one paused timer and one “Mm-hmm”) had no new kernel underflows. Two different errors then appeared during target testing. At kernel uptime 56,267.404 s the playback pointer underflowed during the office fan trial's forecast. ALSA prepared again and the trigger time changed. That forecast still reported zero software gaps. At 56,339.260 s the interrupt handler reported an underflow without a new prepare or trigger time. Padding alone did not resolve the problem. Check both driver messages and the trigger time alongside application gaps in longer tests. The earlier four-second pattern does not explain the restart during playback.

#### Exact simulator selection

The [pilot inventory](../src/Assister/Voice/PilotStopTargets.cs) contains tea, coffee, pasta, kitchen and office timers, kitchen, office and bedroom fans, and kitchen and office alerts. A named response repeats one fixed label or asks for clarification. The [PC exercise](../tools/Assister.EchoProbe/Invoke-OfficeConversation.ps1) derives the expected target from its own input and compares it with the simulator selection. A category match alone no longer passes. The logs keep the test prompts, fixed labels and level measurements without saving microphone audio or ASR transcripts. No real actions run.

| PC speech with the first exact-target host | Result |
| --- | --- |
| 400 ms pause, eight known targets | 6/8 exact. Tea, coffee, kitchen and office timers plus kitchen and bedroom fans. Kitchen fan and office timer needed the retry. Office fan was missed and pasta timer prompted clarification. |
| 500 ms pause, four known targets | 2/4 exact. Both alerts matched. Office fan and pasta timer were missed. |
| 500 ms pause, unknown garage fan | Asked for clarification. |
| Two standalone stops | Both closed silently using the early result. Estimated 202 and 165 ms from decision to USB quiet. |

Across those 15 sessions there were no wrong selections or global stops on a named command. The two quiet estimates use the earlier six-bin threshold and a PC clock correction of about 295 ms. The 23:05 host tightens retry agreement to the whole phrase so a request like “kitchen or garage fan” cannot lose the unknown alternative. It also distinguishes a misheard “time” from a misheard “fam” when checking the requested object.

With the stricter host and a 400 ms pause, kitchen fan and office timer matched again. “The fan in the office” was missed. “My pasta timer” and the unknown garage fan prompted clarification. A standalone stop closed silently with an estimated 207 ms to quiet. Across both host builds the PC requested 16 known targets with a pause, including repeats. Ten were exact. The six misses all involved the office fan or pasta timer.

Another pointer underflow at kernel uptime 56,630.758 s restarted playback during the office timer trial's forecast. The device was computing firmware checksums at the time. The timing alone cannot establish causation. The later [status read experiment](#status-read-experiment) explains why health checks now use uptime and kernel events.

The PC then tried “Stop the office fan” and “Stop the pasta timer” without inserting a pause. Both were ignored. No new driver messages or trigger changes appeared. Pause timing alone cannot explain the misses. Compare the two recognizers on clean speech and overlapping playback for those same names before relaxing agreement.

All 30 sessions closed. The 27 sessions on padded firmware produced 24 normal playback receipts with zero software gaps, two kernel playback restarts and one interrupt underflow without a restart. Across 18 known-target requests, including eight repeats concentrated on difficult names, ten selected the exact target. Neither of the two unknown-target requests selected a device. No named request closed the session as a standalone stop. This was one PC voice in one room.

Release tests passed (826 unit/component and 110 integration). The device passed the default speaker and duplex tests, eight Office-tagged suites and four race-enabled suites.

### Controlled scheduling and availability

The [serial measurement script](../tools/Assister.EchoProbe/Measure-OfficeScheduling.ps1) checks the Office USB identity, Echo server process, two controller connections, configured audio format and CPU sensor. It skips load if the initial temperature is 60 °C or higher. One sample runs one bounded job. `Idle` waits four seconds. `Read` reads the active 13,705,176-byte server file ten times to the null device. `Hash` checksums the same input and `LowHash` runs the checksum at nice +10. Only the test job changes priority. Each file workload has a six-second timeout.

Run from Windows PowerShell with the USB serial console free. To overlap the load with speech, the [conversation exercise](../tools/Assister.EchoProbe/Invoke-OfficeConversation.ps1) waits for a verified wake and confirmed forecast. Use a baseline trial so the serial measurement cannot delay an interruption.

```powershell
./tools/Assister.EchoProbe/Measure-OfficeScheduling.ps1 -Load Hash -Verbose
./tools/Assister.EchoProbe/Invoke-OfficeConversation.ps1 -Trials Baseline -ForecastLoad Hash -Microphone 'Microphone (USB PnP Audio Device)' -Verbose
```

`ServerWaitMsPerSecond` sums the change in runnable wait from each server thread's `schedstat` and divides by elapsed seconds. Several threads can wait at once. This measures scheduling pressure across the server. It cannot identify how long the speaker writer waited. `wait_max` is a lifetime high for the observed threads. The initial comparison below used ALSA timestamps and recorded the maximum free frames since the previous status read. The current script uses device uptime and kernel event timestamps after the [status read experiment](#status-read-experiment). Compare the last playback start and last underflow across the whole batch because an event can fall between samples or age out of the kernel log.

Without speech and with the default two-core minimum, server wait was 56 and 63 ms/s in the idle controls. It rose to 246 and 276 ms/s during normal checksums and 212 and 241 ms/s during lower-priority checksums. Both cached read jobs finished in about 0.2 seconds. At uptime 56,994.668 s the interrupt handler logged an underflow during setup of the second idle control, around 3.8 seconds after a checksum finished. There was no playback restart.

#### Spoken load comparison

Zira asked for [16 forecasts](office-duplex-scheduling.csv) with the USB microphone next to Office. Each block ran idle, checksum, read and lower-priority checksum, then the reverse order. The first block used the installed two-core minimum. In the second, `-ThreeCores` temporarily raised the MediaTek hotplug minimum from two to three at forecast confirmation. The script allowed 300 ms to settle and checked the setting afterward. The device shell restored two on exit for all eight samples. The CPU governor, thermal ceilings, playback buffer and server priority stayed unchanged.

| Work during the forecast | Default minimum, wait in ms/s | Three-core minimum, wait in ms/s |
| --- | --- | --- |
| No added work | 216.6, 247.0 | 52.7, 75.2 |
| Normal checksum | 193.1, 212.0 | 173.0, 193.7 |
| Lower-priority checksum | 229.4, 201.6 | 232.0, 178.4 |
| Cached reads | 433.7, 590.0 | 234.9, 119.2 |

The default minimum allowed a third core to come online during all four checksum runs. The server spent less time waiting in the three-core idle samples. The lower-priority results overlapped. The highest observed thread wait increased from 20.0 to 30.8 ms during the first three-core lower-priority checksum. The highest CPU temperature at sample end was 43.9 °C. Read windows lasted only 0.21–0.28 s. The storage counter recorded zero sectors read across the measured jobs, so physical flash contention remains untested.

All 16 wakes succeeded on the first attempt. All sessions closed with one reply and zero reported software gaps. The ALSA trigger stayed at `1797980801.548138389`. The interrupt handler logged one underflow at 57,183.084 s near the end of a normal checksum and another at 57,341.740 s during setup for a three-core read, 4.2 ms before CPU2 reported booting. The latter preceded the measurement window and is absent from the CSV change flags. Neither caused an ALSA prepare. The USB microphone saw one run of six quiet bins during a lower-priority checksum in the three-core block. It coincided with the usual mid-sentence pause region. Levels alone cannot distinguish a speech pause from a short dropout.

Keep the existing two-core minimum for now. With just two samples per condition, a fixed block order and a longer individual wait in the three-core block, the results do not establish a reliability benefit from making the change permanent.

The PC then spoke four interruptions on the installed settings without simultaneous serial measurements. Two standalone stops closed silently with estimated quiet at 97 and 341 ms after recognition. The 400 ms paused command selected the tea timer. “Mm-hmm” restored the forecast after 2,184 ms via the full recognition path. The second stop missed the 250 ms goal. No new driver events appeared during these trials.

#### Status read experiment

At idle, four groups of 20 reads alternated static `hw_params`, live `status`, live `status` and static `hw_params` for the same playback substream. The same grep process pattern and 120 ms sleep separated reads. The kernel reported a pointer underflow in the context of the process reading live status at uptime 57,488.257799 s. The driver prepared again and completed its start at 57,488.273497 s, about 16 ms later. Neither static group produced a driver event. Both controller sockets and the Echo server PID survived the playback restart.

Avoid polling live ALSA status for health checks on Office. The serial script now reads the configured hardware format and checks kernel logs for driver starts and underflows. This experiment implicates a diagnostic read as one possible trigger. It does not explain all previous failures. In particular, the earlier speech comparison included live status reads, so its warnings cannot be attributed to scheduling alone.

After removing live status reads, the PC repeated two forecasts under normal checksum load on the installed settings and one standalone stop. Both forecasts reported zero gaps. The stop closed silently and reached estimated quiet after 267 ms. No further kernel underflows or playback starts appeared. This short retest does not establish a fix for spontaneous underflows.

#### Online checks

Across 703 seconds, two overlapping monitoring runs from Automation produced 705 network samples. All 705 pings returned (median 8 ms, p95 16 ms). Every socket sample showed the same two established TCP connections. The server PID remained 4993, the controller logged no reconnects, all 23 spoken sessions closed and wake telemetry resumed. Final CPU temperature was 40.6 °C. The installed settings remain at two minimum cores with the 85 ms buffer. No firmware or controller restart was needed.

This covers a short, connected bench run. Before a wider rollout, measure a longer uninterrupted run with no serial probing during playback, exercise recovery from lost connectivity, and verify the stop latency distribution. Use controller telemetry and independent acoustic levels throughout.

### One-hour soak and link recovery

**Continuous run, 22 December 23:27:03 to 23 December 00:27:03 UTC.** The installed pair ran with the two-core minimum and 85 ms hardware buffer. The PC used Zira and the USB mic in their existing positions. Each of the [30 scheduled trials](office-duplex-soak.csv) had one wake attempt and one forecast request, starting 45 seconds into each two-minute interval. There were no simulated outages or serial reads during the hour. The independent observations cover different failure modes.

| Observation | Result |
| --- | --- |
| Reachability from Automation | 3,499 of 3,499 pings returned. Median 5.86 ms, p95 44.1 ms, max 164 ms. Longest interval between sample starts 1.183 s. |
| Connection continuity | Same two established TCP endpoints at every sample. No re-registration, service restart or change of Echo server PID. |
| Local listening | 1,800 controller telemetry windows, longest interval 2.294 s. No reported drops, errors, missing, blocked or failed probes. All 30 scheduled wakes reached the verifier. |
| End-to-end requests | 29/30 produced a forecast. The verifier rejected trial 20 before a session opened. Exactly 29 grants, 29 simulator selections, 29 completion receipts and 29 session closes. |
| Software queue | 28/29 completions reported zero gaps. Trial 25 ran out of queued data for one 2,048-frame mixer interval (about 43 ms). The receipt cannot establish whether it was audible. |
| Physical playback | The USB mic measured all 29 reply windows at −29.1 to −27.6 dBFS. Five contained six or seven consecutive quiet bins near the same point in the forecast. |
| Kernel playback | One pointer underflow at uptime 61,147.580 s, during trial 28. ALSA prepared again and started at 61,147.604 s. Neither the daemon nor its connections restarted. |

The driver restart and queue gap occurred in **different trials**. Trial 28 reported zero software gaps. The kernel ring still covered the start of the hour. The restart without live ALSA polling shows that diagnostic reads cannot explain every incident. The USB meter uses roughly 50 ms bins and cannot rule out a 24 ms interruption. In the CSV, quiet bins are at or below −42 dBFS in the fixed 5.7–10.2 second reply window, and their end time is relative to the PC starting the wake. No audio or recognition text was retained.

The [soak runner](../tools/Assister.EchoProbe/Invoke-OfficeSoak.ps1) packages the same sampling and PC exercise for another run. The [report script](../tools/Assister.EchoProbe/Measure-OfficeSoak.ps1) reads a completed or partial run. Use a new local directory and compare controller logs and kernel event timestamps separately. The scripts do not disrupt network traffic.

```powershell
./tools/Assister.EchoProbe/Invoke-OfficeSoak.ps1 -OutputDirectory .codex-local/office-next -Trials 30
./tools/Assister.EchoProbe/Measure-OfficeSoak.ps1 -Directory .codex-local/office-next -TrialCsv .codex-local/office-next.csv
```

#### Network interruption tests

After the soak, Automation dropped packets in both directions only between Office and the dedicated simulator's TCP port 18772. Each test used a kernel timeout on the address entry and a separate cleanup timer. Packet counters confirmed actual drops. ICMP remained available. These tests cover an unresponsive controller path while Wi-Fi stays associated.

| Interruption | Recovery after packet flow resumed | Speech check |
| --- | --- | --- |
| 8 seconds idle | Same socket pair. Queued telemetry arrived after about 0.9 s and the normal cadence resumed. | Fresh wake and forecast, zero software gaps. |
| 8 seconds during a forecast | Session closed about 1.0 s after the cut. Fresh control registration and authenticated data link ready 6.8 s after restoration. | USB levels fell to room level during the cut. No completion receipt for the interrupted reply and no replay logged. Fresh forecast completed with zero gaps. |
| 65 seconds idle with a PC wake during the outage | New authenticated pair ready 7.1 s after restoration. First wake telemetry at 8.8 s. | The blocked wake received no grant and did not start a delayed session. |

After the long outage, a new forecast completed with zero software gaps. “Stop … the tea timer” was initially ignored after the retry failed. A standalone stop closed silently with estimated quiet 130 ms after recognition. A further forecast completed normally, and a repeat of the same paused command selected the tea timer directly. The physical command tests used simulated actions only.

The six-minute recovery monitor saw two changes of socket pair and 347 successful pings. Both the Office daemon and the controller retained their original PIDs. There were no additional kernel playback starts or underflows. The controller was active with both links established and wake telemetry running at the final check. All temporary packet filters and cleanup timers were gone. These results establish automatic recovery for the tested controller interruptions. Wi-Fi reassociation, cold boot and longer-term playback reliability remain open.

### Playback reserve and driver buffer

The 23 December build separates the two sources of interrupted playback seen in the first soak. The Office supervisor launched the new slot B binary. The earlier build remains at `server_b.duplex4` (SHA-256 `5aa75425953cdc74ada8e59877aded72178341bc61623118ef14b79f8c936009`). The previous host remains under `/opt/assister-duplex-3aNLqaoK`. The device and host hashes above were checked after installation.

| Setting at 48 kHz | First soak | New build |
| --- | ---: | ---: |
| Maximum cancellable network queue | 6 blocks, 256 ms | 12 blocks, 512 ms |
| Startup threshold, or earlier end marker | 3 blocks, 128 ms of content | 4 blocks, 171 ms of content |
| ALSA ring | 4 × 1,024 frames, 85 ms | 4 × 2,048 frames, 171 ms |
| Frames per hardware write request | 1,024 | 1,024 |

The [host](../src/Assister/Satellites/OfficePlayback.cs) accepts the queue capacity in the first ready receipt only. Earlier devices receive six credits. The host caps the window at 12 and replenishes it as the mixer takes packets. A short reply can start as soon as its end marker arrives. A stop invalidates queued audio. Already submitted hardware samples can continue playing. The driver reported the expected 8,192-frame buffer via its static hardware parameters. Played positions conservatively exclude the full hardware ring and one block in the writer until the final drain.

Terminal receipts include the peak queue depth and the smallest number of blocks available just before a streaming mixer read. The low value excludes priming and final drain. Zero means the queue ran dry. A value of −1 means no eligible read. These measurements require no live ALSA status reads.

The device tests cover a simulated 384 ms delivery pause after filling the queue, cancellation after refilling, counted gaps on a longer stall, short packets, sample positions and reply fencing. The host socket tests exercise old and new windows, repeated ready messages and cancellation. The Release solution passed 826 unit/component and 111 integration tests. The two default device suites, eight Office-tagged suites and four race-enabled suites passed.

#### Interruption checks

Zira exercised 12 conversations on the new pair. The correction needed a second wake. All 14 finished or cancelled replies reached a peak of 12 blocks and reported zero gaps. The lowest observed depth before a streaming read was six. Both baseline forecasts played through. “Mm-hmm” restored the forecast after about 1,038 ms. “Actually, tomorrow” selected tomorrow. The paused tea timer request prompted clarification and the kitchen fan request was ignored. Neither selected an incorrect target.

All six standalone stops closed silently. The USB microphone estimates from the stop decision to quiet were **308, 345, 316, 85, 1,743 and 302 ms** using the same six consecutive quiet bins and a PC clock correction of 287 ms. Median 312 ms. Only one met the 250 ms target. The 1,743 ms trial started with a room level of −37.4 dBFS, louder than the −42 dBFS threshold. It is included. The earlier [smaller-buffer trials](#paused-commands-and-smaller-playback-buffer) had a median of 201 ms in six attempts. Ambient noise, network timing and recognition paths varied between runs.

#### Repeat one-hour soak

From 02:32:31 to 03:32:31 UTC on 23 December the computer repeated the same one-attempt, two-minute schedule. No serial measurements ran during the hour. The kernel ring retained events from before startup through the end of the run.

| Observation | [First hour](office-duplex-soak.csv) | [New hour](office-duplex-reserve.csv) |
| --- | ---: | ---: |
| Scheduled requests answered | 29/30 | 30/30 |
| Software gaps | 1 | 0 |
| Kernel underflows / playback restarts | 1 / 1 | 0 / 0 |
| Reply windows with six or more quiet bins | 5 | 1 |
| Successful pings | 3,499/3,499 | 3,473/3,473 |
| Ping p95 | 44.1 ms | 63.6 ms |
| Unexpected reconnections | 0 | 0 |

Every new forecast reached 12 queued packets. The lowest streaming depth across all 30 was five packets (about 213 ms of content before that mixer read). There were 1,800 telemetry windows and no reported drops, errors or missing probes. The verifier rejected two additional candidates outside the scheduled wakes. Exactly 30 sessions opened and closed. The Echo process, controller process and both sockets stayed the same. The USB mic measured −29.1 to −27.3 dBFS in the reply windows. Trial 27 had a six-bin quiet interval ending at 7.21 seconds, near the usual speech pause. No corresponding queue or driver event appeared.

Keep this development pair on Office for further reliability testing. One clean hour cannot establish a long-term failure rate or separate the effects of both buffer changes. The larger driver ring still leaves too much audio beyond the reach of cancellation for the stop target. Measure a shorter hardware tail independently while retaining the larger cancellable queue before expanding beyond Office.

#### Isolating the hardware buffer

**23 December UTC, local builds only.** The Office service and slot B were left running unchanged. A read-only check at 04:00 UTC confirmed both host hashes above, the Office socket pair and a fresh wake window with zero drops and errors. The firmware on the device was not rehashed.

The two ARM builds use the same 12-block queue, four-block start, 2,048-frame mixer, 1,024-frame writes and four ALSA periods. The optional `shorttail` tag changes the requested period size only when paired with `assisteroffice`. The regular Office build retains the larger ring. Both report configured ring frames with terminal queue statistics. Verify the actual buffer using static hardware parameters before measuring.

| Local file under .codex-local | Build tags | Requested frames | SHA-256 |
| --- | --- | ---: | --- |
| office-compare-reserve | server,assisteroffice | 8,192 | 2c24caa916b999d3eb7edb83ee15973959d2c3914bd36a72588abe6e87e0ac0b |
| office-compare-shorttail | server,assisteroffice,shorttail | 4,096 | 0a617ac95fd0df0bc03e72ed3bd0fd7e572ecb32a235e1bf9d4709b200bbe7e6 |

The Linux x64 host published to `.codex-local/office-compare-host`. The Release solution passed 831 unit and component tests and 111 integration tests. Eight Go package suites passed on each Office configuration. Four suites also passed with the race detector on the smaller ring. The default speaker and duplex tests passed. The cancellation test checks the played position after a simulated 384 ms delivery stall and refill.

**Replaying earlier measurements.** The [C# report](../tools/Assister.EchoProbe/OfficeStopReport.cs) reproduced all [12 earlier estimates](office-stop-replay.csv) from saved level traces and journal timestamps. December22 refers to the [paused command trials](#combined-trials-22352241-utc) and December23 to the [reserve trials](#interruption-checks). These builds predate ring reporting, so that column is blank. The network reserve also changed between them.

| Prior group | Decision to host close | Decision to quiet, median | Within 250 ms | Room above threshold |
| --- | ---: | ---: | ---: | ---: |
| December22 | 23–44 ms | 201 ms | 5/6 | 1/6 |
| December23 | 32–74 ms | 312 ms | 1/6 | 2/6 |

Capture verbose output from the [PC trial script](../tools/Assister.EchoProbe/Invoke-OfficeConversation.ps1) with the USB meter enabled and PowerShell stream 4 redirected to stream 1. Save matching `journalctl -u assister-office -o short-unix` lines containing `intent=Stop `. Measure controller time minus PC time for each group. The historical offsets below are specific to those runs.

```powershell
dotnet build tools/Assister.EchoProbe -c Release
$probe = 'tools/Assister.EchoProbe/bin/Release/net10.0/Assister.EchoProbe.dll'
dotnet $probe stop-report 293 .codex-local/stop-decisions.log .codex-local/pause1.log .codex-local/pause2.log .codex-local/pause3.log
dotnet $probe stop-report 287 .codex-local/stop-decisions.log .codex-local/reserve-check.log
```

The report keeps standalone stop attempts, including failures. It joins by session and measures from the logged decision to the first of six consecutive 50 ms bins at or below −42 dBFS. It rejects ambiguous timestamps, gaps in the measurement and silence without nearby audible evidence. A high room level is flagged and retained. Prompt time includes PC speech startup. Acoustic estimates include USB buffering and can pick up pauses or background noise.

**Next room test.** Alternate builds under the same controller, volume, room placement and PC timing. Repeat standalone stops, uninterrupted forecasts and paused named commands. Compare kernel underflows, playback restarts, queue gaps and acoustic timing together. Repeat the one-hour soak before adopting a smaller ring. Preserve the current development pair and both recovery images.

## Starting state and recovery

Both source trees already had local changes. Assister started at b4b662aefe61e9efb9baa491b1879326f82e95fc with the native wake host, verifier, preference migration, tests and plans in progress. The sibling echomuse-assister worktree on codex/assister-native-office started at e37a354858dbcefd576e61a1fe5936aab4fbbea5 with local controller, discovery, listen gate, server, probe tests and replay changes. GoTinyAlsa was 87dafa7032286031c63aa7ec95779b032d31f2b8. The local pre-change file inventory and hashes are in .codex-local/duplex-before.txt and .codex-local/duplex-start-hashes.txt. These base revisions alone do not reproduce the builds.

Verified the USB serial against the dedicated service's hardware ID, independent console at 115200 baud, running process, supervisor, boot link, saved service binaries and both [Office slot hashes](native-echo-office.md). All temporary firmware ran outside the slots with a bounded supervisor handoff. Automation used a runtime-only override of the dedicated service with a timed revert. No second controller, discovery changes, real device actions or wake threshold changes. Local threshold 0.85, one frame, Hybrid 0.10/0.99 and LAN Tiny.en stayed in use. Household feedback history was excluded. All hashes below are SHA-256.

| Artifact | Hash |
| --- | --- |
| Original Assister.EchoProbe.dll | 7b6e54de512855b18de164c889c9495c97fa6ba4e6911a0d7896608fc7e79ecc |
| Original Assister.dll | 522297fe67507cbc6df4cf27c707cbf6f1387bdae37ab1e2ab7141b371cfdc3d |
| Scripted tagged ARM test | a890b1bbf129ebfaf85c5676bbad07f8c36464eaf57524d28da46bc494dc67ac |
| Live conversation ARM test | 0a579621cd93b56e2b5d58dc8ff277f032940f84612aa5c583b6f920f9195f24 |

## Scripted playback

Zira spoke the wake, request and timed correction from the PC. The forecast was Microsoft David Desktop saying “Today's forecast is mostly sunny with light winds this afternoon.” Convert the synthesized WAV with FFmpeg using atempo=1.2,volume=-16dB and mono PCM16LE at 16 kHz. The level is relative to the fixture. Speaker and system settings were left alone. Echo-only means the wake and initial question still played, with no correction. This was one fixed placement. No raw microphone recordings were saved.

* One cold verification took 1558 ms and correctly missed the 1500 ms grant cutoff. It produced no playback and is excluded from the 11 granted trials.
* Slot B v3 reported 87 periods and zero underruns on each of six replies. The initial two -4 dB correction trials missed “actually”, one also missed “tomorrow”. At -16 dB, both words appeared in 3/3 v3 trials, including the paused case, and 1/1 tagged trial. Word presence comes from ASR on the overlap window. It cannot establish phonetic completeness.
* The USB console reported hardware ch8 echo reference lock. In the v3 echo-only run the room reference matched the first six 500 ms sections at an inferred start 3429–3430 ms into that recording. The room microphone has its own clock. Frame counts bracket first send and drain receipt, including the initial buffer and any report delay. Tagged counts include both replies and their gap.
* Five tagged cancellations, measured on the server from initiating cancellation to receiving a matching receipt, took 10, 12, 14, 16 and 17 ms. Median 14 ms, nearest-rank p95 17 ms. Each replacement played 72,000 samples with zero reported gaps after an injected obsolete stop. Two echo-only room traces fell to approximately 18–29 RMS counts between 1.5 and 2 seconds from the estimated forecast origin before the replacement. No shared timestamp tied the cancel to the acoustic signal. The 250 ms audible cutoff target remains unverified.

## Live conversation trials

All spoken replies in this part came from the simulator and LAN Piper. This path used the confirmed Office socket pair and the same C# session used in the in-memory tests. It did not have access to Assister's production request handlers, alarms or Home Assistant. No session audio went to RunAudioStore.

| UTC | Exercise | Result |
| --- | --- | --- |
| 09:24 | Initial 15 s pilot | The correction selected tomorrow. Three further simulator requests arose from playback. The hard limit stopped capture, the answer finished, one renewal question played and the silent confirmation window closed. |
| 09:25 | Partial transcript echo filter | The forecast finished with one gap, the correction came late, then another spurious request occurred. This is a failed trial. |
| 09:26 | Reduced fixture gain for synthesized replies and higher speech threshold during output | The forecast request at 2109 ms was followed by a correction at 5952 ms and a complete tomorrow reply with zero reported gaps. The host closed at 15000 ms with 196 frames and two requests. The timing and level changed together. |
| 09:27 | 5 s hard limit | One trial closed after a single prompt without a renewal. In the timed affirmative trial the forecast finished at about 8.25 s, the prompt finished at about 10 s and “Yes, please” produced a new session. The new grant closed after its 5 s with 62 frames, 18.471 s after initial activation. Total requests remained one. |
| 09:28–09:33 | 300 s counter only | One verified wake. After verification only session and sequence were checked, with no utterance recognition. 3759 consecutive frames including wake lead and verification backlog, 0 requests, host close at 300006 ms. The host rejected frames at the cutoff independently of scheduling the close. The device recorded controller closure. Device-only expiry with no frames is covered in Go tests. |
| 09:33 | Calendar, “What time is it?”, “Continue”, “Stop” | The calendar was interrupted. Reply 18 played 91,394 samples and reply 19 resumed with 161,055. Both reported zero gaps. The session closed after 19.046 s with exactly two simulator calls. The in-memory test verifies the exact remaining text using known offsets. The room trial verifies the resume decision and device totals. |
| 09:34 | Forecast, delayed “Stop”, “Please stop” | No spontaneous turn during the forecast. The first stop was recognized as a generic request and produced the simulator's fallback. “Please stop” ended the interaction. The final host patch ignores unsupported topics without speaking. It does not recover a mistranscribed stop. |

The last two room trials used the bounded synthesis prefetch. The last room-tested Assister.dll was 2c1e49272abd20e236a8017d1213b9d4e21ca660e3db7701dc47bf5ca89e8304. Subsequent changes to restrict recognition, require playback evidence at expiry, and tighten the device's stale-start handling were tested locally. Both firmware builds used the local pinned compiler image, server and assisteroffice tags, and a fresh BuildUnix.

## Local verification

The final solution run passed 722 unit and component tests and 108 integration tests. All 20 browser tests passed. Go tests passed normally and with race detection for duplex, listen, client, bindings/speaker, aec, echoref, beamformer and outchain. The Linux x64 self-contained probe published successfully. The ARM cross-build succeeded with the existing TinyALSA read and write deprecation warnings. Both worktrees passed git diff --check.

The [conversation tests](../tests/Assister.Tests/LiveVoiceTests.cs) cover ordered playback progress, a blocked provider on simultaneous endpoints, multi-turn replay, staged and uncertain simulated actions, split deltas, deadlines and single-use confirmation. The [socket tests](../tests/Assister.IntegrationTests/NativeEchoProbeTests.cs) cover the wire formats, stale status, a stalled receiver, cancellation, wrong sessions, gaps, mute and loss of the data link.

## Synthetic interruption replay

The C# pilot compares each 80 ms microphone frame with one second of outgoing audio after packet attenuation. The earlier replay below used the first version with one early reflection. The reference comes from sent packets. The device's actual speaker output, room response and on-device echo cancellation can differ. The session log counts matched frames without saving audio. The transcript check also remembers which reply overlapped the start of speech.

Run the [replay](../tools/Assister.EchoProbe/DuplexReplay.cs) on a trusted LAN with Piper on 10200, Tiny.en on 10301 and the second recognizer on 10300. It uses synthetic speech only and has no device connection. Use a Release build for timings.

```powershell
dotnet build tools/Assister.EchoProbe -c Release
dotnet tools/Assister.EchoProbe/bin/Release/net10.0/Assister.EchoProbe.dll duplex-replay $env:NativeEcho__VerifierHost > replay.csv
```

Two Piper voices interrupt the same forecast at 1.28 seconds. Mix in a delayed copy of the forecast (5,149 samples at 16 kHz), a 12% reflection 181 samples later and seeded noise. Compare echo gains of 0.35 and 0.85 with filtering off and on, using the same samples in each pair. The zero-gain control contains speech and noise only. The speech detector uses a floor of 180 and the playback threshold throughout. Each row measures the detector and intent rules before the session's transcript echo check. An echo-only pass requires no duck and no transcription. Other rows require one utterance and the expected intent, including the topic for a correction and the device kind for a named stop. Unknown words count as ignored for acknowledgments and negative controls. This measures the decision, not verbatim transcription or device behavior.

The optional second pass is disabled by default. Set `NativeEcho__VerifyStop=true` in conversation mode to use the configured verifier host and port for an unsupported single word or an unresolved “stop the …” follow-up. It reuses the complete utterance, with a two-second timeout bounded by remaining listening time. A single word needs an exact “stop” on retry. A multiword command can only become a named stop. Timeout and failure preserve the primary decision. Initial requests and renewals bypass the retry. The replay always measures both decisions.

### Replay results on 22 December

The [144 synthetic trials](office-duplex-replay.csv) used one generated forecast and two voices. Each mixed pair used identical inputs. These are development examples, with repeated material used to tune the detector. They cannot establish room accuracy or the rate of false cancellations.

| Condition | Tiny.en alone | With optional stop check |
| --- | ---: | ---: |
| Speech and noise control | 26/28 | 27/28 |
| Echo mixed in, detector without a reference | 0/58 | 0/58 |
| Echo mixed in, detector with a reference | 54/58 | 57/58 |

Without a reference, forecast words dominated recognition. The table scores the intended interruption before the later transcript guard could suppress a spurious turn. With a reference, neither echo-only trial reached ASR or lowered the volume. All four overlapping standalone stops, all four corrections and all four “stop talking” cases were recognized on the first pass. The extra pass recovered a clean “Stop” heard as “so”, two fan commands and one tea timer command. The same tea timer phrase still failed once in the control and once with the louder echo. Both recognizers missed “timer”. Neither miss became a global stop. An earlier run produced “stop stop” for a single stop. The pilot now accepts that exact repetition.

The largest per-trial p95 was 6.151 ms for an 80 ms frame on this PC. Across the 28 controls and 58 filtered rows, 34 optional checks added a median 925 ms and nearest-rank p95 2,004 ms, including two timeouts on “So”. Keep the retry off for the first supervised comparison. Check the duration of reduced volume on ignored speech before enabling it routinely.

The Release solution run passed 742 unit and component tests and 108 integration tests. A disconnect test exposed a race reading a disposed token source in the legacy audio store. The callback now captures the token before registration. The test passed five additional runs. The Linux x64 self-contained probe published locally. No new device build or room trial was run for this change.

## Operating the isolated probe

Keep the [existing authentication and recovery procedure](native-echo-office.md). Choose exactly one diagnostic mode in the standalone Assister.EchoProbe process. The original feedback mode needs no changes. The service must have a single Office owner and a verified wake before any private grant. Keep the installed feedback and recovery builds available.

* **Scripted**. Set NativeEcho__DuplexFixture to an absolute server path to the prepared mono 16 kHz signed little-endian PCM file of up to four seconds. Slot B v3 uses the original 0x02 and 0x03 voice frames. The negotiated tagged firmware adds a forced cut and replacement. Keep the initial fixture over 2 seconds so there is still speech to cut. Run the [PC trial](../tools/Assister.EchoProbe/Invoke-DuplexTrial.ps1) with -Fixture pointing to the identical local file. Use -Continuous for no wake pause and -EchoOnly for no correction. Passing -Microphone with a DirectShow name enables a volatile 10 s reference and prints correlation and level summaries. Weak or inconsistent matches do not establish audibility.
* **Simulated conversation**. Remove the fixture setting and set NativeEcho__ConversationPilot=true, NativeEcho__SessionSeconds between 1 and 300, and optionally NativeEcho__PiperHost and NativeEcho__PiperPort. The defaults are the verifier host and 10200. This requires the tagged firmware. Forecast, calendar, time and limited simulated lights are supported. A named stop is distinct from a global stop. This simulator cannot control a real timer or device.
* **Counter only**. Add NativeEcho__DeadlineOnly=true to the simulated conversation settings with VerifyStop disabled. After verified activation this counts ordered frames until expiry, mute or link failure. Remove the counter setting after the run to resume the development conversation.

The tagged pair negotiates assister_duplex_v1 plus output_chain. Authenticated data identification echoes the unique control epoch. Each reply_start has session, reply and rate 48000. Wait for ready before sending. Audio 0x08 and end 0x09 carry four big-endian uint32 fields (session, reply, sequence, mono sample offset) followed by a big-endian uint16 byte count and PCM16LE payload. Full packets contain 2048 samples. End has zero payload. The first ready report grants up to 12 credits, with six for earlier devices that omit capacity. Office starts after four blocks or an earlier end. Cancellation, temporary voice attenuation and progress all name the reply. The speaker excludes the configured ring and one mixer block until a normal drain. Silent or missing acknowledgments fail closed. Legacy playback statistics cannot start a live follow-up.

## Earlier recovery rehearsal and remaining acceptance work

The original slot B process, both host hashes, authenticated control and data, local listening, unmuted report and two-second telemetry were verified again. An isolated history check after the first rollback verified a wake and 38 frames. The feedback classifier labelled “Cancel” as speech. The normal service was restored without the temporary history override. Both boot slot hashes stayed unchanged. The shared inventory reported Kitchen and MBedroom online with connection times from before the trials. Office appeared offline on the legacy provider while its dedicated controller was online.

Physical button mute, visible ring behavior, different room positions, competing voices, the scripted Wi-Fi delay matrix and repeated acoustic latency comparisons remain open. No claim of 95% interruption recall or 1% false-cancel rate is supported. Repeat the full labeled matrix after correcting echo and stop recognition. Keep normal devices on TurnBased. The activation router checks local opt-in and capabilities, but this isolated adapter does not register as a production satellite. Live context stays in the pilot, separate from the production coordinator’s 30-second timeout. Resumption uses already generated phrases only. Tool-free completion of a truncated model answer and production action reconciliation still need integration before enabling real actions.
