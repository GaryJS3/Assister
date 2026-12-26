# Assister roadmap

Updated December 25, 2026. Follow the milestone order in [PROJECT.md](PROJECT.md). Use [progress.md](progress.md) for completed work.

## Next milestone — physical acceptance

The [December reliability review](docs/reliability-2026-12-25.md) tracks all ten work items.
The software is implemented locally. Start with Office before changing another room.

1. Back up the controller data and record the exact release and rollback pair. Check the migrated
   controller and dedicated host together. Verify a timer, a broadcast, a snooze across restart,
   and a named dismissal while another alert is pending.
2. Measure a long reply and follow-up, first useful speech and interruption on Office.
   Run the acoustic matrix in simulation. Resolve any residual speech, false cancellations,
   missed stops, stale replies or microphone grants before enabling another device.
3. Validate the selected household sensors and announcement destinations on demand.
   Keep scheduled [daily briefings](docs/household-briefings.md) opt-in.
4. Qualify Kitchen, then MBedroom, independently. Require local USB recovery, a verified backup,
   private capture, mute and disconnect checks, and playback and interruption measurements in each
   room. Both currently use TurnBased. Keep the previous transport available for rollback.

Use the [S0–S6 voice speedup plan](docs/voice-speedup-plan.md) for streaming/endpointing status.
Keep physical first-useful-audio timing and cancellation/coexistence acceptance separate from
server benchmarks. Active S3 and speculative S4 work still depend on their existing quality gates.
Continue migrating other modules to explicit outcomes and tool policies as needed. The
[November review](docs/runtime-review-2026-11-13.md) and [follow-ups](docs/runtime-followups-2026-11-13.md)
record the earlier performance baseline.

## Architectural rules

Use C#, .NET 10 and one ASP.NET Core application with logical modules. Use native C# for Wyoming and SQLite/EF Core for persistence. Prefer deterministic intents over LLM calls. Retrieve only relevant context and expose only relevant tools. Home Assistant remains an external automation/data platform. Separate voice sessions, conversations and trace IDs.

## Scheduling

See [spoken commands](docs/schedule-commands.md) for timer adjustments, clarification, snooze
and reminder pause/resume, [alert delivery](docs/announcement-importance.md) for recovery,
and the [reminder](docs/reminders.md) and [Calendar](docs/google-calendars.md) references for configuration.

## Historical reliability and latency checkpoint

The October 5 production checkpoint was `c48745f` (October 5): 207 tests pass. Assister was
redeployed with environment and data mounts preserved; EchoMuse and the bridge were unchanged.
Spoken office/kitchen/living-room power controls have trace evidence. The user confirmed
brightness, clarification/follow-ups and cancellation/recovery checks. Updated HA areas appear
in the live cache. Native timer creation and remaining-time queries work through the microphone.
Two active timers survived redeployment with their IDs and deadlines unchanged.

Next verify expiry announcements for those timers. Remaining checks include truthful partial
failure, scheduled cache refresh, controlled HA rename/area-event acceptance, media coexistence,
ownership recovery and device reboot. HA Voice remains offline.

Investigate playback wake interruption separately: the controller cancelled the timer confirmation
at threshold 0.10 on scores 0.277/0.118, then opened a no-speech turn. The installed default is
0.25; testing that value would reject this particular pair, but deliberate interruption still
needs physical acceptance. Keep services/settings unchanged during timer expiry observation.

Latency priorities are model round count, final-answer streaming and STT finalization. HA tool
execution is already fast in the inspected traces. Do not remove current-request authorization,
source requirements or tool-prose buffering to reduce latency. Office temperature routing changes
are deferred at the user's request. See [runtime review](docs/runtime-review-2026-10-05.md).

## Historical implementation checkpoints

The sections below preserve original milestone planning. Core milestones 5–8 and generation/TTS
overlap are deployed; references to local implementation or pending deployment below are historical,
not current next steps. Physical early playback and consolidated MVP acceptance remain incomplete.

### Earlier LLM and tool checkpoints

