# December 25 reliability review

The controller and dedicated Echo host passed local Release validation. The live controller,
host and firmware were left unchanged. Start physical acceptance on Office. The
[December 23–24 hardware record](office-assistant.md) applies to earlier builds.

## What changed and how it was checked

| Step | Implemented locally | Verification and remaining evidence |
| --- | --- | --- |
| 1. Office alerts | The dedicated host plays announcements, waits for a matching receipt and permits one bounded acknowledgement window after a repeat. Named dismissal targets one occurrence. | Socket and session tests cover mute, disconnect, unrelated speech and stale replies. Check the ring and audible output together on hardware. |
| 2. Schedule outcomes | Timers and reminders report success, ambiguity, invalid input and unavailable targets explicitly. A clarification gets the longer listening window. | Request, conversation and follow-up tests cover AM/PM, choices, errors and expiry. |
| 3. Long answers | An authenticated playback receipt refreshes the 30-second controller conversation once for the matching device, conversation and run. | Simulated 35-second playback followed two seconds later kept context. Wrong, repeated and stale receipts fail. A missing receipt leaves the previous expiry in place. |
| 4. Restart recovery | SQLite stores outstanding repeats and per-speaker deadlines. An acknowledgement clears the current broadcast occurrence across its recipients. Group alerts stay independent. | Restart, partial delivery, snooze, replacement, cancellation and membership tests. A crash after sound but before commit can repeat playback. |
| 5. Schedule management | Named timer adjustments, numbered choices, snooze and persistent reminder pause/resume work through the shared coordinator. The dashboard has Pause and Resume. | A browser check against an isolated published server verified pause, reload and resume without changing a second reminder. |
| 6. Command regression | VoiceBench checks transcripts or WAV files without issuing actions. | 280/280 text trials and 30/30 audio trials passed. Scope and timings below. |
| 7. Runtime efficiency | Intent snapshots are cached and invalidated on edits. The interaction runner wakes on submission and task completion, with a five-second recovery check. Run summaries are cached for dashboard reads. | Invalidation, draft isolation, queue wake-up and durable diagnostic tests. The synthetic trace profile improved under polling load. |
| 8. Speech and interruption | Approved prose can start synthesis early. Single answers, tool-dependent content and verified measurements retain completion checks. Stop cancels pending speech, including a tone being rendered. | Tests cover delayed responses, incomplete streams, stale output, cancellation and silence without cancelling pending work. Acoustic targets remain open. |
| 9. Household questions | [Briefings](household-briefings.md), scoped preferences, household status and energy comparisons use existing data sources. Scheduled delivery defaults to off. | Isolated tests cover destination filtering, daily deduplication, local date boundaries, meter units, resets and matched follow-ups. Verify real sensor IDs and speaker audience before scheduling. |
| 10. Additional rooms | Dedicated hosts use separate credentials and require explicit per-room checks. A readiness endpoint explains the managed transport's state. | Simulated Office and Kitchen sockets remained isolated. A wrong token, wrong area and unapproved third room failed. **No additional room has passed physical acceptance.** |

See [spoken scheduling examples](schedule-commands.md), [delivery guarantees](announcement-importance.md)
and [Office setup and recovery](office-assistant.md). Before upgrading, account for any alerts
already ringing on the old controller. It cannot transfer repeats held only in memory.
Queued ad hoc announcements also remain volatile.

## Repeatable checks

Run from the repository root with .NET 10 and Node installed.

```powershell
dotnet test Assister.sln -c Release
node --test tests/browser/*.test.cjs
dotnet run -c Release --project tools/Assister.VoiceBench -- --commands tools/Assister.VoiceBench/commands.json 20
dotnet run -c Release --project tools/Assister.VoiceBench -- --diagnostics
```

