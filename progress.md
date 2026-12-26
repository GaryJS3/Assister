# Assister progress

Updated December 26, 2026. See [roadmap.md](roadmap.md) for planned work and [PROJECT.md](PROJECT.md) for architectural decisions.

## Current state

### December 26, 2026 — reviewing false success reports

The [request audit](tools/Assister.RequestAudit/README.md) can score saved
replies separately from a new replay. On the same 1,110 replies, the review
explained 41 of the 48 earlier wording flags and retained seven for inspection.
These are review decisions. They do not change the recorded outcomes or
establish that every answer is factually correct. The new pass also distinguishes
failed inference from a genuine answer about unavailable household data.

The Office host now recognizes read-only questions about the names and status
of a complete room light list and a follow-up about a named tracker. A brief
pause receives an acknowledgement. Missing task references, requests for
identifying clues and unsuccessful sensor searches receive explicit outcomes.

### December 25, 2026 — conversational reply review

Reviewed the 58 wording flags and two unmatched turns from the preceding
replay. A question after a greeting or a complete answer can be appropriate.
The review distinguishes those exchanges from missing details, unavailable
data and claims unsupported by a tool result.

Current local weather answers use the station temperature and the current
weather state. An incomplete reading is labelled unavailable. Personal
calendar queries require an account and a completed event read before
reporting an empty schedule. An assistant reply promising to save a fact
requires a storage receipt. A withdrawn request clears pending announcements
as well as device choices. Incomplete calculations and remarks addressed to
a group ask for clarification without authorizing a task.

Room light counts, names and status now use the same assigned lights.
A tracker follow-up uses the item named by the user and reads its current
location again. A device setting without a target prompts for the device.
Battery percentages require a battery sensor reading.

The review snapshot includes all 1,089 prior text requests and 21 read-only
checks from the previous rollout. Alert responses and missing transcripts
are counted separately. Simulated control results do not establish physical
device behavior or whether the assistant was the intended listener.

### December 25, 2026 — follow-up and storage review

The new export covers 1,089 text requests, 45 alert responses and 409 runs with
no transcript. The three previously failed device requests now ask for a complete
command. A spoken choice can include its room even if the registry omits it.
Questions about a prior action use the matching confirmation record. Empty
forecasts and history windows without measurements cannot establish a reading.
Room light lists come from assigned Home Assistant entities. Follow-ups can
use the list only if it was complete. Repeated cancellations and an explicit
retraction after a sentence stop the request before dispatch. Acknowledging
an alert requires a matching alert. For an unqualified question about how hot
or cold a configured room got, the answer states that it covers today.

The controller keeps frequently used regex patterns in a bounded cache. Five
local replays of the same 250 inputs produced identical results. The two runs
with the default cache took 19–21 seconds. The runs with 128 or 256 entries took
5–6 seconds. The controller uses 128. This measures offline routing and excludes
live inference and audio. Registry search now splits device names in a single pass.

The Linux container build publishes the application and service probe for the
target runtime and checks for native ONNX and SQLite libraries. Private local
replay files are excluded from Docker build contexts. The cleanup retained the
deployed image, recent rollback versions, databases and application volumes.

### December 25, 2026 — stored request audit

Compared the [offline request replay](tools/Assister.RequestAudit/README.md) with the previously
installed controller using the same Home Assistant snapshot. The review included 1,060 saved turns,
six other requests with text and 45 acknowledgement-window transcripts. No historical device
commands were sent to the household. Three available microphone clips matched their stored transcripts.
All five saved intent examples passed.

The audit added support for absolute “dim” and “lights down to” commands and self-corrections
across question marks. Direct room-temperature questions can use a configured sensor to break
a tie. Name recovery accepts a single JSON code block and still requires confirmation.
Release validation passed 1,006 unit/component, 125 integration and 20 browser-script tests.
See the [earlier reliability review](docs/reliability-2026-12-25.md) for the original baseline.

### December 25, 2026 — local Release validation

The [ten-item review and rollout checklist](docs/reliability-2026-12-25.md) separates software tests
from physical acceptance. The controller and dedicated Echo host published successfully.
965 unit/component, 125 integration and 20 browser-script tests passed. The published dashboard
paused a reminder, preserved the pause across reload, then restored its next occurrence on resume.
This used an isolated database. No controller, host or firmware was deployed during this review.

- Office alerts now retain pending repeats across restarts. [Scheduling](docs/schedule-commands.md)
  supports named dismissal, snooze, adjustments, numbered choices, AM/PM clarification and pause/resume.
- Matching playback receipts renew follow-up context. Approved prose can start speaking early.
  Additional dedicated rooms require separate credentials and recorded acceptance checks.
- Cached intent definitions, submission notifications and cached diagnostic summaries reduce repeated
  work. VoiceBench passed 280 text and 30 audio routing trials. These count separately from the suite.
- [Household briefings](docs/household-briefings.md) support scoped preferences, local dates, current
  readings and matched energy comparisons. Scheduled delivery defaults to off.

### December 23–24, 2026 — earlier Office hardware evidence

The [Office installation log](docs/office-assistant.md) records real voice requests, device playback
and a scheduled Notify reminder. A temporary controller exercised a timer and acknowledgement.
Those checks predate the December 25 changes. Kitchen and MBedroom still use the managed TurnBased path.

## Historical checkpoints

### October 12, 2026 — deployed baseline

