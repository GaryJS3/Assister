# Timer and reminder commands

The shared C# request coordinator handles these phrases directly. For an unrelated new topic on Office, say the wake phrase first.

| Say | Result |
| --- | --- |
| “Set a five minute pasta timer.” | Start a named timer on the requesting device. |
| “Add two minutes to the pasta timer.” | Extend the active deadline by two minutes. |
| “Take 30 seconds off my pasta timer.” | Shorten it if at least one second would remain. |
| “What timers are running?” then “Cancel the second one.” | Cancel the timer in the second position of the list you heard. |
| “Cancel timer.” then “The tea timer.” | If several timers are active, answer the clarification with the name or number. |
| “Remind me to take my medicine at eight.” then “PM.” | Create a one-time reminder after the time is clear. |
| “Remind me to stretch every day at eight.” then “AM.” | Start a daily reminder at 8 AM local time. |
| “Pause my morning reminders until Monday.” | Pause this device’s morning schedules until the next Monday at midnight. |
| “Pause reminder to stretch.” then later “Resume reminder to stretch.” | Pause and restore a single schedule by exact message or ID. |
| “Resume my reminders.” | Restore paused reminders for this device. |
| “Snooze that for ten minutes.” | Postpone the most recent repeating alert on the receiving speaker. |
| “Snooze the pasta timer for five minutes.” | Postpone one uniquely matching ringing timer. |

## Follow-ups

The controller stores a timer list or an unanswered AM/PM question in the current device conversation. Only the next turn may use it. The normal conversation lifetime applies, with a two-minute upper bound on these choices. A list by itself never authorizes cancellation. A bare selection answers a pending cancel or adjustment question. After a read-only list, include the action, for example “Cancel the second one.”

Timers are ordered by deadline and ID. A selection checks the original timer ID, device, deadline and status before writing. If that timer changed or finished, ask for the current list again. The adjusted time remaining must be between one second and 24 hours.

The handlers return explicit outcomes for success, clarification, invalid input and unavailable targets. The Office host uses the clarification window for questions, 15 seconds by default. The text API returns HTTP 400 for an invalid request. A failed action can still have a spoken explanation.

## Pausing and snoozing

The Reminders page has Pause and Resume buttons for individual schedules, including broadcasts. Spoken pause commands affect the originating speaker or rich-client conversation. Morning means 5 AM through 11:59 AM in each reminder’s time zone. Say “until tomorrow” or a weekday to restore automatically at midnight in the configured Assister time zone. Without an end date, resume manually.

Paused schedules survive restarts and count toward the existing quota. On resume, recurring reminders skip missed occurrences before the resume boundary. A one-time reminder that became due while paused remains due for delivery. Already-dispatched alerts can still play. Snooze or dismiss them separately.

Snooze applies to a repeating alert on the receiving speaker, for one second through 24 hours. Other speakers and the underlying schedule keep their deadlines. A new occurrence may supersede the old alert. See [announcement delivery](announcement-importance.md) for restart and acknowledgement behavior.
