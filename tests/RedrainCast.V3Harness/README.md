# V4 modeled process harness (historical V3Harness directory name)

Test-only, not a shipping app or native playback test. It uses the actual Windows
sender/receiver cores, V4 TCP media lanes, synthetic H.264 parser inputs
and raw 48 kHz stereo PCM. The H.264 bytes are not a claim of decodable video.
The sender explicitly selects raw audio to match the modeled PCM source,
independently of the shipping sender's default audio codec.
Wire fixtures also advertise the mandatory V4 `audioRecoveryCommitRevision`.
The modeled receiver advertises video rotation when offered, admits rotation
flags and preserves them in packet events; it does not rotate or display pixels.
The receiver listens only on `127.0.0.1`; the sender connects only to
`127.0.0.1`. No device, discovery, deployment or port forwarding is performed.

On an ARM64 Windows host:

```powershell
dotnet build tests\RedrainCast.V3Harness\RedrainCast.V3Harness.csproj -p:Platform=ARM64 -r win-arm64
$dll = 'tests\RedrainCast.V3Harness\bin\ARM64\Debug\net10.0\win-arm64\RedrainCast.V3Harness.dll'
dotnet $dll receiver run-1 dual-track
dotnet $dll sender 12345 run-1 dual-track
```

The port above is an example; use the receiver's `ready.port`. Run the processes
with redirected stdin/stdout/stderr, drain both output streams concurrently, and
provide an external process/cleanup deadline and kill only the owned child if
it expires. A missing result or nonzero exit is failure. A 60-second internal
deadline requests cancellation; a 75-second hard deadline exits nonzero without
a result if production-core cleanup hangs. An output writer that cannot drain
within two seconds returns failure.

## NDJSON contract

Each stdout line is a UTF-8 object containing `event`, `runId`, and `scenario`.
`runId` is 1–64 ASCII letters, digits, `_` or `-`; scenarios are
`dual-track`, `telemetry-supported`, `telemetry-fallback`,
`telemetry-fault-strip-offer`, and `telemetry-no-ack`. `ready` identifies
`role`, `modeled: true`, `protocol: 4`, and, for the bound
receiver, `bindAddress: "127.0.0.1"` and the actual `port`. Sender `ready`
includes `connectAddress: "127.0.0.1"` and means the process is ready, not
that a connection was accepted. `sessionAccepted` is emitted separately after
the sender core validates session acceptance. The receiver emits `open` with
negotiated codecs and tracks.

Both roles' `ready` contain the actual process `runtimeVersion`,
`processArchitecture`, `runtimeDirectory`, and `hostfxrPath`. The latter is
the path of the already-loaded, uniquely identified `hostfxr.dll` in this
process, not a path guessed from environment variables or a newly loaded
library. The harness verifies the module and path are accessible and absolute
before binding or emitting `ready`; missing, ambiguous, inaccessible or
truncated evidence fails closed with `RuntimeEvidenceUnavailableException`,
nonzero exit and no `ready`. Runtime and host paths are intentionally included
in output. If they exceed the NDJSON limit, the run fails rather than truncating.
`REDRAINCAST_TEST_FORCE_HOSTFXR_UNAVAILABLE=1` is a test-only failure injection;
it cannot substitute or fabricate successful runtime evidence. Sender `ready`
also includes `telemetryWorkerEnabled`, a local configuration fact, not proof
that a peer received an offer or that telemetry was negotiated.

Inputs are UTF-8 newline-terminated JSON objects, at most 4096 bytes excluding
LF (a preceding CR counts). Invalid UTF-8 fails. Each command requires a unique
`id` of the same form as `runId`, with at most 1024 commands per process;
duplicates, unknown commands/properties, malformed lines, EOF and invalid
transitions fail the process. Commands:

* `{"id":"a","command":"fail","track":1}` explicitly arms a receiver-only
  modeled playback failure on the next presented packet for track 1 (video) or
  2 (audio). `armed` echoes the ID and track before the failure can occur. The affected V4 lane retires;
  when its replacement is configured, modeled output emits `recoveryHeld` and
  holds that track's reconfiguration. No fault is injected automatically.
* `{"id":"b","command":"release","track":1}` releases that held track;
  `ack` echoes ID, command and track before the held track can resume. A sibling track can progress while held.
* `{"id":"c","command":"stop"}` acknowledges then cancels the sender, causing
  its core to initiate STOP. Stop the receiver only after `sessionRetired`, so
  it does not initiate a crossed STOP. `ack` echoes ID and command.