Runtime 691874134e93acb4d759dc8004748f46cbfb173b adds daily/weekly reminders,
dashboard management, and gated AI create/get/edit/cancel tools. All 391 tests pass
(352 unit/component, 39 integration). Live model creation, retrieval, editing, and
cancellation were checked against persisted state and tool traces. False cancellation
prose discovered during release verification was fixed with confirmed-tool enforcement
and a regression test. Test reminders were cancelled. Physical announcements remain
unverified.

Dockhand synced stack 10 on Automation (8); only Assister was updated from an exact
Git archive build. Running image revision/digest, healthy state, zero restarts,
unchanged environment, and preserved data volume were verified. EchoMuse and bridge
containers were unchanged. See [reminders](docs/reminders.md) for the complete reference,
code map, constraints, and future work.

### Earlier deployed baseline — October 5, 2026

Assister runs image revision `c48745f41f025bb6c33d6b1762b7f743ed783d4b`; Dockhand Git sync
and one-container deployment succeeded. Running image digest matches the exact-revision build.
Environment and mounts were preserved. EchoMuse and ESPHome bridge were unchanged. 207 tests
pass (189 unit/component, 18 integration). Health/database are Healthy; HA is Connected with
1,967 fresh cached entities and two connected satellites.

Spoken office, kitchen and living-room power requests resolve correct targets and confirm HA
state and playback. User acceptance covers brightness, clarification/follow-ups and
cancellation/recovery. HA area fixes are visible in the cache; this does not establish which
refresh mechanism imported them. Timer creation and remaining-time queries have real microphone
and playback evidence. Two active timers survived redeployment with unchanged IDs and deadlines;
expiry announcements remain pending as of this review. Interrupted confirmation did not undo
creation, so the retry created a second timer.

The interrupted confirmation was controller wake-word barge-in at playback threshold 0.10;
its following microphone turn timed out without speech. Installed controller default is 0.25.
No controller settings or running services were changed during this read-only review.
Latency analysis and the next bounded experiments are in
[runtime-review-2026-10-05.md](docs/runtime-review-2026-10-05.md).

### Earlier deployed baseline — October 4, 2026

Assister and the ESPHome bridge run exact revision `d51ca906c453490a1f1e6b413f535fedacb13982`.
It includes the device-interaction audit/fixes from `fa78a75` and all preceding MVP increments.
Both images were built from the committed Git archive after push; Dockhand Git sync and
stack deployments succeeded. EchoMuse was also redeployed with its existing runtime revision
`d19959628585c20a2fa2bc9b767ae7ca540e9e4d`. Configuration and persistent mounts were preserved.
The latest suite passes **196 tests (178 unit/component, 18 integration)**; dashboard JavaScript
syntax and `git diff --check` pass. Older counts/revisions below are historical checkpoints.

Home Assistant search/state/history/control and weather tools remain available on every LLM
request, with optional tool use for general questions. Shared entity search handles plurals,
domain filtering and named devices without area assignments. Null brightness no longer breaks
search. Current-request action/target authorization is enforced in code; information questions
cannot replay previous controls. Persisted bounded references, pending clarifications and action
receipts support follow-ups and honest partial-completion reports. See [device-interactions.md](docs/device-interactions.md).

The kitchen session audit confirmed an actual `turn_off` during a later discovery question;
this was an old-command replay, not merely misleading prose. Live checks on `fa78a75` found both
office lights and Kitchen Main Lights, answered the naming question without controls, and asked
on or off for "Both of them?". Light states were unchanged by these checks. Mutation, batch and
failure behavior has automated fake-client coverage; fresh physical control acceptance remains open.

HA entity/device/area registry events now refresh metadata. Full state/service/registry snapshots
reload every 15 minutes, on reconnect and via the dashboard's Rebuild cache button. State events
are retained during reload. The deployed manual endpoint passed with **1,967 entities**, current
cache and continuing state events; `/health` is Healthy. Kitchen and MBedroom EchoMuse satellites
reconnected Online with Assister ownership and no last error. HA Voice remains Offline.

The user confirmed that assistant questions now reopen the EchoMuse microphone after playback.
Remaining acceptance includes fresh spoken office/kitchen commands, named/pronoun clarifications,
partial-failure reporting, registry rename/area edits through actual HA events, and observing the
scheduled 15-minute reload in production. See [service-validation.md](docs/service-validation.md).

### Earlier implementation and deployment checkpoints

Local MVP/timer/memory/streaming increment: 157 C# tests pass (139 unit/component, 18 integration). Semantic temperature search, empty weather configuration, explicit local offsets, exact searched IDs and required source tools improve historical/forecast routing. Memory recall cannot authorize mutation; query stop words are filtered; summaries count toward the context budget. Timer expiry delivers up to four independent satellite notifications concurrently with fair queries and sequential SQLite writes.

Voice now supports safe streamed text, bounded sentence synthesis, negotiated native Wyoming streaming and legacy fallback. Application defaults enable generation/synthesis overlap. Installed transports still receive complete audio objects. Tests cover cancellation/recovery, failed synthesis preserving text and rejection of partial failed model replies. Bridge audio objects are removed after delivery/cancellation.

The final updated-module probe passed actual temperature, comparative history, weekend weather and Sunday-night follow-up from a separate temporary database inside the running container. Native TTS first audio was 335 ms. Synthesized audio arrived at 1.88 s while model generation continued to 4.65 s. These are module/synthetic checks; this source increment is not deployed and physical acceptance remains open. See [mvp-acceptance.md](docs/mvp-acceptance.md).

