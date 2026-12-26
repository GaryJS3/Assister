# Announcement importance

`POST /api/satellites/{id}/announcement` accepts `message` and optional `importance`:

| Importance | Playback |
| --- | --- |
| `notify` (default) | Existing announcement |
| `high-importance` | Three opening cues, speech, then one repeat, followed by goodbye |
| `acknowledge` | Announcement every 10 minutes until dismissed; request a 10-second acknowledgement window after playback |
| `alarm` | Three opening cues and speech; repeat 10 seconds after playback until dismissed |

The satellite Playback panel and `satellite_announce` tool accept the same levels.
Direct commands use a level after the verb, for example `announce alarm to Kitchen: Check the oven`.
The destination picker and deferred delivery preserve the importance.
Expired timers default to `alarm`. Reminders, including all-satellite broadcasts,
default to `acknowledge`. Each repeating occurrence keeps a durable deadline per speaker.

Short replies include “acknowledge”, “stop”, “heard you”, “thank you”, “got it” and “understood”.
A named command such as “dismiss the pasta timer” or “dismiss reminder take my vitamins”
requires a unique match on the same speaker. Names come from the timer or reminder record.
Matching ignores punctuation and capitalization. A generic acknowledgement dismisses
the currently playing or most recently played repeating alert on the receiving satellite.
The Stop endpoint also dismisses that occurrence. Each alert has its own repeat deadline.
An unacknowledged reminder does not block a timer or another reminder. Playback remains
serial per speaker. Overdue repeats run in deadline order, with alarms first on ties.
Dismissing a broadcast clears only that occurrence across its recipients.
“Snooze that for ten minutes” changes the repeat deadline on the current speaker.
“Snooze the pasta timer for two minutes” picks a unique named alert. Other speakers
keep their deadlines. Snooze leaves future scheduled occurrences unchanged.

## Restart recovery

The controller stores pending alarms and acknowledgement alerts in the `PendingAlerts`
table of `assister.db`. Rows contain the spoken text, alert name and type, delivery
identifiers, and next UTC deadline. The controller restores them before running the
schedulers. It opens a new listening window only after a new playback. The table
contains no microphone audio, playback session, or listening grant.

After a successful initial playback the controller saves the repeat and advances
the timer, single reminder, or broadcast recipient in one transaction. Dismissing
a broadcast deletes all its repeats and closes its offline retries in one transaction.
The next scheduled occurrence replaces the previous one. A crash before the first
transaction commits can still cause another playback. The existing in-memory
queue for deferred ad hoc announcements does not survive a restart.

An overdue repeat waits until the speaker is available. Delivery errors retry after
ten seconds. Acknowledgement or Stop removes the stored occurrence. Group notification
resolution removes that notification's repeat from the affected speaker.
The controller cannot recover alerts that were already ringing only in memory when
upgrading from an older build.

## Microphone integration

`IAcknowledgementListener` is the provider contract for opening the microphone after an
announcement. It must initiate a voice activation with no wake word, stop microphone input
at the requested deadline, and permit another activation within the remaining window after
unrelated speech. Assister accepts only acknowledgements and snooze requests during that window.
Unrelated speech cannot invoke the coordinator, tools, or home controls. Explicit wake-word
activations can still issue normal commands or acknowledgements.

EchoMuse implements this contract when its controller advertises `acknowledgementListening`
in the voice hello. Both the Assister adapter and EchoMuse controller must be updated.
After playback it opens the microphone for up to 10 seconds (`acknowledge`) or the 10-second
gap before an `alarm` repeats. Silence and unrelated speech start another capture within
the same deadline. An accepted acknowledgement ends the window; timeout, Stop, mute and
disconnect also close it and restore the ordinary wake-word stream. A new announcement
waits for the controller to confirm that the previous listening window has closed.

Each input carries an acknowledgement request ID. That input remains acknowledgement-only
even if its transcript arrives after the server's window expires or the alert was dismissed
elsewhere. Unrelated speech receives a terminal acknowledgement result without invoking
normal routing or setting the controller's global cancellation flag.

Older EchoMuse controllers and the ESPHome adapter retain wake-word acknowledgement
between playbacks, with `Acknowledgement microphone unavailable` in device diagnostics.
Announcements currently own playback exclusively, so a wake-word turn cannot interrupt
an announcement in progress. Physical microphone behavior still requires live validation.
