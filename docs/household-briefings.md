# Household questions and daily briefings

Ask “What's my day looking like?” or “Give me my morning briefing.” The controller reads the
current speaker's schedule and eligible household data. On-demand requests work with scheduled
delivery disabled. On Office, start a new topic with “Hey Jarvis.”

## Questions to try

| Say | Source or effect |
| --- | --- |
| “What lights are still on?” | Reporting Home Assistant lights. The answer warns if some lights are unavailable. |
| “Which rooms are warmer than 75 degrees?” | Configured room sensors, in the preferred unit unless the question specifies one. |
| “What was the maximum office temperature in the last hour?” | The configured Office sensor over the preceding 60 minutes. |
| “When was it the hottest in my office this week?” | Readings since Monday at local midnight. Ask about today for readings since local midnight. A value carried into the period has no verified peak time. |
| “Has the garage door been open for more than ten minutes?” | The configured door's current state and last change time. |
| “How much power did we use yesterday?” | Increase in the configured consumption meter for the local day. |
| “Compare electricity usage today with yesterday.” | Consumption through the same local time on both days. |
| “How much more solar did we generate this week than last week?” | Solar production from Monday through the same weekday and local time. |
| “Keep my morning briefing short.” | Save the shorter format here. Say “Keep my morning briefing detailed” to change it back. |
| “Use Celsius for temperatures.” | Save the unit here. “Use Fahrenheit for temperatures” and “Use default temperature units” are also supported. |

Preferences persist in `BriefingPreferences` per satellite or rich-client conversation route.
Anyone using that speaker shares its choice. Temperature preferences apply to direct current
sensor reads, room thresholds, configured room highs and lows, and briefings. Other historical and general model answers use
their existing units.

## Configuration

Create `household.json` in `Assister:DataPath` (normally `data`, or `/data` in the container).
Restart the controller after editing. Only `Briefings` and `NativeRooms` are loaded from this file.
Already configured keys, including environment variables, take priority. Omit unused sources.

```json
{
  "Briefings": {
    "Enabled": false,
    "Short": false,
    "Weather": true,
    "TemperatureUnit": "F",
    "Rooms": {
      "Office": "sensor.office_atc_office_temperature"
    },
    "SolarEntity": "sensor.invertermonitor_accumulated_solar_generation",
    "ConsumptionEntity": "sensor.example_total_energy_used",
    "GarageEntity": "cover.example_garage",
    "Schedules": {
      "echomuse-EXAMPLE": "08:00"
    }
  }
}
```

Replace the examples with actual entity IDs. Pick a speaker ID from `GET /api/satellites`.
Check the summary there on demand before setting `Enabled` to `true`. Each entry in
`Schedules` sets one daily time in 24-hour `HH:mm` format in `Assister:TimeZone`
(default `America/New_York`). Check who can hear that speaker before enabling speech.

- A configured room temperature sensor also breaks ties for direct questions such as
  “What's the temperature in the office?” when multiple temperature sensors are assigned
  to that room in Home Assistant. An ID from another room cannot break the tie.
- Use reported °C or °F room sensors and a cover or binary sensor where open means
  `open` or `on`. Weather uses the normal forecast tool and a forecast dated today.
  If several weather entities exist, set `Weather:EntityId` in the normal controller configuration.
- Choose **cumulative energy meters** in Wh, kWh or MWh. A current power reading in watts
  cannot answer a consumption question. Consumption requires an explicit source. Without a
  solar ID the lookup requires a unique matching accumulated solar generation sensor.
- Each history request covers at most seven days. A comparison uses two separate ranges.
  Yesterday runs between local midnights, including daylight saving changes. Today and this
  week compare elapsed portions. The controller checks entity, unit and counter increase
  through the read-only tool broker. A missing baseline, counter reset or ambiguous source
  leaves the affected result unverified. A verified current value can still be spoken if the
  comparison period is unavailable.

## Content and delivery

A detailed briefing includes up to four events and reminders in time order, today's forecast
when available, an open garage warning, up to three room readings and yesterday's solar production
when configured or discovered. Short mode gives one agenda item and omits rooms and solar.
Missing sources are identified when their checks fail.

Only active, unpaused reminders due later today for this destination are included.
Satellite briefings can include broadcasts. Rich-client conversations exclude those broadcasts.
Calendar entries require an enabled subscription with announcements addressed to the destination
and a nonempty notification policy. Rich clients must match both owner and client. The controller
checks up to eight calendars and ten events per calendar. Event titles and reminder text can
be spoken aloud.

The scheduler checks every 30 seconds, with up to four destinations in parallel. A busy or
unavailable speaker can be retried within five minutes of the scheduled time. Missed days
are skipped. Successful playback is recorded in `BriefingDeliveries` per speaker and local
day. A crash between playback and recording success can repeat the briefing within that window.
Setting `Enabled` to `false` and restarting disables the schedule.