Deployed multi-target brightness correction: live trace eef525e6-5556-4809-b672-44abbe774b1c
contained "Can you set both the living room light and kitchen light to 100?". The polite
prefix prevented direct matching; fallback model searches assumed HA areas and failed.
Direct normalization now accepts can/could/would-you prefixes and "both"; brightness lists
resolve every named target independently before one bounded, deduplicated control. Missing
or ambiguous members prevent all controls, and whole names containing "and" remain intact.
The exact transcript and these safety cases are regression-tested. Production API controls
and independent HA state checks pass; new spoken multi-target acceptance remains pending.

Deployed stop/cancel increment: the satellite Stop API and UI cancel active capture, processing,
synthesis and playback through a shared operation lifetime. Exact spoken stop/cancel phrases are
silent deterministic commands, bypassing LLM/TTS and conversation locks. EchoMuse stop uses the
matching session/request ID, suppresses duplicate terminal commands, removes cancelled audio and
ignores stale playback events. Immediate next-turn recovery covers completed and cancelled turns.
Explicitly dismissed timer announcements are consumed to prevent replay. Device button cancellation
during reply playback is regression-tested. Production announcement stop and subsequent playback
pass; physical LED/audible-stop verification of this revision remains pending. Interruption by
speech requires a new device microphone turn. The user verified wake-and-stop during thinking
on the earlier deployment; wake during speech is unavailable and deferred by agreement.

October 4 deployment and production acceptance: source revision
`0fbc4a707f6ce668b6fcf72f6496a711fcba722e` was committed, pushed and synced through Dockhand.
An image built from that exact Git archive replaced only the Assister container through
Dockhand; running image ID and revision match. Environment fingerprints and mounts are preserved.
The ESPHome bridge container/image remain unchanged at `ed8d918`. All 125 C# tests pass
(110 unit, 15 integration). /health is Healthy; HA REST/WebSocket/registry probes pass, with
fresh cache and both EchoMuse satellites online. The previously offline HA Voice remains offline.

Production controls set `light.living_room_lights` and `light.kitchen_main_lights` together to
40% and 100% through direct intents, with independent HA state readback and no model rounds.
Traces: `85edb09f-9e3e-4903-9a3f-3196eb8f9ff0` and
`1d7a5646-a901-4464-893d-f96bc29ceef9`. A missing second target prevented partial changes.
Original on/128 and on/194 settings respectively were restored and verified. Recovery backup:
`/data/production-two-light-backup-20261004220703.json`. The actual kitchen group is named
"Kitchen Main Lights" and has no HA area assignment; "kitchen light" still needs an alias.

MBedroom's real announcement reported playback started, then deterministic `please stop`
through the production text API cancelled it and released the session. The next announcement
completed with controller acknowledgment. Final runtime is Online, Assister output idle,
without an active session or last error. These checks do not establish microphone recognition,
audible interruption or LED behavior; see [service-validation.md](docs/service-validation.md).

The integration foundation now registers Home Assistant and Assister with qualified action IDs, declared inputs and integration-specific execution dispatch. `/integrations.html` lists actions and connection status; the intent editor/inspector/confirmation show ownership explicitly. Existing JSON definitions receive an idempotent upgrade with a startup backup checkpoint. All 107 tests pass (93 unit, 14 integration), including upgrade and dispatch guards. Additional services, connection editing and dynamic plugin installation remain future work; see [integrations.md](docs/integrations.md).

October 4 integration acceptance: source revision `26f69719c1fa7abadf0df641b5836b042bfd4061` is deployed and healthy. Home Assistant reports Connected with five actions; Assister reports Available with three. All seven existing definitions retained their names, patterns, responses and enabled states. The startup database backup `assister.db.before-20261004202608.db` was created. Five saved recognition tests pass; the exact living-room brightness preview resolves the qualified Home Assistant action and correct entity. Native time and a read-only Home Assistant state request succeed through normal routing. The deployed integration page and new intent selectors were checked in the browser. Both containers retain environment/mounts; the bridge image is unchanged.

The intent workbench is implemented at `/intents.html`: persisted definition/example management, shared runtime matching, draft inspection, explicit execution with stale-plan rejection, conflict detection and recent LLM request candidates. All 104 automated tests pass (91 unit, 13 integration). Browser checks cover custom intent creation/editing, inspection, saved tests and explicit Reply execution. See [intent-workbench.md](docs/intent-workbench.md) for grammar and Home Assistant reference/license boundaries. Live deployment acceptance is recorded separately below.

October 4 intent workbench acceptance: deployed source revision `bc4673934268081dc10bbbc75da3872f6b0ebb18` is healthy. Live inspection resolves the exact brightness regression to `light.living_room_lights`, 100 percent, without sending a command. All five seeded recognition tests pass; the fictional `light.desk` example correctly reports missing-device resolution separately. Temporary custom Reply creation, catalog persistence, normal request routing and deletion passed; native time also routes directly. Production browser inspection passed. App environment/data mounts are preserved; bridge image/environment remain unchanged and its mount list remains empty. Physical control was not repeated for this workbench increment; earlier direct/LLM control acceptance remains the evidence for actual device commands.

The existing deployment has user-confirmed button/microphone input, office temperature responses, acknowledged physical playback and a timer announcement (see October 4 evidence below). The local satellite realignment extends that implementation; exclusive wake ownership and HA media coexistence acceptance are separate and are not yet established.

