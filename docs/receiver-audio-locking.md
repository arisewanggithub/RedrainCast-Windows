# Receiver audio ownership and refill

`AudioPlayback` keeps native packet decoding and `AudioRegulator.Push` on the
producer gate. The WASAPI worker never takes that gate: previously its
clock/catch-up update waited behind the whole decode and swresample operation,
preventing already queued PCM from reaching an otherwise ready device.

The short control gate (`startGate`) protects generation publication, coherent
device/presentation reads, recovery controls, clock observation, and device
write/submit/start. It contains no decode or swresample work. `AudioBuffer`
retains its own bounded FIFO guard; the producer and worker share only those
short FIFO operations. Lock order is producer, control, then FIFO/device or
presentation. No path acquires the producer gate from the control gate.
Android estimated source-timing loss retires its clock and clears the Q5 command
under the control gate before the producer converts any more PCM.

Health and diagnostic requests acquire explicit observation leases, then perform
WASAPI health work and regulator/output diagnostic callbacks outside the
producer/control gates. Diagnostic formatting uses copied producer scalars;
regulator diagnostics use the thread-safe FIFO snapshot and an immutable
compensation observation. WASAPI diagnostics copy device scalars briefly under
its gate, then format outside. Default-endpoint enumeration also runs outside the
output's device gate. Clock/padding reads and writes still serialize on that
device gate. Retirement asynchronously joins active observations before disposing
the output and regulator; a blocked callback or uncancellable native health call
can therefore delay its caller and retirement, but does not own the
producer/control gates or hold the refill gate across endpoint enumeration.
Retirement's final clock sampling remains protected by its ownership gates.
These changes do not make native calls cancellable or certify real-device
latency.

The session watchdog does not invoke native health work. Per-track watchdogs
check recovery/presentation deadlines and schedule at most one outstanding
native health observation each. A blocked audio observation cannot occupy the
video or control watchdog, and a blocked video observation cannot prevent audio
deadline checks. Native observations run separately from the PCM refill worker.
Their ten-second observation bound reports failure but does not pretend the
native call was cancelled; overall retirement still joins the real task before
disposing playback resources.
Health observations retain their recovery epoch through result consumption.
Failures from retired epochs are logged rather than applied to a replacement;
current native faults and attempt deadlines retire only the affected V4 lane.
Control transport and authenticated protocol failures remain session-fatal.
An intentionally aborted media socket is no longer a current lane as soon as
its transport cancellation is requested. Read failures caused by that local
retirement must not turn recovery of one track into a fatal control-session error.
Fatal control delivery uses transport/queue diagnostics only and never
waits for playback diagnostic callbacks.

The refill worker publishes immutable audio statistics after its device/FIFO
work. UI statistics reads load that snapshot without acquiring audio or native
device gates. Replacement and disposal clear the snapshot, and retired workers
cannot publish into a new output epoch.

V4 native retirement joins the actual outstanding health task and the track's
configure/present owner before releasing its native slot. Replacement
construction waits outside that slot's semaphore, avoiding a join cycle.
Blocked retirement retains the affected slot while the sibling track continues;
only genuine successful cleanup releases it. A cleanup exception or actual join
timeout quarantines the slot permanently. Cancellation and an elapsed attempt
deadline are not native completion or proof of cleanup failure.

Configure/dispose operations are serialized separately. Retirement first waits
for the native producer owner, then detaches the generation under the control
gate. Immediate retirement also cancels there, so a block already pulled by the
worker cannot write after detachment. Normal reconfiguration explicitly permits
the retired worker to drain its owned generation, without reattaching its clock.
Native drain occurs only after producer detachment; cancellation and worker
completion precede device, decoder, regulator and event disposal. Repeated
disposal is idempotent and configuration after disposal is rejected.

WASAPI refill/start remain on the existing dedicated audio worker; position reads
continue using the existing synchronized device clock calculation. Event-driven
device waits, coalesced startup signals, WASAPI output capacity, nominal
48 kHz rate, FFmpeg resampler source-interval accounting, and late/monotonic clock
semantics are unchanged. Session stop atomically fences new native-write admission;
an already admitted write remains owned by the worker and is joined before native
resources are disposed. Recovery suspension and reconfiguration retain their
existing write/start synchronization. No try-lock refill skipping, fallback
renderer or extra PCM queue is introduced.

