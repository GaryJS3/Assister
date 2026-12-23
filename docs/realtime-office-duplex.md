# Full duplex RealTime Voice on the Office Echo

**Current deployment** — [Office runs the live assistant](office-assistant.md). The simulation instructions below apply to the development bench. Switch back to that configuration before replaying action tests.

On the Office Echo, someone should be able to interrupt Jarvis mid-answer, correct a request, ask a side question and then say “continue.” Start with one Office pilot and a shared C# conversation engine that future clients can use.

[Office Echo implementation stages and acceptance tests](realtime-office-duplex-stages.md)

[22 December bench results, open issues and recovery checks](office-duplex-results.md)

## In scope

- Stream microphone audio to Assister during an authorized session, even through pauses and playback. Reduce echo on the device.
- Speak short sentences whole. For longer sentences, start at a natural phrase break while Assister generates the remainder.
- Lower the reply volume when the person speaks. Use the complete phrase to distinguish acknowledgments, corrections and cancellation.
- Track playback by phrase. Support “continue” and “where were we?” after an interruption without repeating an action.
- Adjust follow-up time to the conversation. Enforce a five-minute limit and start a fresh timer only after explicit confirmation at renewal.
- Use this computer’s speakers for repeatable tests during implementation.
- Allow future Android and Windows clients to connect through WebSockets or other APIs. Their apps are outside the Office pilot.

## Proposed implementation order

Prove the physical audio path and a scripted stop before adding speech recognition to the interruption decision. This separates a speaker that keeps playing queued audio from a late decision by Assister.

| Stage | Evidence needed to move on |
| --- | --- |
| 1. Simultaneous audio | The Echo captures “Actually, tomorrow” from the first word while playing a scripted answer. |
| 2. Playback cancellation | A forced stop clears one reply. Late audio or a delayed stop cannot affect the next one. |
| 3. Shared C# engine | Office and a simulated client run the same session rules. Mute, disconnect and expiry close microphone access. |
| 4. Phrase streaming | The first phrase is audible before the full answer is ready. No repeated words or gaps appear between phrases. |
| 5. Intelligent interruption | “Mm-hmm,” “stop talking,” “cancel that,” “stop” and corrections produce distinct outcomes. |
| 6. Resume and renewal | A side question preserves the interrupted phrase. A clear yes grants five more minutes exactly once. |
| 7. Office acceptance | Measure behavior in the room, check other rooms and prove the previous Office setup can be restored. |

Use simulated home actions throughout these tests. Keep the existing TurnBased pipeline available, leave Kitchen and MBedroom unchanged and preserve Office’s recovery image.

## Intelligent interruption

Lower only Jarvis’s voice as soon as the Echo detects likely speech. Keep the beginning of the interruption. A brief acknowledgment lets the reply continue. A genuine interruption clears the old audio, including any waiting to play.

| Sound during a reply | Expected behavior |
| --- | --- |
| “Actually, tomorrow.” | Stop the forecast for today, discard any queued audio and answer for tomorrow. Keep the first word of the correction. |
| “Stop.” | Cut off the reply promptly and stay silent. |
| “Mm-hmm.” | Continue the answer and restore the original volume. |
| A cough or typing | Keep speaking. Do not treat the sound as a new request. |
| Jarvis’s own voice | Keep speaking at normal volume without triggering a new turn. |

### What the words mean

**“Stop” ends the interaction.** Once the whole command is clear, silence the reply, discard queued audio, cancel unfinished work and close the microphone stream. Return to wake detection without a spoken acknowledgment. Commands already sent still need their outcomes checked. “Stop the timer” remains a separate request.

| What the person says | What Jarvis should do |
| --- | --- |
| “Stop talking.” | Silence this reply and discard the rest of its audio. Let the underlying request finish without speaking again about it. |
| “Cancel that.” | Silence the reply and cancel work that is still within Assister’s control. Preserve completed actions and check the outcome of commands already sent. |
| “Actually, the office instead.” | Stop the reply and use the correction in place of the earlier request where possible. Keep listening so the person can finish. |

## Microphone access and follow-ups

After a verified wake, keep microphone input open through pauses and playback. Outside an authorized window, the Echo returns to local wake detection with the existing verification step.

**Start the follow-up timer when the last word plays.** Keep the listening indicator visible while the microphone stream is open. The times below are proposed starting values.

