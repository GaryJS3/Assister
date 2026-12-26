# Offline request audit

Run the controller against an ordered export without starting the HTTP server or any
background services. This program uses a disposable database, an in-memory household
snapshot, a model stub and a simulated Home Assistant client. Every simulated control
is reported. The HTTP handler serves only supplied history and blocks other requests.
Never point the test at a live device or pass service credentials.

```powershell
dotnet run -c Release --project tools/Assister.RequestAudit -- ./private/history.jsonl ./private/home.json ./private/results.jsonl
```

Choose a new output filename. Keep input and output outside source control. The input
can contain private speech, responses and household information. Output includes run IDs,
entity IDs, possible tools and simulated actions. The tool omits transcripts and responses.

## Input

Produce one JSON object per line in the order turns were stored. Join `ConversationTurns.TraceId`,
`DiagnosticRuns.RunId` and `Interactions.RunId` case-insensitively. Include unmatched
rows from every store. Give unlinked items a unique source-specific ID. The audit rejects
duplicate IDs. Repeated commands in different runs remain distinct. Preserve historical
conversation IDs and satellite IDs. Use the diagnostic timestamp when available.
A conversation update timestamp is not a timestamp for every turn.

```json
{"id":"test-1","turn":1,"conv":"session-a","device":"test","area":"office","message":"Turn on the desk lamp","answer":"Done.","outcome":"succeeded","source":"voice","handler":"direct-intent"}
{"id":"test-2","turn":2,"conv":"session-a","device":"test","area":"office","message":"Turn it off","outcome":"succeeded"}
```

`id` and `outcome` are required. For dedicated host runs, also provide the recorded
`verified` and `routed` transcripts from VoiceRouting and an ISO 8601 `atUtc`.
The admission check assumes a valid grant and no concurrent playback. A rejected turn
still gets an independent controller-path check. An acknowledgement-only record never
enters the general coordinator. Recognition alone does not prove an alert was pending.
The controller uses the replay clock for schedules and current household questions.

The snapshot uses Home Assistant state and registry arrays. Include only fields needed
to resolve names, areas, values and capabilities. Optional `overrides` contains intent
definitions. Use `rooms` to supply the controller's configured room temperature choices.
Supply the deployment's `readOnlyAreas` and `readOnlyEntities` arrays in the fixture.
The harness does not load the server's settings. Include area inheritance and group
membership in the snapshot to exercise the same protections on resolved targets.
Optional `roomTemperature`, `outdoorTemperature` and `solarGeneration` are the dedicated
host's sensor IDs. Optional `history` is an array of Home Assistant history series in
timestamp order. Only supply data that covers the intervals being checked, including
the carried-in baseline. The tool cannot determine if the end of an export is complete.

```json
{
  "states": [{"entity_id":"light.desk","state":"off","attributes":{"friendly_name":"Desk lamp"}}],
  "entities": [{"entity_id":"light.desk","area_id":"office"}],
  "devices": [],
  "areas": [{"area_id":"office","name":"Office"}],
  "timeZone": "America/New_York"
}
```

## Reading results

Use the same input and snapshot for both versions. Compare by ID, then inspect changes
to `category`, `handledBy`, `outcome`, `controls`, `entityIds` and the Office decision.
A different result can be intentional, for example correcting a missing timer outcome.
A matching result can still be wrong. Verify the requested devices, action and amount.

`model-required` and `name-recovery-required` show where inference is needed. Responses
from this tool cannot establish model quality. The replay has no original pending timers,
alerts, client attachments, speakers, calendar credentials or physical microphone.
Commands requiring those inputs need separate checks. The process returns nonzero
on an unexpected replay exception. Expected differences are left for review.

For a regex timeout the error row includes the application method when available,
the timeout in milliseconds and the input length. It omits the input and pattern.
Investigate the affected stage, then replay from a clean store. Retrying only the
failed turn could reuse state changed before the exception.

## Review answers for possible false successes

Use `--review` with the history and a **scored** response export. This pass
reads files only. It never starts the controller, calls a provider or executes
an action. The default replay above uses a model stub and omits response text,
so it cannot stand in for a scored model run.

```powershell
dotnet run -c Release --project tools/Assister.RequestAudit -- --review ./private/history.jsonl ./private/replies.jsonl ./private/findings.jsonl
```

Include one row per run in both files. The reviewer matches IDs without regard
to case and rejects missing, extra or duplicate IDs. History rows must include
`id` and the original `message`. Scored rows should look like this example.

```json
{"id":"test-1","outcome":"succeeded","category":"model","handledBy":"language-model","response":"The lamp is off. Would you like me to switch it on?","blocked":false,"controls":[],"toolsUsed":["ha_get_state"]}
```

Use `controls` for simulated executions and `toolsUsed` for calls made in this
turn. A requested control without an execution still warrants review. Include
`blocked` even when false. Keep unscored, acknowledgement and no-text rows
in the export so the counts reconcile.

Each finding contains only the run ID, disposition, reason and signal names.
Keep the file private because the IDs link to household history. The review
never changes recorded or replayed outcomes.

| Disposition | Interpretation |
| --- | --- |
| `review` | Inspect the answer and trace. A blocked provider on a success, missing evidence or an unsupported completion claim takes priority over conversational wording. |
| `explained` | The request or a corresponding tool call explains the wording, such as a greeting, a history quotation or an optional offer after a state read. |
| `no-signal` | No applicable warning was detected. This does not verify factual accuracy. |
| `not-success` | The replay already reported a different outcome. |
| `skipped` | The record lacks speech or belongs to the acknowledgement channel. |
| `unscored` | The replay could not provide a model answer or failed. Restore the missing dependency and replay the affected conversation. |

Exit code 1 indicates unscored rows, including controller fallbacks for
unavailable or invalid model replies. Exit code 2 indicates invalid inputs
or a file error. Review flags alone leave the exit code at zero. To measure a
rule change, score the same responses with both versions before comparing a
new model run. Wording can vary between runs.