* `{"id":"d","command":"cancel"}` aborts either role and returns a cancelled
  terminal status if cleanup succeeds. Cancellation is not a successful STOP
  handshake and is allowed while a session is active.

`source` events carry track, the original `ptsUs`, `payloadLength` and
`payloadSha256`. `config`, `packet`, and `injectedFailure` additionally carry
session, generation, positive lane incarnation and flags. All `ptsUs` fields, including `recoveryComplete`
and `recoveryKeyDecoded` proof events (which also carry track and generation),
are canonical decimal strings: source and packet PTS are unchanged, never
rebased or normalized. Hashes allow evidence matching without logging media bytes or media association
tokens. `state` contains only restricted local progress messages.
`playbackDisposed` and `sourceDisposed` report modeled resource cleanup.
`sessionEndSent` means the receiver core reported that it sent SESSION_END in
response to sender STOP; `sessionRetired` means its resources were released.

One `result` is queued after cleanup with `status` (`pass`, `fail`, or
`cancelled`), `completeness` (`complete`, `partial`, or `incomplete`),
`cleanup` (`complete`, `incomplete`, or `unknown`) and a sanitized `error`
or null. A passing sender is `partial` because it cannot prove SESSION_END
observation. A passing receiver is `complete` **only for this process's modeled
evidence**, not for the end-to-end or Android result. Failures and cancellation
are `incomplete`. Cleanup is `complete` only when owned modeled sources and
playback were disposed, receiver shutdown completed if created, and the sender
core returned successfully if started. A sender core exception with modeled
sources disposed is `unknown`; undisposed modeled resources or failed receiver
shutdown are `incomplete`. Cleanup does not attest to native resources.

Exit 0 requires `pass`, complete cleanup, an accepted sender session or
receiver-side SESSION_END send, both modeled source tracks (sender) or both
modeled output tracks (receiver), and an explicit stop command. `cancelled`
exits nonzero. Output lines are at most 4096
UTF-8 bytes excluding newline and use a 256-entry bounded queue. At most 4096
non-result events are admitted per process; exceeding the budget fails the run.
Queue overflow cancels the run and yields a nonzero exit, though a blocked/broken
stdout may prevent delivery of the failure result. No raw control messages,
payloads, tokens, arbitrary peer diagnostics, or exception messages are logged.

The legacy sender events/result do not prove local SESSION_END admission.
A successful sender result alone therefore does **not** prove that observation;
the parent must also check receiver-side `sessionEndSent` and treat sender-side
wire acknowledgement as unverified. Likewise, these events do not prove Android
interoperability or native media output.

## Test-only telemetry scenarios

Use the same CLI and commands with the scenarios above:

* Sender `telemetry-fallback` constructs the actual sender with `reports: null`
  and connects directly, without a proxy or telemetry worker. It is a genuine
  **sender no-offer** case, not a peer-decline test. Its direct local-write
  events are described below; peer receipt needs independent peer evidence.
* Receiver `telemetry-fallback` uses the real receiver with
  `enableSessionTelemetry: false`, directly without a proxy. With an offering
  sender this is genuine receiver decline: the validated HELLO offer contains
  the capability, while the written HELLO acknowledgement, validated
  SESSION_REQUEST and written SESSION_ACCEPT do not. Pair it with a `telemetry-supported` sender, not the
  sender `telemetry-fallback` no-offer case. The option defaults to enabled in
  production; only this harness scenario disables it.
* A `telemetry-supported` sender connects directly and has a report worker.
  The `telemetry-supported` receiver also listens directly, without a proxy.
  Both `telemetry-fault-strip-offer` and `telemetry-no-ack` use test-only
  loopback proxies; their senders have a report worker.
  `telemetry-fault-strip-offer` removes the incoming control HELLO offer at the
  receiver proxy; `telemetry-no-ack` removes the receiver HELLO acknowledgement.
  These latter cases are mutation/fault simulations, **not** genuine fallback.

Direct sender scenarios emit `directTelemetry` for successful local control
HELLO-offer and SESSION_REQUEST writes, using the actual serialized capability
field. `stage` is `helloOffer` or `sessionRequest`, `direction` is
`senderToReceiver`, `phase` is `writeCompleted`, and `provenance` is
`localGeneratedValidated`. `connectionOrdinal` correlates the control
connection within this cast; `localAtNs` is a local canonical decimal string,
not a cross-process clock. `fieldPresence`, `fieldType`, `outcome`, and
`selected` distinguish actual absence, supported and other typed outcomes.
`version`, `intervalMs`, and `maxBatchBytes` have associated `*State` fields;
unobserved values are null, not invented. These events do not prove peer
receipt, validation or consumption.