| Milestone | Status | Evidence / remaining work |
| --- | --- | --- |
| 1. Application skeleton | Complete | .NET 10 ASP.NET Core, contracts project, EF Core SQLite migration, structured logs, Docker/Compose, health/status APIs, unit/integration projects; container runs as non-root with persistent data. |
| 2. Wyoming | Core deployed; streaming increment verified separately | Providers are wired into voice. Native streaming negotiation and legacy fallback have TCP tests and actual synthesis evidence. |
| 3. Home Assistant | Core implementation deployed and verified | Authenticated REST/WebSocket, state/service/registry reads and event subscription passed through the probe. Persistent C# client, state cache, registry joins/entity index, startup event replay, bounded messages and reconnect/backoff are deployed and verified with a fresh 1965-entity cache and delivered state events. |
| 4. Direct intents | Core implementation deployed and verified | Separate parser/classifier/slots, conservative area/name/alias/ID resolver, validated light/switch on/off, brightness and cached temperature/state handlers; shared `POST /api/test/message`. Fake/HTTP tests pass. Live off/on, 50% brightness, cache updates and restoration passed for the user-selected `light.living_room_lights`; office temperature query passed. |
| 5. LLM and tools | Core deployed; updated modules live-verified | Actual history/forecast retrieval passes with corrected search, local offsets and required sources; consolidated physical acceptance remains open. |
| 6. Conversations | Core deployed; expanded local tests pass | SQLite reopen, satellite separation, continuity, summary/context budget and tool-result exclusion verified. |
| 7. Satellites | Existing physical pipeline verified; management realignment implemented locally | Shared C# coordinator, authenticated gRPC, HA Voice microphone/temperature/playback and timer acknowledgment have prior live evidence. New ownership/capability/configuration/UI hardening has local automated evidence; wake/media coexistence acceptance remains pending. |
| 8. Timers and memory | Core deployed; reliability increment tested locally | Restart/delivery/cancellation, satellite independence, FTS persistence/retrieval/deletion and mutation permissions pass; physical restart announcements remain open. |
| 9. Streaming latency | Generation/synthesis overlap implemented locally | Native Wyoming streaming and safe tool buffering have live module evidence; physical early playback/barge-in remain open. |

## Verified baseline

- Milestone 5 client increment: 47 automated tests pass overall. Fake HTTP checks cover configured routing and fixed-length JSON, selected tool serialization, completion tool calls, byte-fragmented UTF-8/SSE, text-only completion, tool argument assembly, malformed/truncated/oversized responses, cancellation and sanitized HTTP failures. The existing direct endpoint still passes with an unreachable model URL. No text fallback or tool execution has been enabled by this increment.

- Thirty-five automated tests pass: framing validation, fragmented/multiple frames, truncated payloads, fake STT/TTS sequences, persistent database migrations, startup API behavior, HA authentication rejection, registry joins, state updates/removal, startup event replay and disconnect/reconnect cache reload, deterministic classification/resolution, ambiguity, plural area controls, stale/invalid/unsupported targets, fixed service routes and HTTP endpoint behavior.
- Eight live checks pass from the deployed container following the user's firewall correction: health, HA REST, HA WebSocket/registries/events, STT discovery, TTS synthesis, speech round trip, LLM models/completion and EchoMuse web/setup APIs.
- The speech round trip recognized “This is a test of the local voice assistant.”
- A repeatable C# probe is available in `tools/Assister.ServiceProbe`. See [service-validation.md](docs/service-validation.md) for timings, counts and test limits.

The original dependency checks alone did not prove HA control or real state-event delivery; both are now verified by the direct-intent checks below. LLM streaming/tool execution and satellite microphone/playback remain untested.

## Deployment and follow-ups

- Application/probe revision: `1b76012b66dba2dd752e8ca9ad1845eaaef90280`. Dockhand Git stack synced `1b76012`; the rebuilt running image carries that exact revision label. Image digest: `sha256:bebaf94696c1ba6a3714131c8e895046a0236170f16766f98bf3c733038d6341`. Container is running as `app`, with the original volume and environment fingerprint preserved.
- Dockhand-managed deployment is running. Its image build fails with `mkdir /root/.docker: read-only file system`; build-on-deploy is temporarily disabled. Image creation currently requires a separate build before Dockhand deployment.
- Corrected the model URL to include its service port and selected the model advertised by that endpoint. The server requires fixed-length JSON request bodies; chunked requests returned HTTP 400.
- HA credential rotation is planned by the user after a deployment response exposed it in tool output. Rotation and post-rotation authentication have not been verified. Never print entire deployment responses; select only non-secret status fields.

## Update convention

Update this file when a milestone changes or a meaningful check completes. Record what is implemented, what is deployed, and what was actually tested separately. Keep credentials out of every document.

## Latest MVP verification

HA runs as a hosted persistent WebSocket connection when URL/token are configured. Status includes cache freshness and received state-event counts. Disconnect retains stale states; reconnect authenticates and reloads snapshots. Registry metadata refreshes on reconnect. Message/event buffers are bounded and logs omit remote payloads and exception messages.

The shared `IRequestCoordinator` handles text requests without an LLM dependency. Explicit plural area controls can target multiple lights; uncertain singular requests require clarification. HA service names are fixed mappings, target/domain/capability/service validation runs before dispatch, stale connectivity blocks mutations, redirects are disabled, and state-changing requests are not retried. Conversation IDs are only echoed until milestone 6.

