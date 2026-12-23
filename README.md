# Assister

Google Calendar service accounts, calendar subscriptions, event management with confirmed deletion,
and satellite announcements for configured event notifications are available from **Calendars**
in the dashboard. See [Google Calendar setup and behavior](docs/google-calendars.md).

Client APK/EXE releases are hosted at `/releases.html`, with authenticated uploads,
public downloads and C# update helpers. See [client update host](docs/client-updates.md).

Local voice orchestration in C# and .NET 10. Deterministic intents precede LLM routing; Home Assistant tools are always available on the LLM path, with entity data retrieved on demand.

## Current implementation

Voice development follows the [RealTime architecture plan](docs/realtime-pipeline.md) and [progress log](docs/realtime-progress.md). TurnBased remains the default for managed transports. The [Office RealTime assistant](docs/office-assistant.md) has a dedicated, explicitly enabled device host and can perform real actions.

For historical deployment checkpoints, see [progress.md](progress.md) and the
[S1 live deployment results](docs/voice-s1-deployment.md). The November 13 review did not inspect the running revision.
The current checkout has 726 passing .NET tests (645 unit/component, 81 integration), plus 20 browser-script tests;
these local results do not establish the deployed revision. The [runtime review](docs/runtime-review-2026-11-13.md)
records cache, queue, Wyoming and database improvements and measurements. The [follow-up implementation](docs/runtime-followups-2026-11-13.md) covers conversation/playback locking, observer recovery, Calendar isolation, and module extension points.
Daily/weekly reminders support native voice/text
creation, dashboard CRUD, and gated AI create/get/edit/cancel tools. Live model operations
and persisted state were verified; physical reminder announcements remain unverified.
See [reminder reference](docs/reminders.md) for behavior, API/tool contracts, source pointers,
limitations, and deployment evidence. Environment/data were preserved; only Assister was
updated. See [progress.md](progress.md) for historical verification.

Milestone 1 is implemented and deployed: ASP.NET Core, EF Core SQLite startup migrations, structured console logs, health/status endpoints, Docker packaging, and persistence/API tests.

Milestone 2 includes native C# Wyoming framing, bounded message parsing, describe/info capability checks, STT and streaming audio TTS providers, and fake TCP-server tests. The providers are wired into the shared voice pipeline.

Home Assistant has a persistent authenticated connection, state subscriptions, registry/area joins, and reconnecting cache. Direct intents support light/switch on/off, light brightness and cached temperature/state queries through a shared request coordinator. Ambiguous targets require clarification; stale HA connectivity blocks actions. Unmatched requests use a bounded LLM loop with Home Assistant search, state, history, control and weather tools always offered. General knowledge questions can be answered without tools; memory writes and deletion still require explicit authorization. Conversations, timers, FTS memory and compact tool audit records persist in SQLite. See PROJECT.md for the acceptance criteria.

An injectable native C# `ILanguageModel` client supports OpenAI-compatible completions, SSE text streaming and function-call assembly. The broker validates fixed schemas, selected tools, timeouts and result sizes. HA tools provide compact search/state, conservative light/switch control and filtered numeric history summaries. History is limited to seven days and a configurable 16 MiB upstream response (`HomeAssistant__HistoryMaxResponseMiB`, clamped to 1–64); summaries identify sample means rather than time-weighted means. The loop permits at most eight iterations and four calls per iteration; repeated controls of the same target are blocked. Current-request action and target authorization is enforced in code, and batch controls validate every target before execution. Structured device references and action receipts persist across follow-ups; see [device-interactions.md](docs/device-interactions.md) for the audit and policy. Direct intents do not call the model. Wire-format behavior follows the [official function-calling documentation](https://developers.openai.com/api/docs/guides/function-calling).

Configure `LanguageModel:BaseUrl` (including `/v1`), `Model` and optional `ApiKey`. Optional `Temperature`, `MaxTokens` and `TimeoutSeconds` default to 0.2, 500 and 30; tokens are capped at 4096 and timeout at 120 seconds. Each request/response is limited to 256 KiB, with at most 64 messages and 16 tools. Streaming requires a finish reason and `[DONE]`; truncated or filtered responses fail explicitly. Tool arguments remain untrusted strings for broker validation.

The **AI server** management page (`/ai-server.html`) edits these connection and generation settings, including optional thinking mode. Changes apply to subsequent requests without restarting. Saved values override environment variables and application configuration and persist in `language-model-settings.json` under `Assister:DataPath` (default `data`). This file includes the API key when configured; protect the data directory and restrict access to the management UI. The UI never reads back the key: leave its field blank to preserve it, enter a replacement, or select the removal checkbox. “Server default” omits the thinking extension. To return to environment/application settings, stop Assister, remove this settings file, and restart.