After sender RunAsync completes, including an exception, the harness retires
and drains the bounded observer and emits `directTelemetryEvidence` with the
narrow `senderControlWrites` scope, `producerFence: senderRunCompleted`,
retired/drained state, decimal-string drop counters, saturation and `complete`.
That legacy event describes only the two inline write hooks; the same observer
now also receives the inbound handshake hooks below. The fence does not cover
all runtime or native cleanup. Drops, invalid projections, saturation,
unexpected events, or output loss make the run fail.

### Direct sender inbound handshake evidence

This is a distinct schema, in addition to the unchanged `directTelemetry`
sender-write events. The dedicated sender observer has capacity 256; producers
never wait for it. `directSenderHandshake` objects have exactly `event`,
`schema`, `runId`, `scenario`, `localEndpoint`, `direction`, `stage`, `phase`,
`provenance`, `controlType`, `validation`, `issue`, `connectionOrdinal`,
`localAtNs`, `capability`. `schema` is
`redraincast.direct-sender-handshake.v1`, `localEndpoint` is `sender`, and
`direction` is `receiverToSender`. Parent owns process/PID association;
ordinal is a positive signed-64-bit JSON integer local to that sender cast,
not a wire ID. `localAtNs` is a nonnegative signed-64-bit canonical decimal
string, not a cross-process clock.

| stage | controlType | phase | provenance | validation | issue | capability |
|---|---|---|---|---|---|---|
| helloAck / sessionAccept | hello / sessionAccept, respectively | readCompleted | uninspectedWire | uninspected | none | null |
| helloAck / sessionAccept | hello / sessionAccept, respectively | validated | receivedValidated | valid | none | object |
| helloAck / sessionAccept | hello / sessionAccept, respectively | validated | receivedValidated | invalid | otherProtocolRejection | null |

A read is recorded only after the actual local frame read returns with the
expected type and session. Validation success follows the core's handshake
checks; it does not prove peer receipt. Wrong-type, wrong-session, EOF and
framing/JSON read failures are not relabeled as ACK/ACCEPT reads. A validation
rejection does not expose a capability and cannot distinguish its malformed
wire value from other causes.

The capability object's exact keys are `outcome`, `containerKind`, `selected`,
`version`, `intervalMs`, `maxBatchBytes`. Each numeric field has exactly
`state`, `kind`, `value`:

* `unobserved` / `unobserved` / null;
* `absent` / `missing` / null;
* `null` / `null` / null;
* `value` / `number` / a positive signed-32-bit integer;
* `invalid` / `object`, `array`, `string`, `number`, or `boolean` / null.

The only accepted outcomes/container kinds are `absent`/`missing` (all
numeric fields unobserved), `supported`/`object` (2, 1000, 8192),
`unsupportedVersion`/`object` (positive version other than 2), and
`unsupportedParameters`/`object` (version 2 with positive interval/bytes,
at least one different from 1000/8192). For unsupported version the sender
retains each actual projected subordinate field, including absent, null and
invalid; do not apply the receiver's unobserved-on-unsupported rule. `selected`
is null on ACK; on ACCEPT it is false for absent, true for supported, and
null for unsupported. Null capability means no projection, not observed
absence. The producer's projection has an 8192-byte packet payload bound.

Source-derived shape example, not a runtime capture:

```json
{"event":"directSenderHandshake","schema":"redraincast.direct-sender-handshake.v1","runId":"example","scenario":"telemetry-supported","localEndpoint":"sender","direction":"receiverToSender","stage":"helloAck","phase":"validated","provenance":"receivedValidated","controlType":"hello","validation":"valid","issue":"none","connectionOrdinal":1,"localAtNs":"123","capability":{"outcome":"unsupportedVersion","containerKind":"object","selected":null,"version":{"state":"value","kind":"number","value":3},"intervalMs":{"state":"null","kind":"null","value":null},"maxBatchBytes":{"state":"invalid","kind":"string","value":null}}}
```