Validation: 35 tests pass and `git diff --check` passes. The exact Git archive was built over SSH and deployed through Dockhand. Health/database and HA connection/cache checks passed. The C# live probe successfully tested the explicitly authorized light and restored its original off state. Direct control request timings were 126.9 ms (off), 38.5 ms (on) and 39.7 ms (50% brightness); HA state and subscribed cache were confirmed at each step. The probe observed 55 state events during the run (not all events were necessarily from the test light). An office temperature query resolved the correct area sensor at confidence 1.0 in 15.7 ms. Live ambiguous office-light input returned clarification without a control. HA credential rotation, dynamic registry subscriptions, other control categories, and voice integration remain pending.

The host filesystem filled during build/probe staging. Removed only unused probe platform binaries and this build's identified cache records; installed a Linux-only framework-dependent probe. Last disk check showed approximately 126 MB available on the 15 GB root filesystem. More capacity or approved broader cleanup is needed before further builds. No other containers or volumes were changed.

The direct coordinator has no LLM dependency and the HTTP test uses an unreachable model URL. The live model server was not stopped. Complete satellite acceptance and persisted conversation behavior remain pending.


## MVP implementation increment - October 3, 2026

Latency acceptance update: deployed revision `cd104c6` ended real microphone capture on silence after 3.36 seconds of audio. STT including capture took 4.42 seconds; the office-temperature direct request took 51 ms, and playback completed. The user confirmed the delay is much better. All 58 automated tests pass. The full session duration includes the entire spoken response.

October 4 update: revision `f96b8ea` is deployed in Assister and the bridge. HA Voice button input, office temperature resolution, synthesis and physical spoken playback are confirmed by the user and correlated traces. Playback uses the announcement media player and 48 kHz mono FLAC; successful turns now wait for a playing-to-idle acknowledgment. A timer announcement also completed with an acknowledgment. The persistent volume and HA/STT/TTS/model environment fingerprint were preserved. Speech capture currently takes 16–21 seconds in observed turns; endpointing is the next correction. Forecast/history acceptance, spoken controls and streaming/barge-in remain pending. Earlier deployment notes below are historical.

56 automated tests pass, including native timer restart persistence, FTS search/delete, selected-tool validation and loop limits, satellite conversation separation, STT/TTS failure handling, and authenticated gRPC microphone input/WAV delivery. Deployment and spoken acceptance are still pending for this increment.

HA Voice 0a587e at 10.44.65.164 authenticated through the bridge and advertised voice feature flags 125. This was a read-only capability inspection. The key stays outside Git and is stored as a Dockhand secret. EchoMuse's installed controller supports only HA as its backend, so the HA Voice device is the initial adapter target. Host disk space was rechecked: 45 GB free, resolving the previous disk blocker.

Live isolated text validation passed the office temperature query, but model requests sometimes finished with length at 500 tokens and were correctly rejected. A direct function-call contract check passed. The voice deployment now explicitly disables Qwen thinking and raises its bounded token cap to 1024; that change still needs live loop validation. No shared model service was stopped.

## Satellite realignment - October 4, 2026

Implemented locally: additive normalized gRPC metadata/capabilities/configuration/ownership and
playback identity, persisted satellite registration/desired wake words, volatile observed state,
bounded event history, capability-gated runtime APIs and Satellites list/detail page. Existing
encrypted bridge, mono microphone PCM, Wyoming, shared coordinator, FLAC/HTTP response and
announcement playback are preserved. Timers now use SatelliteManager.AnnounceAsync.

Wake-word validation covers reported models, active count, drift and readback. Firmware values
remain read-only. Ownership stays Unknown until device voice activation confirms it; a short
error-log subscription detects explicit other-client conflict. Conflict is passive with manual
retry after release. Reconnect delay grows from 5 to 60 seconds. Diagnostic warning logs use
60-second leases, bounded sanitized events, and explicit device log disable.

Duplicate starts and late audio/playback acknowledgments cannot replace/finish another session.
Cancellation now sends a terminal result to release bridge busy state and RUN_END to reset
hardware feedback; bridge shutdown also ends feedback while the native connection is available.
Synthesis failures retain completed text and now report tts-failed separately from playback-failed.
Audio objects have opaque identifiers, count/size bounds, 2-minute TTL and periodic cleanup.

Local validation: 63 unit tests, 8 C# integration tests and 9 isolated adapter tests pass (80 total).
Tests cover exclusive ownership conflict/recovery, wake proof, model read/update, normalized mask
125, multi-channel metadata, announcement completion when music resumes, playback failure,
cancellation/next-session independence, duplicate/late events, persistence/drift, unsupported
actions and redacted events. JavaScript syntax checks and git diff --check pass. The actual
local browser renders list/detail and disables offline unsupported playback controls.

During baseline live inspection, a wake activation reached Assister microphone/STT capture,
then cancelled after 12.3 seconds without transcript. The user reported LEDs remaining active
after cancellation; the old bridge had no terminal cancellation acknowledgment. A targeted
Dockhand bridge restart completed to clear that state. This is evidence of the old deployment,
not verification of the new reset code. New physical wake/playback, wake-word changes, HA entity
disable/media coexistence, conflict/reboot and LED-reset acceptance remain pending. See the
acceptance ledger in docs/satellite-architecture.md. No Milestone 9 work was added.

