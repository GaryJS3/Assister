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
| Pulsing red | The controller reported a failure, invalid request, unmatched command, unavailable target, unconfirmed change or rejection. The pulse lasts through the error reply. |

Each new state cancels the previous animation. Closing the session clears the ring. Follow-up timing uses the active window for that reply, including device-specific settings.

The dedicated assistant reuses the TurnBased tone catalog. The `awake` cue plays after the first microphone frame proves activation and again when a finished reply opens a follow-up window with more than half a second left. The countdown starts at reply completion, so the cue does not extend listening. A complete controller response gets the appropriate `confirmed` or `error` cue before speech. Progressive speech starts without a confirmation tone because the final outcome is still pending.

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

The dedicated host on Automation owns the two authenticated, epoch-bound sockets from Office slot B. The existing hybrid wake verifier uses port 10301. Full utterances use the normal recognizer on 10300. Piper still uses 10200. The device has a 120-second grant, with 18 seconds to submit the initial turn. Repeating the wake phrase during a session keeps the original grant deadline.

The [service override](../tools/Assister.EchoProbe/office-assistant.conf) selects the assistant explicitly. The host sends one POST to the controller's existing loopback address at `http://127.0.0.1:8081/api/test/message` per accepted request. This runs Assister's conversation coordinator and tool policies with the Office satellite ID and area. The controller records these turns as voice runs and returns the device's listening windows with the result. Timeout or a lost HTTP response never causes an automatic replay. Session cancellation cannot retract work that has already committed.

### Progressive speech and playback completion

These changes have local automated coverage. Physical timing and interruption trials are still open. Install the updated controller and host together and keep the controller route private. The host uses the existing `NativeEcho__OutputToken` for authenticated turns. The controller checks the device ID, room and credential before dispatch.

Additional rooms use `/api/native/message` and require a configured and accepted room, matching host credential, valid voice trace and room area. The host never falls back to the Office message route when an older controller lacks this endpoint.

* The host requests newline-delimited JSON on the same message POST. Only approved speech from the coordinator may stream. Tool-capable rounds hold their text until validation finishes. Direct commands and locally verified measurements keep their complete replies. The final record contains the controller outcome, run, conversation and listening windows. The host rejects mismatched, truncated or oversized streams. An interrupted stream can have played partial speech.
* Set `NativeEcho__StreamReplies=false` on the host to restore buffered replies while retaining playback receipts. Older controllers can return a single JSON result. A valid HTTP 400 with an `invalid-request` result preserves the controller's explanation.
* The device's matching, completed reply triggers a separate authenticated POST to `/api/office/playback`. It refreshes the controller's 30-second conversation lifetime once for the pending run. Mismatched, repeated, superseded, cancelled and replayed replies cannot refresh the conversation. The host opens follow-up listening immediately and waits for the receipt attempt before dispatching a continuation. A missing credential or failed receipt leaves the original expiry in place, so long replies can still lose context.
* Interrupting an answer sends the cancel command immediately. The host waits for the matching terminal report and the last binary write before starting another reply. A stalled writer closes the connection.

For physical acceptance, time a long answer through the first useful speech and completion, then ask a related question two seconds later. Compare both runs' conversation IDs. Repeat with an interruption early in playback and near its end, checking for residual speech, replayed actions, false acceptance of background speech and stale acknowledgements.

For current room and outdoor temperature, the host routes a single state query to the configured Office ATC or weather station sensor. It leaves requests for other rooms alone. For simple questions about yesterday's temperature or solar production, the host supplies local date boundaries and configured sensor metadata. It reads the matching run's successful history tool results to format spoken measurements in local time. The raw model text in diagnostics can differ from the spoken result. Without the required history data it reports that it could not verify the measurement. Other questions use the normal coordinator response. General model answers may still contain errors.

## Reminders, timers and announcements

