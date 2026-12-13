# RedrainCast privacy

Public Windows and Android privacy policy:
https://redraincast.redrain.ccwu.cc/privacy/.
This document describes the Windows app; the public policy also explains
Android-specific permissions, storage and update checks.

RedrainCast sends screen/window content and optional output audio directly to a
receiver chosen by the user. It also receives screen/audio streams from peers
that can reach its listening port. Incoming casts are accepted automatically.

Use only on trusted local networks. Custom TCP screen/audio traffic and UDP
discovery are not authenticated or encrypted. Discovery multicasts this PC's
device name, control port, availability, instance identifier and displayed IP
addresses over IPv4 and IPv6 multicast on the local network. Discovered endpoints
expire independently after five seconds without a refreshed offer, measured
using monotonic elapsed time; expiry does not stop an active cast.
No account or cloud relay is used.
The app does not intentionally record media, upload telemetry or retain
screen/audio payloads. Runtime media dependencies do not introduce a cloud
service.

The normal source chooser is the Windows system capture picker; Windows manages
its local selection previews and consent UI. On runtimes without public native
source-handle getters, the compatibility chooser starts local, sampled previews
for at most six visible tiles, with one capture session at a time. Those previews
stop and release capture resources when the chooser closes, including Cancel,
incoming casts and app shutdown. The app never saves or sends thumbnails.
Selecting or confirming a source does not start sharing; **Send** starts the cast.

Sharing settings are stored under the current user's local application data
in `RedrainCast\settings.json`. Capture selections, connection targets and active
sessions are not persisted. The app keeps recent diagnostic entries in memory
and writes size-limited diagnostic files under the current user's local
application data in `RedrainCast\Logs`. Files rotate as they fill, and older
inactive log files are pruned when a new log starts. Diagnostics may contain
device/network addresses, capture/codec details, counters, errors and local file
paths, but not screen images or audio recordings. Logs remain local unless you
choose to share them; review and redact identifying information before sharing.
Explicit developer self-tests write reports only to a caller-specified path.

Normal outgoing casts also save a sender-local session metadata report
under `RedrainCast\telemetry-reports` when sender queue/proof/source-window
pressure is observed or startup, capture, receiver failure, watchdog expiry
or cleanup fails. Pressure alone is not labeled a failed cast. Casts without
observed pressure or retained failure save no automatic report.
One report per cast may have initial, post-trigger-window-closed and final
revisions; early teardown omits the window-closed revision. A bounded serial
storage worker replaces an older pending revision with the newer one. Report
finality describes the revision, not complete receiver evidence or cast success.
When a compatible receiver negotiates `sessionTelemetry`, reports can also
contain its bounded session metadata; otherwise receiver evidence is marked
unsupported. Missing or incomplete receiver evidence is not treated as complete.
Reports contain controlled numeric metadata: requested codec/FPS/bitrate,
source progress, encoded queue counts/bytes/span, write operations, recovery readiness/epochs, session start,
first pressure/failure, retained outcome and cleanup status. Receiver metadata
may include its reported build identity and receiver-side timing and recovery
observations. First-fault primitive checkpoints retain their original local
observation times; they are cached observations, not an atomic snapshot or
proof of a native hang.
The first failure, later cleanup failure and settled cast outcome remain
separate evidence. Write observations identify the operation and generation;
a stale completion cannot erase a newer in-flight operation. Failure origins
are controlled numeric labels, not arbitrary exception text.
Local publications use bounded 60-second rolling history, frozen first-trigger
context and 10-second post-trigger retention. Dropped/coalesced observations
and final omissions are counted. Missing observations are not inferred.
A recovery failure whose retirement cannot be verified marks sender cleanup
unknown; report finality does not imply complete endpoint evidence.
The app does not intentionally include media, device names, addresses,
credentials or arbitrary error text in reports. Receiver-supplied values are
untrusted and cannot be guaranteed to follow that policy.
The existing store limits each report to 2 MiB, keeps at most eight reports
for seven days, and enforces expiry when saving or accessing reports. Nothing
is uploaded. Settings → Advanced: session reports provides a summary,
user-selected Save export and Clear all reports. Clearing affects the private
report store, not copies previously exported by the user or diagnostic logs.

When receiving a cast, Windows sends bounded receiver session telemetry to a
sender that negotiates it, including build identity and timing and recovery
observations. The sender controls its own retention of that metadata.

Remote live telemetry is off by default. If enabled in sharing settings, the
app remembers that consent and opens an unauthenticated, unencrypted listener
on one eligible private network address. Any reachable peer can read current
sender and negotiated receiver telemetry while a cast is active. Enable it only
on trusted networks and do not forward the port. Disabling it or closing the
app closes the listener; network changes also close it until retried.

Existing telemetry consent does not grant access to structured diagnostic
records. The settings dialog offers a separate explicit confirmation of the
broader disclosure; saving it retains that permission alongside telemetry
consent. Structured records are not currently available from the listener.
Disabling remote live access revokes both permissions and closes the listener.
If saving the disabled setting fails, the listener is stopped for the current
run, but the previous saved setting may still apply after restart.

Explicitly enabled developer video traces (`REDRAIN_VIDEO_TRACE=1`) save bounded
local timestamp/counter/session metadata under `RedrainCast\Logs`.
They do not contain encoded or decoded media payloads and are disabled by
default. Trace files remain local; review identifiers before sharing them.

Receiving pauses while this app sends and automatically resumes when sending
ends. Closing the app normally stops listeners/capture and releases owned media
resources. No remote keyboard/mouse control is granted by receiving video.