| Last exchange | Proposed listening time after playback |
| --- | ---: |
| Simple command | 3 seconds |
| Standalone question | 15 seconds |
| Jarvis asks for clarification | 15 seconds |
| Ongoing conversation | 30 seconds |

A new request can earn another follow-up window. “Mm-hmm,” incidental sounds and Jarvis’s voice cannot extend listening.

**The configurable five-minute limit runs from activation.** If a reply ends at 4 minutes 55 seconds, only 5 seconds of follow-up time remain.

### When time runs out during an answer

**Finish the answer and ask once, “Would you like to continue?”** A clear affirmative starts a new five-minute timer from confirmation. Keep the same conversation, playback position and inactivity rules. Repeat this policy at the next deadline. A normal timeout or “Stop” ends the interaction without a prompt.

| Reply to the question | Result |
| --- | --- |
| “Yes,” “continue,” “keep going,” “please,” or “yes, please” | Continue the same conversation. |
| “No,” “no, please,” “please stop,” or “don’t continue” | End the interaction silently. |
| Silence, unclear speech, an echo of the prompt or unrelated words | Do not reopen the conversation. Return to wake detection. |

**Proposed confirmation window.** End ordinary microphone streaming at the deadline. After the question finishes, show the ring and listen for five seconds for a reply to this question alone. Exclude earlier audio and late or repeated answers. A yes can renew listening once. It cannot approve a device action. Mute, a lost connection or a failed prompt closes the window.

## Current capabilities and limits