## Text requests

`POST /api/test/message` accepts `message`, `satelliteId` (defaults to `test`), `area` and optional `conversationId`:

```json
{
  "message": "set the kitchen lights to 50 percent",
  "satelliteId": "test",
  "area": "kitchen",
  "conversationId": null
}
```

Try `turn the kitchen light off`, `what is the temperature in the office` or `what is the state of light.desk`. An explicitly plural area request targets all matching lights in that area (up to 64); a singular request with several candidates asks for clarification. Brightness must be 0–100 percent; zero turns the light off. Unsupported brightness devices are rejected.

Brightness requests also support `set A and B to 40 percent`, including `Can you set both
the living room light and kitchen light to 100?`. Up to eight target phrases resolve
independently, with at most 64 distinct entities. Every phrase must resolve before a control
is sent; missing or ambiguous targets prevent the entire command. A matching full device name
containing `and` takes precedence over list interpretation.

Responses include `response`, `handledBy`, `outcome`, resolved `entityIds`, confidence, trace ID and total duration. Invalid requests return HTTP 400. Requests continue a conversation only from the same device within 30 seconds of the previous response finishing. Explicit conversation IDs do not bypass expiry; newConversation always starts fresh. Voice playback completion and rich-client playback acknowledgements refresh the completion time. Prompts include up to twelve recent turns from the active conversation within a 12,000-character budget. Unrelated conversations and accumulated topic summaries are not injected. The read-only chat_history tool retrieves prior turns from that conversation on demand, with a bounded result and device isolation. New conversations cannot read earlier conversations through this tool. Retrieved replies are untrusted recollections, not current measurements or action authorization. Raw tool results are never persisted as conversational turns. Unknown and cross-satellite conversation IDs are rejected.

`set a tea timer for 5 minutes` and `cancel the tea timer` use native persisted timers without the LLM. Up to twenty timers per satellite are supported, from one second to 24 hours. Expired timers wait for a connected, idle satellite; announcement delivery is at least once, so a crash immediately after playback can repeat it. The memory tools store short facts on explicit remember requests, search SQLite FTS5 for relevant facts, and delete on explicit forget requests. Tool audits retain the most recent 5,000 metadata entries, excluding raw arguments/results and credentials.

Future weather requests use Home Assistant's `weather.get_forecasts` service. Current weather uses local weather station sensor state; past weather and observed highs/lows use sensor history. “Today” without a future qualifier means observations. The forecast tool is offered only for future requests, with an additional broker guard against using it for observations. Set `WEATHER_ENTITY_ID` if several forecast providers exist; a sole available provider is selected automatically. Unsupported night/hourly forecasts fail explicitly rather than inventing data.

`GET /api/homeassistant/entities?query=office&limit=10` returns a bounded cache search with names, areas and state values. `/api/status` reports connection status, freshness and received state-event counts. Entity, device and area registry events refresh cached metadata, including names, aliases and area assignments. A full state/service/registry snapshot reloads every 15 minutes and on reconnect. The main page's Home Assistant status card includes **Rebuild cache**, backed by `POST /api/homeassistant/cache/rebuild`; it waits for a full reload and reports failure if Home Assistant is unavailable. Incoming state events are preserved during reloads. Raw attributes and credentials are excluded. These development APIs are intended for the trusted local network; complex authentication is outside the MVP scope.

## Development

Latest MVP, timer/memory and streaming acceptance is recorded in [docs/mvp-acceptance.md](docs/mvp-acceptance.md), distinguishing local implementation, live module checks and physical acceptance.

Voice generation and sentence synthesis overlap by default. Set `Voice__StreamingEnabled=false` to restore buffered generation. Native Wyoming text streaming is negotiated when advertised, with ordinary sentence synthesis as a legacy fallback. Tool-capable rounds remain buffered until validated; final speech-only rounds can feed synthesis immediately. Installed EchoMuse/ESPHome transports still receive complete audio files, so physical early playback and wake-word barge-in remain open.

Rich-client browser speech now optionally streams ordered WAV segments while the
response is generated, with a combined retained recording for manual replay.
Old clients keep buffered playback. Set `Voice__RichStreamingEnabled=false` to
force that fallback. Local controlled long-reply tests reduced first audio
availability from 657 to 174 ms; this is not a production or physical-playback
measurement. See [S1 implementation and measurements](docs/voice-s1-rich-streaming.md).

