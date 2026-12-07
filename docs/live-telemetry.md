# Live telemetry

`LiveTelemetryListener` and `LiveTelemetryRegistry` provide an opt-in host API.
In Windows sharing settings, remote live telemetry defaults off. Saving the
checkbox persists consent and starts the listener on one eligible address;
the settings dialog shows the address and port when available. It starts again
on later app launches while consent remains enabled. Saving the unchecked
setting or closing the app stops it. A host using the API directly must obtain
consent before calling `Start` and pass the same registry to `SenderSession`
with its telemetry report worker. Cast retirement, replacement and listener
shutdown invalidate pinned sessions. Enabling a listener during an existing
cast does not attach to that cast.

An existing telemetry opt-in stays telemetry-only. The sharing settings provide
an explicit confirmation for broader access to structured session, recovery
and timing records if those become available later. Saving unrelated settings
does not grant that permission. The checkbox disables both permissions; changing
the broader permission restarts the listener and invalidates pinned sessions.
This permission does not implement or advertise rich-record access. If saving
an opt-out fails, the listener is stopped for the current run but the prior
saved choice can still apply after restart.

The listener is unauthenticated plaintext. Any reachable peer may read telemetry;
enable it only on a trusted network and never forward its port. It binds exactly
one verified private IPv4 address on an active interface reported as Ethernet or
Wi-Fi, never a wildcard address. VPN interfaces are not deliberately supported;
an interface's reported type does not prove that it is not virtual or VPN-backed.
It closes on observed network changes and does not automatically rebind;
save the enabled setting again or restart the app to retry. `Endpoint` supplies
the port; there is no UDP discovery.
Bytes already sent cannot be retracted. Received telemetry is bounded and
validated, but its peer-supplied values are untrusted.

Response initiation is fenced with consent and the pinned cast owner; revocation
or retirement before a write starts prevents that response. An already-started
write cannot be retracted. The app logs rate-limited diagnostic event categories,
not peer-provided text or addresses, for malformed input, I/O and deadline failures.

Automatic incident reports are queued to an owned, bounded storage worker after
the sender's actual producer joins and final telemetry sealing. Disk writes do
not retain the cast lifecycle or prevent a subsequent cast. Persistence failures
are observed by the storage owner, logged, and reported by the app; queued work
is not a durability guarantee. Explicit report reads and storage-worker disposal
still wait for the corresponding storage work.

Normal sender samples use compact immutable scalar checkpoints; diagnostic rows
and detail arrays are materialized at publication or first-context freeze.
Receiver payload progress captures numeric metadata, and queue accounting is
incremental rather than rescanned for each diagnostic update. Production playback
status notifications use bounded, nonblocking UI posting; ordered trace output
remains separate. These changes reduce producer work, not eliminate its cost:
atomic updates, brief ownership gates and causal evidence fences remain required,
and optional tracing can still affect timing.

Receiver causal checkpoints remain live during initial lane setup and native
construction. Pressure, failure or retirement of an existing generation freezes
the incident context; routine operation BEGIN observations do not freeze it.
An observed audio recovery COMPLETE records the existing wire lifecycle
transition; it is not qualified native-presented-source or acoustic evidence.

The v2 JSON-line endpoint supports `HELLO`, `LIVE_INSPECT`, `LIVE_FETCH` and
`PING`. It advertises `liveTelemetry:1`, **not** `pairedNextCast` or
`liveRecordProxy`. Only the latest sender/negotiated-receiver telemetry batch
is available; coverage flags do not claim structured records, complete live
summaries, or logs. Experimental active-cast liveSummary is not enabled.
Android's integrated Python collector negotiates `liveTelemetry:1` independently
of `pairedNextCast`, removing the previous HELLO-capability mismatch for
telemetry-only collection. This source-level match does not establish successful
live collection or compatibility of the separate paired-records path.
No Android/Windows interoperability or native playback performance has been
verified.

The separate paired next-cast collector remains a loopback-only prototype and
does not advertise `pairedNextCast`. Its START and FETCH context and
conservative sender loss watermarks passed the Android Python collector's
modeled armed, covered and frozen page/status parsers with empty records; that
is not paired-capture interoperability. An internal, unadvertised sender seam
negotiates the paired lane and requires READY before media; retirement allows
up to 250 ms for receiver terminal evidence. It is not connected to the app.
Completing the proxy requires sender record instrumentation, a consent-fenced
LAN host, Windows receiver-side paired support and end-to-end Android testing.
Armed native-HDR and experimental liveSummary casts are rejected by the seam.
This work does not enable experimental active-cast liveSummary.