The final run passed **1,110 tests** (965 unit/component, 125 integration, 20 browser scripts)
with zero skips. The Linux x64 controller and self-contained Echo host both published from
an isolated copy of the working tree. Neither package included a dummy `data/household.json`.
The controller package included the Blazor runtime. A separate local smoke test loaded
`household.json` from a fresh data directory and returned one of two upcoming reminders in
short mode. An earlier run had one intermittent EchoMuse multiplexing failure. It did not
recur in 48 isolated cases. A separate deterministic test reproduced a late cue after Stop
and passed after the cancellation fix. The original failure's cause is unconfirmed.

### Recorded commands

The [text cases](../tools/Assister.VoiceBench/commands.json) cover wake handling, overlap,
controls, target and percent extraction, scheduling routes and unmatched questions.
For audio, copy the [Office manifest](../tools/Assister.VoiceBench/office-commands.json)
beside the corresponding private fixtures or create a local JSON array such as this one.

```json
[
  { "name": "stop", "wave": "stop.wav", "overlap": true, "expected": "Stop" },
  { "name": "outside", "wave": "outside.wav", "area": "office", "expected": "builtin-state", "target": "sensor.outside" }
]
```

Supply a trusted Wyoming recognition server explicitly. For example, with the manifest in
the current directory and the host in an environment variable, run

```powershell
dotnet run -c Release --project tools/Assister.VoiceBench -- --commands ./local-commands.json 2 $env:WYOMING_HOST 10300
```

Each case has a unique name, an expected route and either `text` or a mono 16 kHz PCM16
`wave` file of at most 2,000,000 bytes, relative to the manifest. Optional fields are
`overlap`, `target`, `percent`, `area` and `previous`. Providing an area enables live measurement
rewrites using placeholder sensor IDs. The tool sends audio only to the selected recognizer.
Keep recordings outside source control. Report output includes fixture names, routes and
timings and omits transcripts. A mismatch returns a nonzero exit code.

| Trial | Count | Median | p95 |
| --- | ---: | ---: | ---: |
| Text classification, 14 cases × 20 | 280 | 0.704 ms | 10.923 ms |
| Unpaced recognition over LAN, 15 synthetic WAV files × 2 | 30 | 1,013.932 ms | 1,127.408 ms |
| Classification after recognition | 30 | 3.517 ms | 36.391 ms |

Timings include cold start. An initial replay missed the Office temperature rewrite.
The final run included the host's current-temperature and history follow-up rules.
An expected `unmatched` means the built-in classifier passed the question on. The harness
never runs the coordinator, a model, home controls, a microphone or a speaker. These
measurements cannot establish spoken response latency or final answer quality.

### Diagnostic load

The temporary SQLite profile retains 1,000 runs. Two readers each request 40 snapshots
while simulated turns record a synthesis step. The table gives elapsed call times including
lock waits and storage, so it cannot isolate lock time alone.

| p95 | Before summary cache | After summary cache |
| --- | ---: | ---: |
| Trace writes without readers | 2.937 ms | 2.300 ms |
| Trace writes with readers | 24.618 ms | 3.370 ms |
| Dashboard snapshot | 22.771 ms | 3.227 ms |

The controller loads retained summaries on startup and updates them as runs change.
Full diagnostic records still use the persistent store.

## Room readiness

A read-only check of the installed controller found a healthy service. The local USB
inventory matched only Office. No microphone sessions or home actions were started.

| Device | Observed | Decision |
| --- | --- | --- |
| Office | Dedicated host and online announcement connection. Earlier hardware logs include playback and acknowledgement. | Test the new controller and host together first. |
| Kitchen | Online v2.17.0, streaming playback, managed TurnBased. | Keep current transport until USB recovery and acoustic checks pass. |
| MBedroom | Online v2.17.0, streaming playback, managed TurnBased. | Qualify separately after Kitchen. |
| HA Voice | Offline. | Recheck connectivity independently. |

