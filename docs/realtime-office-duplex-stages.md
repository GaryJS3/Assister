# Office Echo implementation stages and acceptance tests

**Current deployment** — [Office runs the live assistant](office-assistant.md). Restore the simulator before running these staged tests.

The first demonstration is a short spoken reply on the Office Echo while this PC plays “Actually, tomorrow.” The Echo must capture the correction from its first word. A timed stop should silence that reply and leave the next one intact.

This is the proposed order for [Full duplex RealTime Voice on the Office Echo](realtime-office-duplex.md). Stages 1 and 2 test the physical audio path. Stages 3 through 6 add conversation features. Stage 7 checks Office and the recovery path. Use simulated home actions throughout the pilot.

## Progress on 23 December UTC

The [bench report](office-duplex-results.md) distinguishes room observations from local tests. The steps below describe the acceptance criteria and the baseline at the start of the work.

| Stage | Evidence so far | Still to verify |
| --- | --- | --- |
| 1–2 | Overlapping speech captured. Five tagged stops with a clean replacement. | Physical mute, speaker angles and measured acoustic cutoff. |
| 3–4 | Shared C# session, five-minute counter, bounded phrase prefetch and device sample reports. | Audible first phrase versus full sentence, gaps under network and provider delays. |
| 5 | [Repeat soak](office-duplex-results.md#repeat-one-hour-soak) completed 30 forecasts without a queue gap or playback restart. [Six stops](office-duplex-results.md#interruption-checks) reached quiet in a median 312 ms. | Run the [controlled buffer comparison](office-duplex-results.md#isolating-the-hardware-buffer). Recheck the 250 ms target and paused commands with more speakers. |
| 6 | Calendar resume and short renewal exercised on Office. | Complete a truncated answer without tools and repeat renewal at the real deadline. |
| 7 | [One-hour soak and link recovery](office-duplex-results.md#one-hour-soak-and-link-recovery) kept both links up throughout the hour. Office recovered from three deliberate controller-path interruptions and answered new requests. | Check actual Wi-Fi reassociation, power-cycle recovery, room conditions, physical indicators and production ownership. |

## 1. Prove simultaneous listening and playback

**Prepare the Office test.** Record both source revisions and the local edits in Assister and the EchoMuse fork. Verify the current Office slot B build, its matching C# service, the untouched slot A recovery image and independent console access. Preserve the existing configuration and wake thresholds. Keep Kitchen and MBedroom on their current controller.

**Exercise the sockets without hardware first.** Extend [`NativeEchoProbeTests.cs`](../tests/Assister.IntegrationTests/NativeEchoProbeTests.cs) with a simulated endpoint that sends numbered microphone frames while receiving audio. Check wrong session IDs, duplicate frames, disconnects, a stalled reader and capture expiry. Keep one reader and a bounded writer on each authenticated connection. Audio generation must never block microphone collection.

**Run the short physical test.** Add a test mode in [`Assister.EchoProbe`](../tools/Assister.EchoProbe/Program.cs) and [`ConfirmedWakeLink.cs`](../src/Assister/Satellites/ConfirmedWakeLink.cs). Use the existing verified wake and eight-second microphone limit. Keep capture open through the pause after the request. Play a short, prepared reply before the deadline. Disable action handlers and exclude the test from normal wake statistics.

Use the PC’s speakers for the person’s voice. Try “Hey Jarvis, what’s the forecast?” with and without a pause. While the Echo speaks, play a timed correction. Repeat with the Echo alone. Check the actual echo reference, capture continuity, first syllable and volume at several positions in the room. Check whether a microphone beam locked to the first speaker hides an interruption from another angle.

**Pass when** the C# host receives ordered microphone audio before, during and after playback within the same authorized window. The test must capture the correction and close live input on mute, expiry or loss of either connection. Confirm that idle operation sends no continuous microphone stream. Retain the existing bounded wake verification exchange.

### Office audio formats

The current `/data` connection sends private microphone frames as `0x07` at 16 kHz, mono, signed 16-bit PCM in 80 ms packets. The microphone currently delivers pairs of packets in 160 ms batches. For the initial reply, send `0x02` voice audio as 2,048 mono samples at 48 kHz, or 4,096 bytes per full packet, followed by one `0x03` end marker.

Use the continuous resampling logic in [`Satellites/StreamingWave.cs`](../src/Assister/Satellites/StreamingWave.cs) without its WAV header. Negotiate `output_chain` if the Echo receives unprocessed samples so that the firmware applies its speaker protection once. Verify these details against the installed build before sound checks.

## 2. Make playback cancellation reliable

**Identify every reply.** Negotiate a versioned extension on the existing `/control` and `/data` sockets. Bind the sockets to one authenticated device and connection. Preserve legacy framing for other devices. In RealTime mode, reject untagged reply data. A conversation can span microphone sessions and each session can contain several replies.

Use the control socket for start, volume, cancel and status events. Give each reply a unique ID within the connection and session. Carry that ID, an increasing sequence number, a sample offset and the payload length with binary audio. Send one tagged end marker on completion. Control and audio can arrive in either order. Cancellation must take effect even if the end marker never arrives.

**Test the protocol with a scripted correction first.** Inject the speech and cancellation decisions below. The automatic detector comes in stage 5.

| Event | Required result |
| --- | --- |
| Assister opens reply 17. | The Echo accepts its format and acknowledges readiness before audio begins. |
| Audio for 17 arrives in order. | The Echo reports playback start and tracks its position. A phrase ending leaves the reply open. |
| The person speaks. | The Echo temporarily lowers only reply 17. An acknowledgment restores it. |
| Assister cancels 17. | Stop new writes, invalidate 17 on the Echo, discard its queue and reject later packets for 17. |
| The Echo reports that 17 stopped. | Include the reply ID, reason and a conservative played position if known. A normal finish is a separate event. |
| Reply 18 starts. | A late packet, stop or completion for 17 has no effect on 18. |

Test a stop before the first packet, during startup, mid-sentence and after the end marker while samples are still queued. A cancel that arrives before the corresponding start must also prevent that reply from starting later. On a missing acknowledgment, close the failed playback path and recover with fresh identifiers. Never assume silence from a successful socket write.

**Tune playback independently of music.** The current startup threshold is 24 periods, about 1.024 seconds of audio, or the end of the reply. Compare smaller voice thresholds with a bounded sender queue. A first trial could start after three periods, about 128 ms of audio, with six periods of available capacity. The sender must always be able to meet the receiver’s startup threshold. Check gaps under variable Wi-Fi and provider delays.

The 85 ms hardware buffer improved cancellation but still had underflows. The [current build](office-duplex-results.md#playback-reserve-and-driver-buffer) uses a 171 ms hardware ring and 12 cancellable voice blocks with a four-block start threshold. Check ALSA underflows, queue depth and microphone timing independently. Keep the temporary voice volume adjustment separate from music and the user’s volume setting. Clear it on every exit.

**Pass when** forced cancellation works in every test position, including a fully queued reply. Old audio never resumes, the next reply plays once and the room volume is unchanged. Link loss clears queued speech locally. Compare the device receipt with the measured end of the sound.

**Code to inspect.** The Echo paths are `device/internal/client/data.go`, `control.go`, `device/internal/bindings/speaker/pcm_speaker.go` and `stream.go`. The current untagged flush and playback totals cannot establish these guarantees.

## 3. Build the shared C# conversation engine

**Keep device rules in adapters.** Define an optional live voice interface alongside [`ISatelliteConnection`](../src/Assister/Satellites/SatelliteManager.cs). Use [`AudioChunk`](../src/Assister.Contracts/Speech.cs) and the existing speech providers. Exchange capabilities, capture deadlines, ordered microphone audio, reply audio, volume changes, cancellation and playback reports. Keep Echo frame types, the listening ring and native sockets inside the Office adapter.

Use an in-memory C# endpoint as the second implementation for tests. Future Android or Windows clients can map their own authenticated WebSocket or API to this interface. Their permissions and audio formats can differ. Leave the existing rich-client API, stored audio and event replay behavior intact.

**Separate the lifetimes.** A conversation holds context. A listening session grants temporary microphone access. A request can be revised before dispatch. Each attempt to speak has a fresh reply ID. Use one ordered event loop per endpoint and separate cancellation tokens for the session, request, synthesis and playback. Keep queues bounded and discard stale callbacks.

**Make longer tests possible.** Add an explicit, negotiated RealTime listening deadline in `device/internal/listen/listen.go` and the C# host. The confirmed path currently enforces eight seconds and the general gate also enforces 30 seconds. Keep both for legacy modes. Enforce the new duration on the device and server, at capture and again before sending or accepting frames. Test expiry even if audio stops arriving.

Keep a short audio buffer in memory to preserve the first syllable. Use one service scope per committed request. Abort incomplete commands on missing audio. Exclude the live stream from [`RunAudioStore`](../src/Assister/Diagnostics/RunAudioStore.cs) even when ordinary diagnostic recording is enabled. Log IDs, timings, queue depth and outcomes without saving raw audio.

**Pass when** a simulated endpoint and Office follow the same cancellation rules. Simultaneous test endpoints cannot cancel one another even when local reply numbers match. A blocked synthesis request cannot stall listening. Mute closes microphone access locally before network reporting. Reconnection starts a new connection and requires fresh activation.

## 4. Start speaking at natural phrase boundaries

Stream approved response text from [`IStreamingRequestCoordinator`](../src/Assister.Contracts/Requests.cs). Preserve the checks in [`Llm/ToolLoop.cs`](../src/Assister/Llm/ToolLoop.cs) for tool results and confirmed device state. Adapt [`Voice/SentenceBuffer.cs`](../src/Assister/Voice/SentenceBuffer.cs) for the RealTime path. Keep short sentences together. Allow an early break after a meaningful clause, with a bounded fallback for long text.

Try “Tomorrow will be mostly sunny, with showers after six.” Include decimals, names, times, abbreviations and phrases whose meaning changes after a negative. Ensure splits across model updates preserve the original text. Avoid reading partial tool instructions or announcing a successful action early.

Feed phrases to [`WyomingTextToSpeechProvider`](../src/Assister/Speech/Wyoming/WyomingTextToSpeechProvider.cs) as they become available. Use its streaming path when supported. If one phrase cannot be matched reliably to its audio, synthesize phrases individually and join the audio into the same reply. Record end positions in the resampled output. Never infer phrase completion from network packet counts.

**Pass when** the Office Echo audibly starts a long answer while more text or speech is still being generated. Compare the same sentences with early phrase breaks enabled and disabled. Listen for unnatural pauses, clipped syllables and repeated words. A provider stall or failure must not replay earlier audio.

## 5. Decide what an interruption means

**Use two decisions.** The Echo can respond quickly to likely human speech after echo cancellation. Compare the microphone signal with the actual playback reference and the room noise floor. Preserve the opening syllables and lower the voice channel temporarily. Assister then decides what to cancel from the complete utterance.

The current Wyoming client receives transcripts after the utterance ends. Keep microphone intake independent of each transcription. A brief pause after “stop” must allow “the tea timer” to follow. Use bounded early transcription only if it helps. Discard any early result when speech resumes.

**Apply the user’s intent.** Restore volume after “mm-hmm.” Silence only the reply for “stop talking.” Cancel unfinished work for “cancel that.” A standalone “stop” also closes listening and returns to wake detection silently. Handle named timers, fans and alerts separately. Do not let an unrelated alert consume a named command.

**Protect device actions.** Hold unsent changes while a possible correction is being classified. Resolve the final target and check authorization before dispatch. Record each action against its committed request before sending it. Check the outcome even if speech stops. If the result is uncertain, read back state or clarify. Never blindly repeat or reverse a command. Cover direct intent handlers as well as model tools.

Use a counting test double or the in-memory weather, calendar and light simulator in `RealTimeVoice/tools/VoiceTestTools`. Test “kitchen … actually, living room instead” before dispatch, while confirmation is pending and after completion. Inject late results, duplicate requests, a lost response and cancellation while saving history.

**Pass when** each interruption has the effect defined in the brief. No provisional command changes a device. A pre-dispatch correction results in one intended action. An already issued action stays accounted for even if its spoken confirmation is interrupted.

## 6. Resume replies and renew listening

**Resume from the first unfinished phrase.** Compare the phrase end positions from stage 4 with the Echo’s conservative estimate of rendered audio from stage 2. Mark uncertain progress explicitly. Keep unplayed text separate from conversation history. After a side question, “continue” starts a new reply at the earliest uncertain phrase. If more text is needed, continue from the existing results with action tools disabled.

Keep the most recent eligible interrupted answer tied to the device and conversation. A cancelled request must never be reissued. A reply replaced by a correction must not return on its own. Preserve conversation context across an approved renewal without restoring prior action permissions. Account for the current 30-second satellite context timeout in [`ConversationCoordinator.cs`](../src/Assister/Conversations/ConversationCoordinator.cs).

**Start normal follow-up time on actual playback completion.** Apply the context windows in the brief, clamped to the session deadline. Use independent timers on Office and Assister. A quiet audio packet, an acknowledgment or an old completion event cannot reset either timer.

**Handle the five-minute boundary.** Apply the configurable limit using the deadline support from stage 3. Reject a request cut off mid-utterance. If the limit is reached while the user is silent and no reply is playing, close the session without a prompt.

At the limit, end the normal microphone stream. If speech is still playing, finish it and ask once whether to continue. After the question has played, open a short, visibly indicated confirmation window without earlier audio. Accept a complete affirmative once and issue a fresh five-minute session with the same context. Never route that yes to a pending action or alert.

**Pass when** a side question and resume skip no material and repeat no action. Test “yes,” “please,” “keep going,” “no, please,” silence, the prompt’s own echo, a delayed yes and a lost connection. Verify one renewal per valid answer. Use a test clock for boundary cases, then exercise the actual five-minute timer on Office.

## 7. Validate Office and rehearse recovery

**Keep one owner.** The dedicated Office probe has no command handlers. Before switching to normal Assister services, verify that only one host owns the Office connection and that legacy activation cannot dispatch for Office. Check registration, wake ownership, per-device settings and rollback. Keep the same trusted connection or explicitly hand it off without overlapping owners.

[`VoiceActivationRouter.cs`](../src/Assister/Voice/VoiceActivationRouter.cs) checks [transport capabilities](../src/Assister/Voice/RealTimeTransportCapabilities.cs) and local opt-in. The isolated adapter does not register as a production satellite. Verify concurrent input and output, cancellation by ID, private listening and a valid deadline on the authenticated connection before admission. Keep the existing TurnBased default for the other rooms. A failed connection must never start a second pipeline for the same request.

**Run regression tests.** Use the C# unit and integration suites for native audio, forced TurnBased selection, streaming, endpoint timing, late events and independent devices. Run the Go listening, control, audio, echo and speaker tests and the existing browser playback tests. Check the same scenarios with simulated provider failures and a reconnect.

**Measure in the room.** Run the test matrix and timing targets in the [parent brief](realtime-office-duplex.md#proposed-office-tests) with the same voice material, room placement and volume. Include slow speech, competing voices, Wi-Fi delays, interruptions near expiry and replies with no user speech. Check firmware and server logs against the actual sound. Report any acoustic timing that could not be measured.

**Rehearse recovery.** First restore the saved Office slot B feedback build and its matching service. Verify both sockets, telemetry, microphone mute and a known wake. Keep the verified slot A path for full legacy recovery. Stopping the isolated service alone leaves slot B retrying its pinned controller. Verify unchanged behavior in Kitchen and MBedroom.

**Pass when** the Office behavior is reproducible and the recovery rehearsal succeeds. Compare measured timings to the targets in the brief. Record any miss and the condition that caused it. An unintended action, unauthorized microphone stream, false renewal, cross-device interruption or stale playback blocks rollout. The Office pilot leaves other rooms and native apps unchanged.