After outer `SenderSession.RunAsync` completes, including on exception, the
observer is retired/drained (the explicit intake opt-in below additionally
requires actual settlement of any started reader before retirement). Its synchronous inline setup hooks are joined;
this is not a universal control, media, timer, diagnostic, peer-receipt or
cleanup fence. `directSenderHandshakeEvidence` has exactly `event`, `schema`,
`runId`, `scenario`, `scope`, `producerFence`, `retiredAndDrained`,
`droppedCount`, `invalidObservationCount`, `rejectedAfterRetireCount`,
`countSaturated`, `complete`. Scope is `senderControlHandshake`, fence is
`senderRunCompleted`; counters are nonnegative signed-64-bit decimal strings,
with invalid/rejected subsets of total drops and never added to it.

`complete` requires a successful producer join and drain, zero loss/invalid
projections, no saturation, unexpected tuples, duplicate/out-of-order stages
or validation rejection, and exactly one ordinal with the six ordered stages:
HELLO write, ACK read and validated, REQUEST write, ACCEPT read and validated.
Incomplete discarded preflight ordinals do not supply stages to another
ordinal. Missing expected stages fail this evidence; a parent must additionally
require exactly one matching evidence record, final result/EOF, successful exit
and complete output. A later output or process failure invalidates evidence
even if this record previously said `complete`.

### Opt-in sender LOCAL telemetry intake

Append `--observe-intake` only to a direct sender invocation, for example:

```powershell
dotnet $dll sender 12345 run-1 telemetry-supported --observe-intake
```

Allowed sender scenarios are `dual-track`, `telemetry-supported` and
`telemetry-fallback`; proxy scenarios and unknown/duplicate/misplaced flags
are rejected. Without the flag the old invocation and event behavior remain
unchanged. The legacy `ready` object is unchanged with or without the flag.
The receiver schema, existing sender handshake/write scopes and sender
`result.completeness: partial` are unchanged.

The new closed schema is `redraincast.direct-sender-local-intake.v1`.
Exactly one `directSenderLocalIntakeConfiguration` record has keys `event`,
`schema`, `runId`, `scenario`, `enabled`, `sinkBinding`, with `enabled: true`
and `sinkBinding: "sameObserverAsControlObserver"`. This is opt-in configuration,
not stage or fence proof. The harness explicitly passes one dedicated observer
as both its existing ControlObserver sink and the sink of one fresh
SenderPostAdmissionObservation assigned to that same SenderSession.
Sharing the sink is this caller's choice, not a producer API requirement.
The actual session-generated control ordinal is propagated into the same
helper's reader, then checked against the sole complete handshake and every
intake event. No independent counter equality is guessed.

Each `directSenderLocalIntake` record has exactly `event`, `schema`, `runId`,
`scenario`, `localEndpoint`, `direction`, `stage`, `phase`, `provenance`,
`controlType`, `validation`, `issue`, `connectionOrdinal`, `localAtNs`,
`status`, `terminal`. Constants are endpoint `sender`, direction
`receiverToSender`, phase `consumed`, provenance `receivedValidated`,
validation `valid`, issue `none`. **Consumed means only that the actual LOCAL
AcceptReceiver call returned true**, not a read callback, sender parsing alone,
peer consumption or Android interoperability. An exception after internal
commit but before the true return yields no such event and fails evidence.

Stage/type are `status`/`status` or `terminal`/`stop`, `sessionEnd`, `error`;
ERROR is fatal only. Exactly one corresponding snapshot is nonnull. STATUS
and terminal objects have exactly the keys, JSON number/boolean/string types,
limits and presence/null/value semantics documented for receiver control-write
snapshots below. No row contents, identities or raw payloads are exported.
FinalSequence remains a canonical positive int64 decimal string when valued;
STATUS int64 fields remain JSON numbers, requiring precision-preserving
consumers. Observation ordinal/time retain the existing positive int64 JSON
integer / nonnegative canonical int64 decimal-string meanings, local to this
sender process rather than peer clocks or wire identity.

Exactly one `directSenderLocalIntakeEvidence` has keys `event`, `schema`,
`runId`, `scenario`, `scope`, `producerFence`, `observerEnabled`,
`connectionOrdinal`, `readerSettlementSucceeded`, `producerCompleted`,
`failed`, `retiredAndDrained`, `droppedCount`, `invalidObservationCount`,
`rejectedAfterRetireCount`, `countSaturated`, `expectedStagesComplete`,
`complete`. Scope is `senderLocalTelemetryIntake`; fence is
`senderIntakeReaderSettlementAndProducerSeal`. ObserverEnabled is true only
on this opt-in path. Ordinal is the helper's actual positive int64 JSON number,
or null if never bound (always incomplete). The seven state/completeness
fields plus observerEnabled are booleans. The three loss counters are
nonnegative canonical int64 decimal strings; invalid/after-retire are subsets
of total drops, never added to it.