Live service checks and their limits are recorded in [docs/service-validation.md](docs/service-validation.md). The C# `tools/Assister.ServiceProbe` CLI runs read-only dependency checks using the container environment, including a synthetic TTS-to-STT round trip and a short LLM completion. `--ha-only` narrows read-only checks. The explicit `--direct-intents --light light.authorized_entity` mode performs real controls and restores original member states/brightness; use it only with an authorized target.

Run `dotnet test Assister.sln` and `dotnet run --project src/Assister`.
The database defaults to `data/assister.db`. Environment variables override ASP.NET configuration. Never commit credentials.

## Docker / Dockhand

`ECHOMUSE_CONTROLLER_URL` reserves the EchoMuse controller address. Inspection of the installed controller confirmed its only voice backend is Home Assistant; it has no forwarding API for Assister. The initial physical target is HA Voice `0a587e`, using ESPHome Native API through the optional isolated bridge.

Integration settings are listed in `.env.example` and mapped in `compose.yaml`. Mark credentials as secret in Dockhand. To enable voice, set `COMPOSE_PROFILES=voice`, `SATELLITE_BRIDGE_ENABLED=true`, a random `SATELLITE_BRIDGE_TOKEN`, `ESPHOME_HOST`, `ESPHOME_ENCRYPTION_KEY`, `ESPHOME_SATELLITE_ID`, name/area and `ASSISTER_PUBLIC_URL` reachable from the device. The key is passed only to the bridge. The bridge uses encrypted ESPHome connections and a token-authenticated gRPC link on internal port 8082; it owns no intent, STT, LLM, conversation or timer logic. The C# pipeline uses bounded microphone queues and configurable energy VAD, then Wyoming STT, shared routing, Wyoming TTS and a short-lived WAV playback URL. STT failure never invokes routing; TTS failure preserves response text. Physical playback and cancellation still require device verification.

Compose configures Qwen/llama.cpp with `LLM_ENABLE_THINKING=false` and `LLM_MAX_TOKENS=1024` to avoid incomplete voice replies. The client extension is optional outside Compose: leave `LanguageModel:EnableThinking` unset for servers that do not support `chat_template_kwargs`. Before applying pending migrations to an existing database, startup creates an online SQLite backup next to it.

Build with `docker compose build`; start with `docker compose up -d`. The container runs as `app`, listens on 8080, and persists SQLite under `/data` in a named volume. Startup migrations run before serving requests. Run one replica. A framework-dependent C# service probe is also packaged under `/probe` in the application image. `--mvp-readonly` exercises temperature, comparative history and weather follow-up through text; it does not perform device controls or prove spoken acceptance.

Target: Dockhand **Automation (8)**, host `auto@10.44.0.33`. Git stack: https://github.com/GaryJS3/Assister, branch `main`, compose file `compose.yaml`. Set secrets through Dockhand environment overrides. STT, TTS, LLM and Home Assistant remain external.

`/health` checks the local database; `/api/status` reports Healthy when the database, Home Assistant connection/cache and all external component probes are healthy, Degraded while integrations are unconfigured/checking/unavailable, and Unavailable when the database connectivity check fails. Connected satellites are reported separately and are not required for text-only operation. Neither endpoint exposes configuration or secrets.

