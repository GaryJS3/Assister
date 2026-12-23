# Office RealTime assistant

Office runs real Assister requests. Say “Hey Jarvis”, pause briefly, then ask a question. After the answer, ask a follow-up without another wake. To interrupt with a new request, start with “Jarvis”. “Stop” ends the session. “Stop talking” silences playback but allows pending work to finish. Stopping does not undo an action already sent.

Try “What was the highest outdoor temperature yesterday?” and then “And what was the lowest?” For a separate command, say “Hey Jarvis” again. A repeated wake interrupts playback and starts a fresh conversation, even if the request follows in a separate utterance. It clears pending choices and any saved audio continuation. It cannot undo actions already sent.

## Office ring

The Office host sends 12 RGB pixels per frame over the authenticated control connection. It only sends frames when the device advertises `leds`. The firmware still owns hardware mute and link loss.

| Ring | Meaning |
| --- | --- |
| Full blue | The Echo accepted the wake and is listening for a request. |
| Alternating blue and green | Assister is preparing a reply. Adjacent colors crossfade and swap every 320 ms. |
| Pulsing green | Reply audio is streaming or playing. The whole ring pulses every 900 ms. |
| Six green and six blue dots | The host detected speech during playback and lowered the reply volume. |
| Shrinking blue arc | The follow-up window is open. Each LED represents one twelfth of the remaining window at its start. |
| Pulsing red | The controller reported a failed, unavailable, denied, rejected or error result. The pulse lasts through the error reply. |

Each new state cancels the previous animation. Closing the session clears the ring. Follow-up timing uses the active window for that reply, including device-specific settings.

The dedicated assistant reuses the TurnBased tone catalog. The `awake` cue plays after the first microphone frame proves activation and again when a finished reply opens a follow-up window with more than half a second left. The countdown starts at reply completion, so the cue does not extend listening. The `confirmed` or `error` cue precedes approved speech in the same playback stream.

Office plays the existing descending `goodbye` cue at 80% speed with a fade to silence. The device requires playback to start while the grant remains open, so the cue starts about 250 ms before a quiet timeout. Active speech or transcription suppresses the timeout cue. Ending a conversation while listening also plays the fade when time permits. Interrupting playback with “stop” stays silent. All cues use the Office volume divisor and playback echo reference. Set `Voice__Tones__Enabled=false` on the host to silence them.

Each of the 12 positions accepts independent RGB channels from 0 to 255. For example, `{"type":"leds","listening":false,"leds":[{"id":0,"r":0,"g":125,"b":115}]}` updates only pixel 0. The other pixels keep their previous values. Set all 12 explicitly for a complete scene. The listening flag allows the firmware to overlay microphone direction when available.

The separate `led_anim` capability supports `off`, `solid`, `spin`, `rotate`, `pulse` and `meter`. Use a 12-entry RGB palette for a custom solid or rotating arrangement. Spin takes head and trail colors. Meter follows speaker level. The firmware accepts `periodMs` for animation timing and `ttlSec` for automatic expiry.

## Follow-up listening

With the updated controller and live host, the idle timer starts at playback completion. Configure each Echo under **Devices → Voice → Follow-up listening**. Saving requires the device admin token. Values range from 1 to 30 seconds and apply from the next live request. These settings only affect the dedicated live host.

| Reply | Default |
| --- | ---: |
| Successful device command | 4 seconds |
| Quick fact such as time or temperature | 5 seconds |
| General answer | 8 seconds |
| Clarification question | 15 seconds |
| Ongoing conversation | 10 seconds |

Clarifications and successful commands take priority over the conversation timer. “Thanks”, “goodbye” and “stop” close the session. The host checks wake-free speech locally for references, corrections, clarification answers and related topics. Ignored speech does not renew the timer. This is a language heuristic and does not identify speakers. It can miss an intended follow-up or accept background speech that resembles one. Use the wake phrase for a new topic.

Run Explorer shows the original transcript for accepted requests when payload capture is enabled, routing changes and the previous turn. The host sends a separate best-effort listening report when a turn ends, with timing and reason codes for up to 32 events. Ignored speech stays off the controller. If the report is missing, check the office service journal by session and reply number.

## Service and boundaries

The dedicated host on Automation owns the two authenticated, epoch-bound sockets from Office slot B. The existing hybrid wake verifier uses port 10301. Full utterances use the normal recognizer on 10300. Piper still uses 10200. The device has a 120-second grant, with 18 seconds to submit the initial turn. Repeating the wake phrase during a session keeps the original grant deadline. Assister's independent 30-second conversation expiry starts when it returns the text. For long spoken replies, a late follow-up can lose context.