After outer RunAsync settles, the harness awaits the exact helper's
ReaderSettlement with its bounded 60-second harness deadline. Success requires
IsCompletedSuccessfully, sealed ProducerCompleted true and Failed false.
ReaderCompleted or a returned two-second seal budget is **not** a successful
reader fence: pending actual readers remain pending, permanently failed after
the helper timeout, and are never retired. Failed/cancelled readers, unstarted
helpers, projection failures and missing seals cannot produce complete
evidence. The helper does not retire the observer. When a reader was started,
the harness retires only after actual reader settlement and the joined inline handshake producers.
If the sender returns before starting the reader, no reader exists to join;
the observer is retired after the sender returns and intake remains incomplete.
Incomplete success-scenario stages alone do not turn an explicit early
cancellation into a direct-observer failure; actual observer loss still fails.
The original handshake/write events remain serialized subsets; their scopes
are not extended to intake. Shared-queue loss conservatively invalidates all
evidence, not independent per-scope loss accounting.

Full intake completeness also requires a single exact accepted handshake
bound to that helper ordinal, intact output, explicit modeled stop without
cancellation, successful outer run, both source tracks and source disposal.
Selected telemetry requires contiguous consumed STATUS sequences from 1,
exactly one final STATUS last, then exactly one consumed SESSION_END with
matching value finalSequence, cleanup true and absent skip. Missing, gapped,
duplicate, invalid or mismatched events fail closed. STOP/fatal ERROR,
cleanup false and null/skip terminals can be serialized truthfully but never
satisfy this sender-stop success scenario. With no offer or declined telemetry,
successful reader/seal plus the exact handshake require **zero intake events**:
AcceptReceiver returns false for unnegotiated terminals, so no consumption is
manufactured. Local intake accumulation is bounded to 256 events; exceeding
that bound, observer loss/saturation, serialization/output failure or process
failure invalidates the run.

The parent must match exactly one configuration/evidence pair, required
events, run/scenario and its owned child PID/runtime, complete output, exactly
one final result and expected exit. No flag means none of these new records.
A later output/result failure invalidates earlier completeness. This is
LOCAL sender intake evidence only, not peer consumption, report persistence,
native playback/cleanup, full interop or a broader producer fence.

### Direct receiver handshake evidence

The `telemetry-supported` and `telemetry-fallback` receivers attach a dedicated,
bounded 256-entry typed observer to the actual receiver core. They advertise
the receiver's actual listener port, with no proxy. Observations are drained
after receiver shutdown joins the tracked handshake and actual control-write
producers; there is no
live-delivery guarantee. The parent owns process/PID association and must
match the exact `runId` and `scenario`, positive `connectionOrdinal` within
that receiver process, expected stages, successful output, and process result.
Neither the fence nor `complete: true` proves that any particular stage
occurred. Earlier failures before a sender control connection is identified
may be unobserved.

Each `directReceiverHandshake` object has exactly these keys (camel case):
`event`, `schema`, `runId`, `scenario`, `localEndpoint`, `direction`, `stage`,
`phase`, `provenance`, `controlType`, `validation`, `issue`,
`connectionOrdinal`, `localAtNs`, `capability`. `schema` is
`redraincast.direct-receiver-handshake.v1`, `localEndpoint` is `receiver`,
and `connectionOrdinal` is a positive signed 64-bit JSON integer. `localAtNs`
is a nonnegative signed 64-bit canonical decimal **string**, a local monotonic
timestamp, not a cross-process clock. Valid combinations are:

| direction | stage | phase | provenance | controlType | validation | issue | capability |
|---|---|---|---|---|---|---|---|
| senderToReceiver | helloOffer / sessionRequest | readCompleted | uninspectedWire | hello / sessionRequest, respectively | uninspected | none | null |
| senderToReceiver | helloOffer / sessionRequest | validated | receivedValidated | hello / sessionRequest, respectively | valid | none | object |
| senderToReceiver | helloOffer / sessionRequest | validated | receivedValidated | hello / sessionRequest, respectively | invalid | unnegotiated / otherProtocolRejection | null |
| senderToReceiver | sessionRequest | consumed | receivedValidated | sessionRequest | valid | none | object |
| receiverToSender | helloAck / sessionAccept | writeCompleted | localGeneratedValidated | hello / sessionAccept, respectively | valid | none | object |
| receiverToSender | terminal | writeCompleted | localGeneratedValidated | reject | valid | none | null |