Rich-client history and audio have configurable retention, and attachment quotas count retained bytes rather than lifetime uploads. See [rich-client storage retention](docs/rich-client-protocol.md#storage-retention) for defaults and deletion behavior.

The initial live deployment publishes port **8081** because 8080 is occupied. Dockhand Git stack ID is **10**. The agent currently fails image builds with `mkdir /root/.docker: read-only file system`. Its build-on-deploy setting is temporarily disabled; images were built over SSH, with service creation performed by Dockhand. Future Git syncs alone will not rebuild the image until the agent configuration is repaired or an image is built separately.

## Troubleshooting dashboard

Satellite details include **Stop / cancel**, also available through `POST /api/satellites/{id}/stop`.
It cancels the active capture, routing, synthesis or Assister playback for that satellite, including
announcement synthesis. Spoken `stop`, `cancel`, `stop talking`, `stop speaking` and `cancel that`
(optionally prefixed with `please`) are deterministic and silent: they do not call the LLM or TTS.
Named timer cancellation still uses the timer handler. Spoken interruption requires a device that
can start a new microphone turn during playback; this change does not add continuous listening.
An explicitly stopped timer announcement is consumed rather than immediately retried. Cancellation
cannot undo a device command already accepted by Home Assistant. Physical stop/LED acceptance
for this increment remains pending.

The unauthenticated Operations page at `/` is a semantic pipeline debugger. Each voice activation or `/api/test/message` submission gets one explicit `RunId`, independent of the upstream HTTP/gRPC Activity. Voice session IDs and conversation IDs remain separate. `RequestResult.runId` identifies the interaction; `traceId` is a compatibility alias for existing clients and audit columns, not an infrastructure trace ID.

Run Explorer has search, source/outcome/handler filters, satellite/conversation/run ID filters, and quick filters. The selected run shows transcript/input, raw response, exact voice-formatted spoken response, identity/context, and a timing waterfall. Input, Routing, LLM / Tools and Output stages expose intent slots, selected entities and alternatives, tool selection reasons, collapsible numbered model rounds, model prompts, structured arguments/results, and playback acknowledgements. Tools are nested beneath the model round that requested them. PCM audio duration and post-audio STT finalization are separate; nested timings may overlap.

Debug Chat uses `/api/test/message` and the same `IRequestCoordinator` / `ConversationCoordinator` as voice, including direct intents, tool selection, LLM/tools, memory and timers. It omits microphone/STT/TTS/playback and still returns `spokenResponse`. The UI assigns a browser-session-specific satellite, keeps the returned conversation ID, supports explicit New Conversation, and links each reply to its exact run. Requests can execute real device commands. API clients can use `newConversation: true` to bypass automatic recent-conversation reuse.

`/api/diagnostics/runs` lists lightweight summaries. `/api/diagnostics/runs/{runId}` returns structured steps. Active runs stay in memory; completed bounded traces persist in `/data/diagnostics.db` (or the configured `Assister:DataPath`). Default retention is 1000 runs / 7 days. Configure `Diagnostics:MaxRuns` (1–1000), `RetentionDays` (1–30), `PersistHistory` (default true) and `CapturePayloads` (default true). Disabling payload capture omits detailed prompts/tool payloads while retaining run summaries and semantic metadata. Each run has at most 128 steps, payloads have a 32 KiB per-write and 128 KiB per-run detailed payload budget plus a separate 32 KiB semantic metadata budget, strings have a 4 KiB limit, and nested JSON is bounded. Truncation is explicit. Run Explorer includes input/output audio players. New satellite captures have a separate bounded WAV store (24 hours / 256 MiB by default); rich-client players reuse retained audio and require owner sign-in. See [trace audio](docs/trace-audio.md) for capture limits, access and expiry. Raw audio is kept out of diagnostic JSON. All diagnostic fields pass through centralized credential redaction and bounding before memory, API or SQLite storage.

`/api/diagnostics/health` combines live database connectivity, Home Assistant connection/cache status, connected satellites, and cached external probes. External probes run every 15 seconds with a three-second timeout: the LLM `/models` endpoint and Wyoming `describe` capabilities. LLM settings match the provider; speech uses `SpeechToText:Host` / `Port` (default 10300) and `TextToSpeech:Host` / `Port` (default 10200). Capability health does not prove successful inference, transcription or synthesis.

History tooling returns full-range numeric sample count, minimum, maximum, sum,
sample mean and median. `include_timestamps` defaults to true and adds
`minimum_at`/`maximum_at`; ties use the earliest timestamp. `top_count` and
`bottom_count` request ranked readings. `include_samples` enables chronological
pages with `sample_offset` and `sample_limit` (default 20). Set
`include_timestamps=false` for values only. Detailed readings are capped at 50
across all requested entities per call; statistics still cover the entire range.
Empty histories return zero samples and null extrema, mean and median. Home
Assistant's carried-in initial state is timestamped at range start, not its older
state-change time. Oversized upstream histories return
`history_response_too_large`, allowing narrower queries. The model-facing tool
result remains limited to 16 KiB independently of the upstream response cap.

Fan controls support on/off and percentage speed. Examples: “set the office fan
speed to 50%”, “set fan.office_fan to 50 percent”, and “what is the office fan set
to?”. Speed commands resolve fan entities and require the SET_SPEED capability
and advertised `fan.set_percentage` service. Controls read back power and speed
before confirming completion, including rounding to reported speed increments.
The model tool uses `action=set_fan_speed` and `speed_pct`, separately from light
brightness. Compact state exposes `supports_fan_speed`, `speed_pct` and
`percentage_step`; an absent speed stays unknown. The intent editor supports
`{target:fan}`, `{speed:percent}`, fixed fan speed and `{speed}` responses.