The [service override](../tools/Assister.EchoProbe/office-assistant.conf) selects the assistant explicitly. The host sends one POST to the controller's existing loopback address at `http://127.0.0.1:8081/api/test/message` per accepted request. This runs Assister's conversation coordinator and tool policies with the Office satellite ID and area. The controller records these turns as voice runs and returns the device's listening windows with the result. The host waits for approved text, then synthesizes and streams phrases. No model token stream crosses this interface. Timeout or a lost HTTP response never causes an automatic replay. Session cancellation cannot retract work that has already committed.

For current room and outdoor temperature, the host routes a single state query to the configured Office ATC or weather station sensor. It leaves requests for other rooms alone. For simple questions about yesterday's temperature or solar production, the host supplies local date boundaries and configured sensor metadata. It reads the matching run's successful history tool results to format spoken measurements in local time. The raw model text in diagnostics can differ from the spoken result. Without the required history data it reports that it could not verify the measurement. Other questions use the normal coordinator response. General model answers may still contain errors.

Office is offline in the legacy EchoMuse inventory by design. This host does not register as an output for unsolicited announcements, timers or reminders. Do not rely on Office to deliver those alerts. Kitchen and MBedroom retain their existing connections. The managed pipeline selector does not control this dedicated service.

## Installation and recovery

On 23 December 2026 the Linux x64 self-contained release was published from the working tree. The service uses `/opt/assister-functional` pointing to `/opt/assister-functional-v4`. The previous feedback and duplex builds, device slots, certificate, private credentials and acoustic models remain in place. The installed override is `/etc/systemd/system/assister-office.service.d/office-assistant.conf`. It sorts after the existing development override.

| Installed file | SHA-256 |
| --- | --- |
| Assister.dll | a60dec5c53affa9de75bf70441a10485e248d83040dcb5ffe9e98e3be4bda17b |
| Assister.EchoProbe.dll | 403d7f2bc7645168f31bce55eb7188bffafdde0dd335f1fbc7d16bddb6da0e96 |

To restore simulation, move only `office-assistant.conf` outside the drop-in directory and retain `development.conf`. Run `sudo systemctl daemon-reload` and `sudo systemctl restart assister-office`. Check the executable path and the journal for control registration, unmuted local listening, the confirmed data link and fresh wake windows. Confirm an 18-second pilot grant and the simulated forecast before scripted trials. To restore real requests reinstall the override and repeat the service checks. Use the [original recovery notes](office-duplex-results.md#office-development-installation) only for switching the firmware back to feedback mode.

## Checks on 23 December

The Release solution passed 865 unit and component tests and 111 integration tests. PC speaker prompts reached the physical Echo through its normal wake and microphone path. Playback counts come from the device. No separate acoustic recording was made.

* A two-turn history exchange used the weather station and returned 78.8°F and 63.7°F for 22 December. Both tool results passed the host checks and both replies finished with zero reported gaps. Earlier tests used HVAC probes before the weather station was selected.
* The weekly solar question used the inverter counter and returned 15.7 kWh. A spoken stop during playback cancelled that reply. A short stop after another turn needed repeating. A separate text check through the Office coordinator verified 12.3 kWh for yesterday and a 79.46°F sample average for the Office.
* Spoken light requests ran through the direct intent handler. Home Assistant independently confirmed the White and Yellow lights changed from off to on and back to off. Both were left off.
* The same-wake capital and river questions returned Paris and the Seine. Assister received the server-issued conversation ID on the second turn. The device reported zero gaps for both replies, then the session closed after the 30-second idle window.

## Request compatibility review

The initial 17 Office turns across nine conversations had ten successful searches, eight successful history calls and four successful Home Assistant control steps. A successful tool call does not guarantee the model chose the intended sensor or converted its timestamp correctly. The sensor choices and time checks above address those findings.

The offline routing check evaluated 71 nonempty TurnBased transcripts from the retained 16–23 December sample. All 14 previously successful direct intents kept their classification, including ten brightness commands, three tracker lookups and one power command. Historical commands were never submitted to the live controller. Regression tests used a fake Home Assistant to check brightness and targets. All 27 ignored transcripts came from the legacy alert acknowledgment window, which has no equivalent in this host.

The deployed v4 host handled current Office temperature, current outdoor temperature and the previously failing week-to-date solar question on a single physical wake. All three replies finished without reported gaps. A fourth prompt ending in “Never mind, Jarvis” closed the session locally without a fourth controller request. This only prevents dispatch when recognition includes the retraction in the same utterance.