`unnegotiated` occurs only for an invalid SESSION_REQUEST.
`readCompleted` is not validation; `consumed` is the receiver's local accepted
transition; `writeCompleted` means the actual local write completed, not peer
receipt. A setup REJECT is distinct from ERROR and is not clean decline or
final telemetry. `capability: null` means no projection/unobserved, **not**
a JSON-null capability on the wire. Invalid projections expose only their
bounded issue, not the malformed value, so malformed null cannot be distinguished
from other invalid input.

A capability object has exactly `outcome`, `containerKind`, `selected`,
`version`, `intervalMs`, `maxBatchBytes`. Each numeric field is exactly
`{"state":"unobserved","kind":"unobserved","value":null}` or
`{"state":"value","kind":"number","value":N}`, where N is a positive
signed 32-bit JSON integer. `outcome`/`containerKind` are `absent`/`missing`
(all three unobserved), `supported`/`object` (2, 1000, 8192),
`unsupportedVersion`/`object` (positive version other than 2, interval and
bytes unobserved), or `unsupportedParameters`/`object` (version 2 and positive
interval/bytes, at least one different from 1000/8192). `selected` is null for
HELLO/ACK and a boolean for REQUEST/ACCEPT, true only for supported capability.
Do not infer a missing key or conflate absent, null, and unobserved.

Source-derived shape example, not an execution result:

```json
{"event":"directReceiverHandshake","schema":"redraincast.direct-receiver-handshake.v1","runId":"example","scenario":"telemetry-fallback","localEndpoint":"receiver","direction":"receiverToSender","stage":"helloAck","phase":"writeCompleted","provenance":"localGeneratedValidated","controlType":"hello","validation":"valid","issue":"none","connectionOrdinal":1,"localAtNs":"123","capability":{"outcome":"absent","containerKind":"missing","selected":null,"version":{"state":"unobserved","kind":"unobserved","value":null},"intervalMs":{"state":"unobserved","kind":"unobserved","value":null},"maxBatchBytes":{"state":"unobserved","kind":"unobserved","value":null}}}
```

After shutdown and `ControlWriteObservationCompletion` succeed (which also
joins `HandshakeObservationCompletion`), the harness retires and drains the
dedicated observer and emits exactly one `directReceiverHandshakeEvidence`
with closed keys `event`, `schema`, `runId`, `scenario`, `scope`,
`producerFence`, `retiredAndDrained`, `handshakeObservationFailed`,
`droppedCount`, `invalidObservationCount`, `rejectedAfterRetireCount`,
`countSaturated`, `complete`. Scope is `receiverControlHandshake` and fence
is `receiverHandshakeObservationCompletion`. The three counters are canonical
nonnegative signed-64-bit decimal strings; invalid/rejected counters are
subsets, not quantities to sum. `complete` requires a successful actual
producer join, retirement/drain, no producer latch, all counters zero, no
saturation, no unexpected tuple and no observed output failure. A faulted or
unproved join fails without retiring a live observer. Missing/duplicate events,
loss, failed output or nonzero process exit invalidate parent evidence even if
a prior fence event claimed completeness. The fence does not cover STATUS,
final telemetry, native/media cleanup or peer consumption.

### Direct receiver STATUS and telemetry-terminal writes

This is a **separate closed schema**, not an extension of handshake-v1 and not
proxy output. Only `telemetry-supported` and `telemetry-fallback` receivers
enable this dedicated receiver-only observer. Disabled observation's completed
fence is never emitted as enabled evidence. Sender schemas are unchanged.

`directReceiverControlWrite` has exactly `event`, `schema`, `runId`, `scenario`,
`localEndpoint`, `direction`, `stage`, `phase`, `provenance`, `controlType`,
`validation`, `issue`, `connectionOrdinal`, `localAtNs`, `status`, `terminal`.
Schema is `redraincast.direct-receiver-control-write.v1`, endpoint `receiver`,
direction `receiverToSender`, phase `writeCompleted`, provenance
`localGeneratedValidated`, validation `valid`, issue `none`. Ordinal and local
time have the same positive int64 JSON-integer / nonnegative int64
decimal-string meanings as handshake-v1. The parent must associate the
actual child PID/runtime, run/scenario, exit code and exactly one result;
neither an ordinal nor a local timestamp establishes cross-process identity
or causality.