Deployment follow-up: revision 5c4880c was built and deployed through Dockhand with credentials
and mounts preserved. On Home Assistant 2026.9.4, disabling only the ESPHome Assist Satellite
entity before enabling/reloading its ESPHome entry retains normal entities and media_player.
Both Native API clients connected; an actual Okay Nabu activation confirmed Assister ownership.
The user heard the intentional Home Assistant media test. Assister's overlapping announcement
completion timed out, so duck/resume and successful announcement acceptance are NOT established.
The installed ESPHome 2026.5.2 firmware reports no configurable wake-word models (maximum zero),
despite physical wake detection. Runtime model changes are therefore unavailable on this firmware.
Follow-up fix uses native announcement acknowledgment after proven voice ownership, retains the
observed wake word across button activations, and disables unavailable wake configuration.
Validation: 71 C# tests and 11 adapter tests pass (82 total). Physical follow-up remains pending.
Revision ed8d918 deployed through Dockhand: both running image revision labels match the exact
commit; /health is Healthy, satellite is Online and playback IDLE. Environment fingerprints and
/data volume match pre-deployment values. No overlapping test audio is being generated while
awaiting the user's next physical request. This is readiness evidence, not a successful spoken
request or LED-reset acceptance.
Live request after ed8d918: trace 9e2f69f3-f9f0-4a03-83a8-30012d282ccc completed successfully
at 01:47 local. Transcript "What time is it?" traversed STT, shared coordinator/LLM, TTS,
FLAC HTTP delivery and native device playback acknowledgment. Total 9.642 seconds; STT 3.788,
LLM 0.711, TTS 0.493, device playback 4.073. Runtime returned playback IDLE, no active session,
no error, with voice ownership OwnedByAssister. The user confirmed that the LED responded
correctly and the audible reply was accurate. Successful request/playback/LED completion is
physically verified. Cancellation LED cleanup is a separate check; deterministic brightness,
media duck/resume, conflict and reboot remain pending.

## Satellite diagnostics and hardening without device interaction

Implemented and tested locally after the physical reply confirmation: request traces retain
activation/wake word, provider arrival timestamp, transport/session identity and dispatch
latency. Microphone traces include first audio arrival and source-channel metadata; bounded
satellite microphone/playback events carry request trace IDs. Ownership/media events include
meaningful observed values, and the satellite UI links correlated events directly to traces.
The UI explains unavailable runtime wake-word configuration. Terminal exception results now
include their transport session ID; repeated playback-start events are ignored.

A new in-process gRPC test disconnects during capture, verifies cancellation and session
cleanup, reconnects and verifies refreshed capabilities/unknown ownership. It also verifies
secret redaction in activation traces, event history and the satellite API. A fake adapter test
verifies retry delays 5/10/20/40/60/60 seconds and that cancellation stops retries. Strengthened
existing transport tests verify ordered activation stages, durations, request/event correlation,
and duplicate playback-start suppression. Validation: 63 unit tests, 9 C# integration tests
and 12 adapter tests pass (84 total), JavaScript syntax and git diff --check pass.
No device playback, ownership changes, restarts or physical tests were performed for this
increment. These changes are not deployed. A final read-only image check found Assister at
f47804f (the separately committed timing-bar UI work) and the bridge at ed8d918; both were preserved.

## Forked EchoMuse external voice integration

Implemented native C# external voice v1 provider for the user's deployed fork: one authenticated
controller WebSocket, authenticated approved-device inventory, persistent logical EchoMuse
satellites, independent bounded turn queues and exact device/session correlation. It uses the
existing Wyoming STT/TTS and shared coordinator, respects controller endpointing, suppresses
no-speech responses, cancels matching work and refreshes inventory/re-authenticates on reconnect.
Standalone announcements/stop use request/device pairs through SatelliteManager. Output is
opaque device-reachable 48 kHz mono PCM WAV, retained through acknowledged playback and then
removed. Configuration credentials remain outside Git. Runtime writes not yet verified through
the REST API remain unsupported; normal observed volume/mute/wake information is displayed.

Local validation: 69 unit tests and 10 C# integration tests pass. New tests cover shared-pipeline
voice delivery, stale/wrong IDs, cancellation/no speech, distinct standalone playback, disconnect,
invalid audio, and a real in-process authenticated WebSocket multiplexing two devices with the
same session ID. Existing 12 bridge adapter tests remain applicable (91 total). Live encrypted
HA Voice transport is preserved. At this implementation checkpoint deployment and physical
EchoMuse acceptance were pending; the subsequent verified results are recorded below.

EchoMuse deployment verified: Assister image revision a784345 is running through Dockhand;
HA Voice bridge image is unchanged at ed8d918. Non-EchoMuse environment fingerprints and all
mounts match the pre-deployment snapshot. Dockhand's cached Compose definition required adding
the three provider settings; normal enable/user settings are in the existing environment file,
while the password is a masked Dockhand secret value. No credentials were committed.
Authenticated external WebSocket hello and approved inventory succeeded. Kitchen and MBedroom
are online and OwnedByAssister; Kitchen remains muted, MBedroom unmuted. Restart during image
update released/reacquired the single backend connection successfully. /health is Healthy.

The first speaker test exposed integer multiplication overflow while resampling longer TTS;
a784345 fixes it and adds a five-second duration/sample-value regression test. Validation now
passes 70 unit, 10 C# integration and 12 bridge adapter tests (92 total). The repeated live
MBedroom announcement returned HTTP 200 in 3.565 seconds with controller play_started and
play_finished acknowledgment, then returned output to idle with zero active sessions. The
controller fetched Assister's opaque HTTP WAV directly. At that point, audible confirmation and
actual EchoMuse wake/microphone → shared routing → reply were pending; see acceptance below.