Office stays on the [development installation](office-duplex-results.md#office-development-installation) between trials. It runs the isolated conversation simulator with an 18-second limit after verified activation. The previous feedback installation remains available for recovery. Kitchen and MBedroom remain on their usual controller.

The [first hour](office-duplex-results.md#one-hour-soak-and-link-recovery) exposed one playback queue gap and a separate driver restart. After increasing the cancellable queue and hardware buffer, the [repeat hour](office-duplex-results.md#repeat-one-hour-soak) completed all 30 forecasts without either event. [Stop timing](office-duplex-results.md#interruption-checks) worsened to a median 312 ms. The earlier build recovered from three [controller-path interruptions](office-duplex-results.md#network-interruption-tests). The [two-core minimum](office-duplex-results.md#controlled-scheduling-and-availability) remains in place. Actual Wi-Fi reassociation and power-cycle recovery remain untested.

The [22 December Office trials](office-duplex-results.md) demonstrated simultaneous audio, tagged cancellation, correction, a side question with resume, short renewal and a separate five-minute frame count. The [smaller buffer trials](office-duplex-results.md#paused-commands-and-smaller-playback-buffer) measured a median 201 ms from stop recognition to quiet across six stops. The [exact target trials](office-duplex-results.md#hardware-underflows-and-exact-targets) exercised ten simulated names. Eight matched on the first attempt. The office fan and pasta timer remained difficult. The kernel can restart playback during a forecast even when software reports zero gaps. [Stage 5](realtime-office-duplex-stages.md#5-decide-what-an-interruption-means) remains open.

Assister’s client API already supports WebSocket events, speech segments and playback reports. It still accepts buffered microphone recordings. Future apps will need live audio support.

See [`docs/native-echo-office.md`](native-echo-office.md) and [`docs/rich-client-protocol.md`](rich-client-protocol.md) in Assister, and `device/internal/listen/listen.go` and `device/internal/bindings/speaker/stream.go` in the EchoMuse fork.

## Proposed technical design

### One C# conversation engine, with an adapter for each endpoint

| Component | Responsibility |
| --- | --- |
| Assister RealTime session | Track the conversation, interpret interruptions, stream replies, cancel obsolete work and time follow-ups. |
| Shared voice interface | Exchange authorized microphone audio, reply audio, playback controls and reports. Identify the session and reply on every control and report. |
| Office Echo adapter | Handle the two native sockets, audio format, echo control, speaker queue, mute, ring and microphone deadline. |
| Future client adapters | Map WebSocket or API messages to the same interface. Use the client’s own permissions, audio system and activation method. |

For example, the Echo lowers reply 17 as the person speaks. Assister can restore it for “mm-hmm” or cancel it for “actually, tomorrow.” A delayed stop for 17 cannot silence reply 18. Only the matching normal finish starts the follow-up timer.

### Streaming the reply

For “Tomorrow will be mostly sunny, with showers after six,” start at “Tomorrow will be mostly sunny.” Keep names, times, quantities and phrases whose meaning is still uncertain together.

Speak only approved text. Wait for the result of a device action before confirming success. Keep one reply ID and one end marker across phrases.

An earlier deployed test with four sentences reduced median time to the first audio bytes from 675 ms to 136 ms. That measured synthesis and HTTP transfer. Measure audible starts on Office separately. See [`docs/voice-s2-satellite-streaming.md`](voice-s2-satellite-streaming.md).

Legacy playback buffers about 1.02 seconds of audio or waits for the end of a short reply. The current tagged pilot starts at four blocks (about 171 ms) or an earlier end marker, with 12 credits. Measure stutters under Wi-Fi delays.

### Resuming an interrupted answer

Assister can save a complete answer before the Echo finishes speaking. Keep generated text separate from the phrases the device reports playing.

**Resume on request.** Track the first unfinished phrase while answering a side question. Start that phrase again under a new reply ID. Preserve the original action result and never reissue the command.

| Part of a calendar reply | Evidence when the user interrupts |
| --- | --- |
| “Your first meeting is at nine.” | The device reports that the phrase finished playing. |
| “At eleven, you have…” | Playback stopped partway through. |
| “Lunch is at noon.” | Assister generated this text. The device never played it. |

In this example, “continue” starts with the eleven o’clock item. If the exact position is uncertain, repeat the first uncertain phrase to avoid skipping content.

### How to apply an interruption

Assister’s current [`Voice/StopCommands.cs`](../src/Assister/Voice/StopCommands.cs) treats several stop phrases alike. Give the conversation, request and spoken reply separate cancellation controls. Interpret the whole phrase so “stop the kitchen fan” still reaches device controls.

Hold unsent device changes while checking a correction. On cancellation, stop the old speech synthesis, clear the matching queue and discard late audio.

| When the user says “Actually, the office instead” | Proposed behavior |
| --- | --- |
| The kitchen command is still pending | Drop the original request. Act only on a clear, authorized correction. |
| Assister has sent the command and awaits confirmation | Stop the old reply. Check what happened before taking a conflicting action. Do not repeat the command. |
| The kitchen lights are already on | Keep that result in the conversation. Clarify whether the user also wants the kitchen lights changed. |

Assister checks action outcomes, but its receipts do not establish which lights were on beforehand. Avoid automatic reversal.

## Proposed Office tests

Play timed speech through this PC’s speakers while Office answers. Include the Echo alone, speech over playback, unrelated voices, acknowledgments and “stop … the tea timer” with a pause.

Interrupt the calendar example, ask a side question and resume. Inject a delayed stop from the original reply. Check that every remaining item plays once and no action repeats.

Use a short test deadline for renewals, negatives and stale replies. Test the actual five-minute clock separately.

### What to measure

With permission, use a synchronized reference microphone to verify what happens in the room. Otherwise report device timings and mark acoustic results unverified. Exclude raw microphone audio from routine diagnostics.

Report counts, medians and the 95th percentile. These targets build on [`docs/realtime-pipeline.md`](realtime-pipeline.md) and still need validation.

| Measurement | Proposed initial target |
| --- | --- |
| Confirmed cancellation to audible silence | Within 250 ms in 95% of trials. Aim for under 200 ms. |
| Intentional interruptions in a quiet room | Detect at least 95%. |
| Echo playing alone | False cancellations in at most 1% of replies. |
| User finishes speaking to first useful audible answer | Aim for medians of 1.5 seconds for direct commands and 2.5 seconds for simple model answers. |
| Invalid renewal, stale playback after cancellation or repeated device action | Zero occurrences. |

Measure the delay from the person’s first syllable to the volume dip and to silence separately. The current microphone collects 160 ms batches. The installed Office hardware ring holds about 171 ms of output. The [local comparison build](office-duplex-results.md#isolating-the-hardware-buffer) requests about 85 ms.

Begin with a short scripted trial. For a reliability estimate, expand to 100 labeled trials per key condition and at least 300 replies with the Echo alone. Repeat with different speakers, volumes and room positions.