| stage | controlType | status | terminal |
|---|---|---|---|
| status | status | object | null |
| terminal | stop / sessionEnd / error | null | object |

ERROR here is the producer's actual fatal telemetry ERROR. Setup REJECT stays
in handshake-v1, never this schema. Events follow the actual underlying write
**and callback**, not just the caller's timeout wrapper. They do not prove peer
receipt, validation or consumption, Android interoperability, rendering or
native cleanup.

The STATUS object has exactly `version`, `sequence`, `atNs`, `final`, `dropped`,
`coalesced`, `omitted`, `unsent`, `currentRows`, `eventsRows`, `hasFirstPressure`,
`hasFirstFailure`. Version is the JSON integer 2; sequence is a positive int64
JSON number; atNs and the four counters are nonnegative int64 JSON numbers.
Current/events row counts are JSON integers 0..64; the remaining three fields
are booleans. This is numeric/boolean metadata only: no row contents,
identities, payloads or arbitrary peer diagnostics. The producer validates the
actual v2 payload with its 8192-byte bound. Batch atNs is distinct from the
observation's localAtNs. Consumers must preserve int64 number precision.
Content-loss counters are not observer-loss counters.

The terminal object has exactly `finalSequence`, `cleanupSucceeded`,
`finalSkipReason`; each has exactly `state`, `kind`, `value`:

| field | allowed state / kind / value |
|---|---|
| finalSequence | absent / missing / null; null / null / null; value / string / positive canonical int64 decimal string |
| cleanupSucceeded | absent / missing / null; value / boolean / true or false |
| finalSkipReason | absent / missing / null; value / string / preparationTimeout, preparationFailed, unavailable or writeSkipped |

Those skip names are the typed projections of `PREPARATION_TIMEOUT`,
`PREPARATION_FAILED`, `UNAVAILABLE`, `WRITE_SKIPPED`. No unobserved/default,
invalid, null cleanup/skip, nonpositive sequence or simultaneous sequence and
skip is serialized. Missing finalSeq and explicitly null finalSeq remain
distinct. The receiver currently generates null/value finalSeq; absent is a
supported projection shape, not a claimed runtime capture. Cleanup false is
preserved, not replaced by null or true; it is a packet's local claim, not
independent native-cleanup proof.

`directReceiverControlWriteEvidence` uses the same schema with exactly `event`,
`schema`, `runId`, `scenario`, `scope`, `producerFence`, `observerEnabled`,
`producerJoined`, `retiredAndDrained`, `controlWriteObservationFailed`,
`droppedCount`, `invalidObservationCount`, `rejectedAfterRetireCount`,
`countSaturated`, `expectedStagesComplete`, `complete`. Scope is
`receiverControlWrites`; fence is `receiverControlWriteObservationCompletion`.
`observerEnabled` is true only on this explicitly enabled path. The full
receiver API joins handshake, control roots, wrappers, transport writes and
their observation callbacks, including connections already removed/replaced.
Completion is settlement, not success: the persistent
`ControlWriteObservationFailed` latch also covers handshake/control projection
and wrapper/transport/root failures, even if a timed-out actual write later
completes successfully.

Shutdown waits for the full fence using the harness's 60-second deadline.
A missing/faulted/nonsettling fence fails closed; the harness may drain
provisionally but never retires a live producer. The 75-second hard process
deadline still applies. `producerJoined: false`, missing evidence or a
missing/nonzero process result cannot be successful evidence. All three
observer counters are canonical nonnegative int64 decimal strings; invalid
and after-retire are subsets of total drops, never added to it. Any loss,
saturation, projection/serialization/output failure invalidates the run.
The observer capacity is 256 and its producers never wait for capacity.
This bounded harness drains at shutdown; a longer run that fills it fails,
rather than claiming a lossless record.

Unlike the legacy handshake fence, full `complete` additionally requires
`expectedStagesComplete` and this process's successful modeled stop/admission,
both modeled tracks and receiver shutdown. Expected stages are exactly one
connection's seven valid ordered handshake stages, with no duplicates.
Unselected telemetry requires no STATUS/telemetry-terminal writes. Selected
telemetry requires contiguous STATUS sequences starting at 1, exactly one
final STATUS last, then exactly one SESSION_END whose value finalSequence
references it, whose cleanup claim is true and whose skip field is absent. STOP/fatal ERROR and null/skip
terminals are truthfully serializable but do not satisfy this modeled
sender-stop success scenario. Setup-only/rejected/cancelled runs may have a
complete handshake fence but incomplete full scenario evidence. Neither
evidence event alone substitutes for matching required events, successful
output and the final child result; a later output failure invalidates earlier
claims. Full evidence does not extend the handshake-v1 scope or prove native
cleanup, full Android interop or peer consumption.