Office now appears online as an announcement speaker under its original satellite ID. Try “Hey Jarvis, remind me in two minutes to stretch” or “Hey Jarvis, set a timer for five minutes”. After a repeating alert finishes, the blue ring counts down from 12 lights over ten seconds. Say **“acknowledge”**, **“thank you”**, **“stop”** or **“heard you”** without a wake word. Office closes the ring when the controller accepts the reply. If it stays lit, try again. If the ring is off, use “Hey Jarvis, dismiss alert”. A bare “stop” in a normal voice conversation still closes that conversation.

To pick a ringing alert, try “dismiss the pasta timer” or “dismiss the reminder to take my vitamins”. You can say these during the countdown, or with a wake word later. Use the full timer name or reminder message. Matching ignores capitalization and punctuation. If a name matches multiple alerts, include the type. Identical names of the same type require dismissing the most recent alert first. Dismissing an occurrence leaves the recurring schedule in place.

Only repeating alerts open this window. No microphone audio from playback is included. Unrelated speech does not extend listening or reach the request coordinator. Competing speech may make recognition unreliable. A new alert can end a listening window early.

Timers repeat every ten seconds and default reminders repeat every ten minutes until acknowledged. A timer can ring while a reminder is awaiting acknowledgement. The speaker plays one message at a time. “Dismiss alert” clears the playing or most recently played repeating alert, leaving the others on their own schedules. A reminder set to **Notify** plays once without acknowledgement. Office defers scheduled delivery while muted, disconnected or handling a conversation. It uses its configured speech gain, with no remote volume control. The controller waits for a full playback receipt. An interrupted connection can cause a retry. Each announcement must fit within 55 seconds of mono audio at 48 kHz.

The dedicated host retains voice ownership. The managed pipeline selector does not control it. Kitchen and MBedroom use their existing connections.

### Enabling Office output

1. Apply [office-alert.patch](../tools/Assister.EchoProbe/office-alert.patch) at the root of the tagged Office firmware fork. Build the device with the existing server and assisteroffice tags and a fresh BuildUnix. Follow the [USB identity, backup and temporary trial procedure](native-echo-office.md) before changing slot B. The capabilities are `assister_alert_v1` and `assister_alert_listen_v1`. Only an authenticated duplex link can send `alert_start`. The firmware requires local listening, a closed capture gate, an unmuted device and the reserved output session 4294967295. A separate `alert_listen` command must match the just-finished alert reply and arrive within one second. It permits one non-renewable ten-second microphone window. Mute, disconnection and capture closure revoke it. Older output-only firmware receives no listening command.
2. Set `OFFICE_OUTPUT_DEVICE_ID` to the bare hardware ID and supply a dedicated random `OFFICE_OUTPUT_TOKEN` of at least 32 characters through the controller deployment environment. Keep both values on subsequent stack recreations. Supply the same secret as `NativeEcho__OutputToken` on the dedicated host. The installed host reads it from the root-only file `/etc/assister-office/alerts.env`. Keep this separate from device and admin credentials.
3. The host connects to `/api/office/output` on the controller through loopback at the configured AssisterPort. Keep the route private. Missing settings or older firmware leave output disabled. Verify both authenticated device sockets, local listening, the Office announcement capability and a one-time Notify reminder.

The acknowledgement build in slot B has SHA-256 `ea0127cc54dd2d7af7fa3beb54ecf276036f2e444e1142cfde77cb6d6589cd52`. The earlier output-only build is saved as `server_b.beforeack24` and its dedicated host as `/opt/assister-functional-alert24`.

On 24 December the earlier output-only slot B SHA-256 was `8de1e59f9c3907d9a13850e7df0063d99184886223e9b8670d162f3c7ae861c9`. The previous slot B is preserved as `server_b.beforealerts`, and the previous dedicated host is `/opt/assister-functional-22d4929`. Slot A is untouched. The normal controller delivered a scheduled Notify reminder. A temporary controller with an empty database exercised a five-second timer and acknowledgement on the same speaker. The device reported zero gaps for both. The PC USB microphone measured the sound level during playback. Speech intelligibility was not evaluated.

## Earlier installation and recovery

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