- HA and the initial direct intents are deployed and verified: fresh cache, area metadata, state events, office temperature and authorized light power/brightness/restoration all passed. Continue with milestone 5.
- The shared text coordinator, parser, resolver and action handlers are deployed and tested. Carry this coordinator forward into the voice path; add other controls only through intentional mappings and tests.
- Continue milestone 5: completion/streaming client and function-call assembly are implemented and fake-HTTP tested. Selected tools, validating broker and bounded loop are now implemented locally and connected to unmatched requests. Complete live validation. Keep direct intents independent of LLM availability.
- Recheck HA authentication after the user's credential rotation. Registry metadata now refreshes on registry events, reconnect, full snapshots every 15 minutes and manual rebuild.
## Original milestone deliverables (historical)

| Order | Deliverable | Acceptance checkpoint |
| --- | --- | --- |
| 4 follow-ups | Add other specified controls intentionally; validate deployment and carry direct routing into voice. | Shared coordinator remains deterministic and uncertain targets never silently execute. |
| 5 | OpenAI-compatible completion/streaming client, bounded tool loop, registry/broker/selector, schema validation and HA search/state/control/history tools. | Fake-client tests plus live completion, streaming and tool-call checks. Validate actions and bound history/results; no arbitrary URLs, SQL or shell execution. |
| 6 | SQLite conversations/turns/tool audit, satellite-aware continuity, context builder, summary and budget handling. | Follow-up uses the right conversation; independent satellites remain separate; old raw tool results stay out of prompts. |
| 7 | Expand the existing manager, isolated ESPHome bridge and authenticated gRPC boundary with persistent identity, normalized capabilities, exclusive voice ownership, runtime configuration, satellite UI and diagnostics. Inspect EchoMuse protocol before selecting an adapter. | Real wake/microphone → STT → shared routing → TTS → physical playback, with verified voice ownership and HA non-voice/media coexistence. TCP/Noise success alone is insufficient. |
| 8 | Native persisted timers and expiry notifications; memory store/search/delete using SQLite FTS. | Restart-safe timers, cancellation, satellite announcements and relevant-only memory retrieval. |
| 9 | LLM sentence streaming, Wyoming streaming-text synthesis, early playback and cancellation/barge-in where supported. | Measured time to first audio, stage durations and cancellation without corrupting the next session. |

## Cross-cutting work

### Milestone 7 incremental acceptance

1. Preserve the working pipeline; document exclusive voice ownership and inspect current contracts.
2. Add persistent logical devices and volatile observed state/capabilities; keep the bridge a protocol adapter.
3. Refresh metadata, capabilities/configuration and ownership on reconnect; bound backoff and event/log buffers.
4. Verify physical wake, microphone, shared routing and acknowledged HTTP audio playback on HA Voice 10.44.65.164.
5. Read/update device-supported wake-word IDs, honor limits, restore desired configuration and display drift.
6. Route timers/test announcements through SatelliteManager; verify duck/resume with HA media and Music Assistant.
7. Expose list/detail runtime configuration and firmware information; link satellite requests to bounded traces.
8. Test duplicate/late events, disconnect cleanup, changing capabilities, ownership conflict/recovery and redaction.
9. Verify the installed HA entity-disable procedure before claiming coexistence; keep the ESPHome integration.

The deployed satellite increment and remaining acceptance gaps are recorded in progress.md and
[satellite-architecture.md](docs/satellite-architecture.md). Streaming is tracked as a separate
increment. Firmware management, discovery and whole-home grouping remain outside this realignment.

- Wire speech configuration into runtime providers and make status report real connectivity/capability checks as integrations arrive.
- Add trace-correlated stage timings, bounded audit data and a recent-run diagnostics page.
- Keep the text and voice paths on the same coordinator. Retain response text on TTS failure; do not invoke the LLM on STT failure.
- Repair the Dockhand agent's build configuration, restore Git-backed rebuilds and verify revision, image, container and live readiness separately.
- Reuse the C# service probe after endpoint, credential, firewall or deployment changes. Do not log raw secret-bearing API responses.
- Host headroom rechecked: 45 GB free. Preserve other volumes and existing environment overrides during deployment.

## Final MVP verification

Complete all seven acceptance scenarios from PROJECT.md: direct light power/brightness, direct temperature query, bounded comparative history reasoning, conversation follow-up, deterministic controls with the LLM stopped, and exclusion of old raw tool results. These scenarios must ultimately pass through a real satellite. Weather follow-up requires a real weather data source/module; the LLM alone must not invent a forecast.

Do not add vector databases, distributed queues, MCP, arbitrary code execution, cloud sync or a plugin marketplace to this scope. Additional work should serve the specified reliability, latency, context-size and observability priorities.