The decoded-PCM target starts at 50 ms and is capped at 500 ms. Actual
FIFO underruns retain their existing bounded target growth, including during
active preserved recovery. After a successful
WASAPI refill, retained FIFO pressure can also grow the target: less than 25 ms
of headroom for 40 ms doubles it, and producer-side clipping grows it immediately.
Only continuous refills (at most 100 ms apart), a fresh device-position sample
(at most 100 ms old), native progress within 250 ms and converted PCM within
250 ms qualify. Startup, preserved recovery and drain do not qualify. The
producer still trims to 110% of the target plus 60 ms before refill (610 ms
at the cap, also the absolute bound for preserved recovery). Unlike Android's
staged conversion path, no extra pending PCM is kept; the converted-block
bound is independent of the FIFO target and is unchanged. Each retained PCM
segment contributes at least one frame, so the frame ceiling also bounds the
decoded segment count without using the encoded receive queue's entry limit.
Preserved recovery rejects a push that would exceed the ceiling without changing
the FIFO.
Pressure therefore improves future retention, not already discarded content.
After 30 seconds of qualified, pressure-free refills, above 150 ms the target
tries cuts of 100, 75, 50, then 25 ms without crossing 150 ms. At or below
150 ms it decreases by 25 ms, down to 50 ms. A cut is applied only when its
candidate ceiling leaves at least 30 ms of headroom.
Clipping, underruns and unqualified observations break that cooldown; a mature
cooldown waits for candidate headroom rather than discarding PCM to shrink.
The refill worker continues publishing the existing cached buffer/target values.
Windows has no corresponding jitter statistic, so Android's jitter estimator
and 30-second jitter maximum are not added to the overlay or telemetry contract.

Compressed audio configurations use `audioRecovery:"deferred-v1"`. After READY,
the ordered control commit identifies the first selected access unit and whether
it is the encoder epoch's first. A new decoder applies Opus preSkip once for an
initial access unit, not again for a midstream attachment. Bounded Opus
warmup precedes ordinary output. The
commit timestamp is a packet marker, not a decoded PCM source cutoff, so it
does not trim decoded PCM using an assumed encoder-to-source mapping.

Compressed audio COMPLETE is current-epoch lifecycle progress after an actual
native output write containing decoded PCM. Decoded digital silence counts;
synthetic underrun padding alone does not. It does not claim that a particular
source sample was presented or heard. The output worker's estimated playback
clock remains a playback estimate, not recovery proof. RAW audio retains its existing recovery floor and lifecycle
behavior. Video timestamps do not control audio recovery.
Audio replacement uses a new media incarnation with one configuration per
lane. Replacement is native midstream reconstruction even without an explicit
RAW cutoff, and requires fresh incarnation-owned presentation proof; replacing
the transport alone does not increment the sender's encoder generation.

Windows estimated audio-led presentation negotiates only capability revision 2
and `windows-wgc-process-loopback-estimated-pcm-v2`. Android estimated v2 retains
its own identity. Both use fresh accepted-native device-frame brackets and oldest
audible splice support for ordinary video, with bounded native cadence and no
independent fallback. The retired Windows-v1 source-gap cap is not applied to
legitimate Q5 advancement; exact Windows capture/coded-origin metadata remains.
An internal source-recovery marker survives FIFO slicing: blended support and
independent consumed-interval compression cannot advance the destructive recovery
floor. A later ordinary copied source span can reanchor it. Native submission
still establishes lifecycle progress, not acoustic or estimated-support proof.
Catch-up cancellation and generation drain atomically replace the upstream-tail
reservation with queued PCM under the FIFO lock, avoiding double-charged retention
and preventing padding from overtaking the retained source.

The audio coordinator tests link the production `AudioPlayback` against
deterministic native-boundary doubles and run as a separate CI test project:

```powershell
dotnet test tests\RedrainCast.Receive.Audio.Tests\RedrainCast.Receive.Audio.Tests.csproj
dotnet test tests\RedrainCast.Receive.Tests\RedrainCast.Receive.Tests.csproj
dotnet build src\RedrainCast.Receive.Media\RedrainCast.Receive.Media.csproj -r win-arm64 -p:WindowsArchitecture=arm64 -o artifacts\audio-lock-validation\media
dotnet build src\RedrainCast.App\RedrainCast.App.csproj -r win-arm64 -p:Platform=ARM64 -p:WindowsArchitecture=arm64 -o artifacts\audio-lock-validation\app
```

Tests pause decoding/conversion while queued PCM refills, read source position,
retire in-flight output, cancel configuration/decode, check exact-once ownership,
reset/drain partial startup PCM, and exercise coalesced startup/device wakes.
The paused-producer retirement test verifies queued refill before requesting
session stop, then verifies the stopped worker cannot write again while disposal
waits for the native producer. It does not require refill after the stop fence.
Real-device verification still requires a separately authorized deployment and
cast: inspect output-loop/write gaps and FIFO silence during decode pressure,
then verify audible startup, recovery, normal drain, stop and endpoint errors.
No live application needs to be stopped or redeployed for the automated checks.