HA Voice was already unreachable before this deployment (bridge logs at 15:53 UTC onward show
Native API network unreachable; app deployment began later). Its configuration, image and
volume were preserved. No HA integrations, device mute states or controller firmware were changed.

Live MBedroom wake/request verified on 2026-10-04 at 12:24:57 EDT: device-reported
`hey_jarvis_v0.1` activation, 16 kHz mono microphone capture, Wyoming STT transcript
"What time is it?", shared coordinator language-model response "It is 12:25 PM EDT.",
Wyoming TTS, opaque HTTP WAV delivery and matching controller playback completion all
succeeded. Trace `8f213ddb-ee7b-456d-b23c-6757a19087df` took 8.348 seconds including
capture and playback; post-input STT finalization was 1.044 seconds, model generation
0.544 seconds and TTS 0.305 seconds. Runtime returned to Complete/idle with no active
voice session or error. The user explicitly confirmed hearing the reply and LEDs returning
to idle afterward. This completes the initial MBedroom physical wake/request/reply acceptance.
Deterministic HA control, physical cancellation and media coexistence remain acceptance work.

Reboot/reconnect verification: the user identified the spinning-LED startup issue as line
endings in the EchoMuse fork scripts, with no Assister fix required. Assister recorded the
MBedroom disconnect at 12:26:35 EDT and reconnect at 12:48:20 EDT on 2026-10-04. A subsequent
voice request at 13:09:37 EDT completed microphone/STT/shared routing/TTS/playback in 7.677
seconds without errors (trace `0d56b136-3c42-41d2-a86f-2ba10876a780`). Live verification
found Online, OwnedByAssister, observed firmware v2.17.0, idle output and no active session
or last error; Assister health is Healthy. Re-ran all 70 unit and 10 C# integration tests:
80 passed. Reconnect and post-reconnect voice processing are verified; this reboot occurred
outside an active request, so mid-request disconnect acceptance remains separate.

## Verified-control correction - October 4, 2026

The live MBedroom trace ae373758-6d2c-450d-82f6-a4fe27c3fefe transcribed
"Set living room light to 100." but neither matched a direct intent nor selected ha_control.
The model searched/read entities and invented successful control without any service call.
The living-room light group also lacks an HA area assignment.

Implemented: bare light brightness numbers and turn-to-percent direct commands; full named
entity resolution before inferred room filtering; imperative LLM control selection; strongest
search matches with equal-score ambiguity retained; compact brightness/capability data; and
code enforcement that LLM control replies require a successful ha_control result. Failed or
missing control cannot become a successful model response. The shared HA action client now
reads back power/brightness for targets and nested light-group members within a bounded timeout,
without retrying mutations. Both direct and LLM paths use this confirmation.

