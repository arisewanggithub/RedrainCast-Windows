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
device waits, coalesced startup signals, FIFO limits, target adaptation, nominal
48 kHz rate, FFmpeg resampler source-interval accounting, and late/monotonic clock
semantics are unchanged. Suspension/session stop synchronize with write/start;
no try-lock refill skipping, fallback renderer or extra PCM queue is introduced.

The first compressed audio configuration preserves initial codec preSkip.
Compressed recovery and replacement configurations use `audioRecovery:"deferred-v1"`
and construct a restart decoder without initial preSkip. The protocol defines
an ordered audio-lane commit carrying a canonical `recoveryPtsUs`; compressed
recovery currently fails closed because encoder and decoder source mapping is
not validated. Initial playback is unchanged.
Audio recovery uses its explicit source cutoff and a floor captured from played
audio before detachment. Video timestamps and detached-clock extrapolation do
not advance this destructive trim boundary. The same floor applies to encoded
recovery admission and buffered PCM trimming; recovered startup no longer waits
in a polling loop for the shared clock to reach its first source span. Missing
played-audio evidence contributes no inferred floor. Existing initial and
unprofiled RAW audio COMPLETE and deadline clearing use legacy lifecycle
progress, not qualified source-presentation proof. Their protocol behavior is
unchanged. Deferred compressed recovery cannot complete from that progress and
remains fail-closed under its original deadline.
The output worker currently derives its presented position from a clock estimate
that can extrapolate or fall back to consumption. It is not yet a qualified
lower bound proving native presentation or decoded-to-source association.
Submitting PCM or writing device buffers alone cannot establish that proof.
Separately, a bounded per-output history can observe a conservative device
position: only a fresh `IAudioClock::GetPosition` S_OK reading in a zero-origin
output epoch is accepted, without extrapolation, and only frames strictly
before the reported position and within successful writes are counted. A
rollback or position beyond written output invalidates that epoch; an
unavailable or degraded reading supplies no proof. This independent history is
not used to complete recovery: its output content labels do not establish the
decoder and resampler's captured-source mapping, and cumulative writes alone
cannot establish output-coordinate continuity across underruns. The existing playback clock
and initial playback are unchanged. The native report is not a guarantee of
acoustic waveform equality or absence of hardware faults.
Any future negotiated qualified profile must maintain its own proof state and
deadline; legacy lifecycle completion cannot satisfy it. Decoder association,
resampler support, captured-source mapping, successful writes and conservative
native presentation must all be established before qualified proof succeeds.
The existing recovery cutoff trims decoded PCM before `AudioRegulator.Push`, so
decoded preroll below that cutoff does not prime the regulator's always-active
resampler. A qualified compressed profile needs a separate path that feeds
genuine preroll through the regulator, discards ineligible output, and tracks
conservative filter support; the decoder's separate converter is not a
substitute for that history.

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
Real-device verification still requires a separately authorized deployment and
cast: inspect output-loop/write gaps and FIFO silence during decode pressure,
then verify audible startup, recovery, normal drain, stop and endpoint errors.
No live application needs to be stopped or redeployed for the automated checks.