After deployment, query `GET /api/settings/voice-pipeline/readiness?satelliteId=echomuse-EXAMPLE`
using an ID from `GET /api/satellites`. Inspect the reason, ownership, session protocol,
independent audio, playback fencing and microphone grant. The dedicated announcement link
reports managed voice unavailable because the separate host owns voice. Streaming playback
alone supplies no evidence of safe duplex capture.

### Physical acceptance checklist

1. Record the revision, host binaries, configuration and rollback targets. Take a consistent,
   protected backup of the controller data before migrations. Check the [USB identity and
   recovery procedure](native-echo-office.md) for the device under test. Preserve the working
   firmware slot. Use the [simulator](realtime-office-duplex-stages.md) for scripted trials.
2. Prove local wake privacy and grant expiry. Mute and disconnect while listening and while
   speaking. Confirm capture closes, the ring clears and old sessions cannot resume.
   Reconnect, power-cycle and check playback ownership and recovery.
3. Play a reply longer than 30 seconds and ask a related question two seconds after it
   finishes. Check conversation IDs. Interrupt early and late, say “Stop talking”, test a
   correction, and check for residual sound, stale completions or repeated actions.
4. Measure the [acoustic criteria](realtime-office-duplex.md) with a separate microphone.
   Target p95 confirmed cancellation to silence at or below 250 ms, at least 95% intentional
   stops detected in quiet and at most 1% false cancellations during echo-only playback.
   Target median end-of-speech to useful audio of 1.5 seconds for direct commands and
   2.5 seconds for simple model answers. Start small, then record 100 labeled trials per
   key condition and at least 300 echo-only replies. Require zero unauthorized captures,
   invalid renewals, stale playback, repeated actions or cross-room delivery.
5. With an isolated schedule database, exercise Notify, timer expiry, two pending alerts,
   a named dismissal, snooze across restart, an offline recipient and broadcast dismissal.
   Check the ten-second acknowledgement window ends on mute or disconnect. Verify each
   new window follows new playback. Restore the previous host and device state on failure.

### Enabling a qualified room

Keep Office's existing configuration. For a second dedicated device, reserve a separate
host process, binding, device link secret and controller output token. Start with a disabled
entry in the controller's `household.json`. The flags are operator attestations and cannot
measure the hardware. Leave them false until the corresponding checks pass.

```json
{
  "NativeRooms": {
    "Kitchen": {
      "Enabled": false,
      "DeviceId": "EXAMPLE",
      "Name": "Kitchen",
      "Area": "kitchen",
      "PrivateCaptureVerified": false,
      "MuteAndDisconnectVerified": false,
      "InterruptionVerified": false,
      "PlaybackVerified": false
    }
  }
}
```

Use the bare device ID. Supply a unique random secret of at least 32 characters as
`NativeRooms__Kitchen__Token` to the controller and `NativeEcho__OutputToken` to the matching
host. Keep it separate from `NativeEcho__Token` and other rooms' secrets. Protect these
settings and keep controller traffic on loopback. Set `NativeEcho__DeviceId` and
`NativeEcho__Area` to the same device and area. Configure that room's verifier, wake history,
room sensor and speech providers separately. Run the pilot with `NativeEcho__Assistant=false`
and `NativeEcho__ConversationPilot=true`.

Required firmware capabilities include `mic`, `oww_local_only`, `assister_wake_probe_v1`,
`assister_confirm_v1`, `output_chain` and `assister_duplex_v1`. Announcements additionally
require `assister_alert_v1`. The acknowledgement window requires `assister_alert_listen_v1`
and `leds`.

Only after acceptance, set all four verified flags on the controller entry and the
corresponding `NativeEcho__` flags on its host. Enable the entry, switch the dedicated host
from pilot to assistant with confirmed activation enabled, and verify the one intended owner.
Additional rooms use the authenticated `/api/native/message` route. An older controller
without it cannot process the turn. A lost action request is never automatically retried.
Check credentials, area and the matched playback receipt before enabling scheduled speech.
For rollback, stop that host, disable its controller entry and restore its previous device
transport and configuration. Verify the original owner and other rooms independently.