### Proxy-only fault observations

Each fault proxy emits `telemetryHandshake` after forwarding a control frame:
both control directions serialize the completed write and its observation,
so a response cannot be reported before the frame that caused it.
`stage` is `helloOffer`, `helloAck`, `sessionRequest`, or `sessionAccept`;
the legacy `present` and `supported` both mean that the forwarded frame
contains the exact supported capability, not merely that the field exists.
`fieldPresence` reports `present` or `absent` by inspecting the actual
forwarded object, after any explicit suppression. `fieldType` is the JSON
value kind in lowercase or null if absent; `capabilityVersion` is a bounded
integer when present and parseable, otherwise null. `unsupportedReason` is
null, `unsupported-version`, `unsupported-parameters`, or `invalid`; no
arbitrary field values are emitted. False supported alone does not prove
absence. `suppressed` is true only when the receiver observer removed the
offer or ACK. `observation` is `forwarded`, and `direction` is
`senderToReceiver` or `receiverToSender`. It emits `telemetryBatch` with
decimal-string `seq`, `final`, `version: 2`, forwarded observation and
receiver-to-sender direction, and
`telemetryTerminal` with `type`, `finalSeq`, `cleanupSucceeded`,
`finalMatched`, `complete`, `finalSeqPresent`, `cleanupSucceededPresent`,
`finalSkipReasonPresent`, and the same observation/direction. Only the presence
of a skip reason is emitted, not its value. These are **wire-forwarding observations**,
not proof that the destination core consumed the frame. `complete` uses the
receiver telemetry evidence tracker, including gap and cleanup checks. An
absent terminal reference yields null fields and false match/completeness;
fallback must have no telemetry batches. A `telemetryProxyError` or absent
expected event invalidates the run. The report directory is unique per sender
process and removed after its report worker closes.

## Windows-only roundtrip check

Windows CI runs the complete modeled roundtrip on its x64 runner; it does not
validate physical playback or Android interoperability.

```powershell
dotnet run --project tests\RedrainCast.V3Harness.Tests\RedrainCast.V3Harness.Tests.csproj -p:Platform=ARM64 -r win-arm64 -- $dll
```

For direct sender and receiver handshake/control-write/wire-fixture checks without launching
a proxy, append `--direct-only` after `$dll`.

The check launches both cores in distinct processes, matches original source
PTS/hash and structured proofs, triggers each real track recovery, proves
sibling packet progress while recovery is held, and checks source/playback
disposal and receiver-side SESSION_END. A real V4 HELLO against the harness
checks the rotation acknowledgement when offered and its absence for false or
omitted offers. It checks duplicate/unknown commands,
non-ASCII oversized input, cancellation, EOF, an uncertain sender cleanup after
connection failure, and a killed process with no terminal result. It does not
inject an actual disposal failure.
It also checks runtime evidence on ready, injected missing-hostfxr failure,
direct sender no-offer and offered-then-declined against wire fixtures, a
modeled receiver, genuine
receiver decline, unsupported-versus-absent wire fields, unsolicited-selection
rejection, and supported, suppressed-offer and suppressed-ACK process
roundtrips. Proxy observations remain forwarded-wire evidence only.
Direct checks also exercise the closed receiver serializer with typed
STATUS/STOP/SESSION_END/fatal-ERROR projections, terminal presence/false/skip
preservation, invalid projection rejection, missing/duplicate stages,
unsettled/failed fences and observer-loss accounting. These in-process shape
tests are not runtime packet captures. The actual receiver fixture separately
matches typed STATUS/SESSION_END writes against its own local wire reads after
the full producer fence; it retains the original handshake-only assertions.
Process roundtrips require direct final STATUS/reference evidence, matching
runtime/run/scenario, successful output, exit and result. This remains local
Windows modeled evidence only.
They additionally exercise opted-in sender local intake with supported,
declined and no-offer direct process roundtrips; verify disabled legacy records
and ready remain unchanged; and reject failed/cancelled/pending/unsealed
reader evidence, missing/gapped/duplicate stages, wrong ordinals and observer
loss. These are local admission tests, not Android or peer-consumption proof.
