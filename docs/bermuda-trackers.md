# Finding belongings and ringing phones

| Say | What happens |
| --- | --- |
| “Where are Gary's keys?” | Assister reads the Bermuda location. Keys and other tags stay silent. |
| “Find Gary's phone” | Assister looks up the Pixel 8 and suggests a ring command when the app is available. |
| “Ring it” | Immediately after a supported phone lookup, Assister alerts that phone. |
| “Ring my phone” | Assister asks which phone to alert. Reply with a name such as “Meg's phone”. |
| “Ring Gary's Fold” | Assister alerts the Fold even if Bermuda has no current area. |

## Phone alerts

“Ring”, “ping” and “make … ring” use the state-changing **Ring a phone** intent. Location questions alone never send alerts. An explicit ring request sends a single high-priority spoken message through the Android Companion app. Its [maximum-volume alarm stream](https://companion.home-assistant.io/docs/notifications/critical-notifications/#text-to-speech-alarm-stream-max-volume) temporarily raises alarm volume and restores it after speaking. Assister leaves ringer mode alone. The message expires immediately if it cannot be delivered. A successful reply confirms that Home Assistant accepted the request. Playback depends on the phone's connectivity, permissions and speech engine.

The phone list is in [appsettings.json](../src/Assister/appsettings.json) under `HomeAssistant:Phones`. Each key is the suffix shared by the default `notify.<key>` mobile app entity and the `notify.mobile_app_<key>` action. Each entry supplies a spoken `Name`, optional `Aliases` and a Bermuda `Tracker` device name or Area sensor ID. Verify both Home Assistant identifiers before adding a phone. The app entity is subject to the same read-only entity and area settings as other device controls.

| Spoken name | App key | Bermuda device |
| --- | --- | --- |
| Gary's phone | `garyspixels8` | `Garys Phone` |
| Gary's Fold | `garysfolds` | `GarysFolds-Tracking` |
| Meg's phone | `megsphone` | `MegsPhone-Tracking` |

Use the intent workbench to inspect a ring request without sending it. The direct location response and the read-only tracker tool expose `RingCommand` for eligible phones. The follow-up uses the phone selected by the controller on the preceding turn. A model response cannot select a phone.

## Location readings

Ask “where are Gary's keys?”, “where is Meg's phone?”, “find Gary's keys”, or “locate Meg's phone”. The built-in Locate Bermuda tracker intent is read-only and can be given additional phrases in the intent workbench. The AI also has the read-only `ha_locate_tracker` tool for location questions and conversational requests.

Trackers come from the existing Home Assistant connection. Matching uses Bermuda Area sensors, device names, entity names, aliases, or exact entity IDs; apostrophes in possessives are optional. Give each tracker a distinct device name or alias. Multiple matches require clarification, regardless of the requesting satellite's room.

Last seen location is included only when no current location is available, in both direct responses and AI tool results. The current location is the Area sensor's state, never its assigned Home Assistant area. The Area Last Seen sensor is paired using its registry device ID, so renamed entity IDs work. Enable Bermuda's optional Area Last Seen entity for each tracked device to retain its last area. Missing or unavailable readings are reported explicitly.

Responses say “Last updated about 5 minutes ago” using Home Assistant's `last_updated` timestamp from the sensor supplying the location: Area when the current location is known, or Area Last Seen when falling back to the retained location. Tool results expose `LastUpdatedAt` and `LastUpdatedSecondsAgo`. Missing, invalid or future update timestamps are reported as unavailable. This is a sensor update time, not a Bluetooth detection time; `last_changed` and `last_seen` are not used. Sensor unavailability is reported separately from loss of area visibility. A disconnected Home Assistant cache is not used to report a current location.

Upstream entity contracts: [Bermuda sensors](https://github.com/agittins/bermuda/blob/main/custom_components/bermuda/sensor.py) and [device trackers](https://github.com/agittins/bermuda/blob/main/custom_components/bermuda/device_tracker.py).