Local validation: 81 unit and 10 integration tests pass (91 C# tests). Regression coverage includes
the exact transcript, unnamed-area light group, missing/rejected LLM control, read-only tool
selection, ranked search ambiguity and accepted-service/no-state-change behavior. The C# probe
adds --controls --light to verify direct and LLM actions, matching tool traces, independent HA
state/member reads and cache delivery, with durable original-state backup and restoration.
Deployment and live control verification are pending at this implementation checkpoint.

First deployment/live check: exact bare-number request and direct off/on/50%/100% controls
passed independent HA state/cache checks. The LLM still emitted prose without using offered
tools; the new guard correctly returned failed, and the probe restored the original on/255
state. Follow-up requires search/control tool use until a confirmed mutation, then disables
further tool calls for the final reply. Control rounds offer only the relevant search/control
schemas, with search required before control is offered. Live revalidation remains pending.

Required-tool replay isolated a model/history interaction: repeated direct-control confirmation
phrases in the probe conversation caused the server to return HTTP 400 because the model did
not emit the required call. A fresh request succeeded, and replaying the same history with an
explicit current-request execution instruction produced ha_search. The control user message
now emphasizes that earlier confirmations are previous actions and that this request needs
new search/control execution. A phase-order/history regression test brings C# validation to
82 unit plus 10 integration tests (92 total). No model service was modified.

Final live verification: application revision 7e7f08a is deployed through Dockhand and its
running image label matches 7e7f08aeb42d0d7d6c24886433b3b954b5c6f6bd. /health is Healthy.
All environment fingerprints and mounts match the pre-change snapshot. ESPHome bridge image
remains ed8d918. The --controls probe passed with zero failures against light.living_room_lights:
direct off/on/50% and the exact "Set living room light to 100." transcript; LLM "Dim Living Room
Lights to 40 percent", "Could you make Living Room Lights fully bright?", and "Could you switch
Living Room Lights off?". Each LLM request had exactly one successful matching ha_control trace.
Independent HA state/member reads and the subscribed cache confirmed every requested result.
Direct controls took 246-358 ms; LLM controls took 9.34-10.14 seconds including search/control
rounds and final reply. The original on/brightness-255 setting was restored and verified;
backup is /data/live-light-backup-20261004181316.json. Subscriber delivered 1834 events during
the run, including unrelated HA activity. 92 C# tests pass and git diff --check passes.
These checks use the shared text/voice coordinator through the test API; a new microphone/
spoken control request after this deployment has not yet been physically confirmed.

## October 4 parser corrections (local validation)

Brightness accepts at as well as to; the exact spoken kitchen transcript and LLM authorization path have regression coverage. Native timers accept duration-first wording such as Set a 30 minute timer, including named and hyphenated durations. All 203 tests pass (185 unit/component, 18 integration); git diff --check passes. User confirmed spoken brightness, clarification/follow-ups and cancellation/recovery checks. Production timer creation and restart acceptance await deployment.


## October 5 native timer queries

Remaining-time questions, including How much left on the timer, use persisted Assister timers scoped to the requesting satellite. Named queries and bounded duplicate listings are supported; expired pending timers are reported honestly. 207 tests pass (189 unit/component, 18 integration). Live pre-deployment snapshot confirms two active unnamed EchoMuse timers from the interrupted and successful spoken attempts. Controller logs attribute the interrupted confirmation to wake-word barge-in followed by no-speech timeout.

## October 26 Client Token Management

- Added a Client tokens dashboard page alongside Devices, with administrator unlock/lock, create, one-time display/copy, rotate, owner reassignment and revoke/reissue controls. Matches the existing dashboard and preserves unrelated local device/group work.
- Administrator-only API uses the configured upload credential, checks browser Origin, and sets no-store responses. Client bearer tokens cannot manage credentials. Existing environment credentials remain effective until explicitly changed.
- Durable hash-only credential overrides in the data volume; generated tokens contain 256 random bits. Explicit revocations and rotations survive restart and override environment configuration. Reassignment preserves existing history ownership; credential changes disconnect pending device work. Existing streams recheck authentication/ownership.
- Full current-checkout suite passed: 524 unit/component tests and 70 integration tests, including three new management tests for authorization/origin, no-secret listings, separate phone/web registration, duplicate/invalid input, rotation/revocation across restart and owner/history isolation. Browser preview verified unlock, controls and layout using disposable local configuration. Screenshot: `.codex-local/client-tokens-preview.png` (no real credentials).
- Operational reference: `docs/client-tokens.md`. Production rollout evidence will be recorded separately.

### Client-management administrator separation

- Live verification found the existing configured web token equals the upload token. Management therefore now requires a dedicated `ClientManagement:AdminToken` or private `/data/client-management-admin-token.txt`; there is no upload-token fallback. Web/phone and APK upload credentials remain unchanged. The private admin file is not served by an HTTP endpoint.

### October 26 production rollout

- Final implementation commit `8e2e7457be9c1e26519b3cdaab3a477bc683a167` pushed to origin/main, built from an exact Git archive, synced and deployed through Dockhand stack 10 / environment 8. Running revision matches; image `sha256:a8cde014df6d86ff2aaac91397b3b8fd11ad262b0e4987b31dff35f6398c683e`; Healthy with zero restarts.
- Final isolated committed-source suite: 518 unit/component and 69 integration tests passed. Earlier isolated run had a pre-existing Home Assistant reconnect timing failure; the individual test and subsequent full final suite passed. Unrelated working-tree changes were neither committed nor deployed.
- Environment/mount fingerprints and bridge/controller container IDs match the pre-deploy snapshot. Existing web authentication remains valid. Live page HTTP 200; dedicated administrator can list/manage credentials; anonymous, existing web/upload and newly issued phone credentials receive HTTP 401 from management endpoints.
- Created the separately authenticated `pixel-8-pro` client under owner `gary`; its protocol request succeeds. Its token and the administrator token were saved outside the repositories in the user's private Codex directory and were not logged or placed in source. Server administrator file permissions verified as mode 0600, UID 1654. Existing web and upload tokens were preserved.
- Phone still needs its new bearer token entered in Android Settings and Save and connect. Physical phone registration as `pixel-8-pro` is not claimed yet. No Android rebuild or publication required.
- Local non-secret rollout snapshots and live screenshot: `.codex-local/client-token-deploy/`.

## November 13 runtime review

- Reviewed runtime architecture and project goals; detailed findings and next steps are in [runtime-review-2026-11-13.md](docs/runtime-review-2026-11-13.md).
- Implemented incremental HA entity snapshots, bounded independent queued announcements, read buffering for Wyoming, and a SQLite index for rich-client pending work.
- Added eleven regression tests. Validation passed: 634 unit/component, 78 integration, and 20 browser-script tests; `git diff --check` passed.
- Controlled Release microbenchmark with 1,000 entities: 1,000 event-plus-snapshot operations decreased from a median 941.28 ms to 3.85 ms; allocated bytes decreased from 1,074,792,040 to 8,840,040. This measures local cache work, not physical or end-to-end voice performance.
- Updated the roadmap to distinguish implemented reminder/Calendar features from remaining concurrency, recovery, extensibility, and physical acceptance work. Existing unrelated changes were preserved. This review performed no commit, deployment, or live device controls.

### November 13 review follow-ups

- Added conversation-lock serialization, database reload, and originating-run checks for playback completion. Added read-only observer retries with bounded backoff and cancellation.
- Bounded Calendar/OAuth responses and request lifetimes; isolated account refresh and concurrent Calendar/speaker work with independent database scopes and delivery limits.
- Added registered tool-selection contributors and typed announcement outcomes, retaining existing string wrappers.
- Added fourteen regression tests. Final validation: 645 unit/component tests, 81 integration tests, 20 browser-script tests, and git diff --check pass. See docs/runtime-followups-2026-11-13.md for contracts, measurements scope, and remaining work. No commit or deployment performed.
