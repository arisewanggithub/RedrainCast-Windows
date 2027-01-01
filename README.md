# RedrainCast

Send and receive screens in one native Windows application. Windows 11 22H2+,
.NET 10, WinUI 3, native ARM64 and x64.

## Experience

- The home screen automatically listens for incoming casts and prominently
  displays actual readiness and adapter-labeled `IP : Port` endpoints.
  The receiver address list shows IPv4 before IPv6 on active hardware interfaces,
  excluding virtual/software-only (including VPN/tunnel) interfaces. Wi-Fi and
  wired LAN interfaces show only link-local IPv6 addresses; other interface types
  continue to show eligible non-link-local IPv6 addresses. Non-receiver special-use IPv4 addresses are also hidden;
  [classification limits](#receiver-address-classification-limits) apply.
  Receiver address display and copied addresses omit receiver-local IPv6 scope IDs
  (the `%` suffix); scoped address identities and connection/discovery interface handling remain local.
  These are local candidates, not a reachability guarantee.
  An interface disappearing during hardware lookup is skipped with a discovery
  warning; other interfaces keep refreshing. Unexpected lookup errors remain visible.
  Copy buttons produce canonical `IP:Port` values without display spaces.
- Nearby receivers update automatically. Each device has its own Send button;
  there is no duplicate destination dropdown or Refresh button.
  Availability appears beside the receiver name. Multi-address receivers offer a
  responsive **Address: Auto** selector with Send at the card edge; full address
  choices wrap when needed, and receiver identities remain available to assistive
  technology without visible GUIDs. Link-local IPv6 choices hide the local scope
  suffix; matching addresses on different interfaces include interface labels.
- The active destination is pinned first, including manually entered devices
  and devices whose discovery advertisement expires. Its row shows Connecting
  with Cancel, Casting with Stop, or Stopping with a disabled control.
  Codec, actual encoded dimensions and encoder details appear beneath its status.
  Other occupied receivers still show Busy; there is no separate session bar.
- Choose a display or window using the Windows system capture picker. Windows owns
  the selection UI and its confirmation button; choosing a source does **not**
  send a cast. If **Send** or **Connect by IP** is used without an available
  source, the picker opens before sending; cancelling it does not start a cast.
  When choosing a source separately, Cancel keeps the previous source. The
  returned native item is retained and public SDK handle
  getters provide its exact HWND/HMONITOR, never a title/size match. Existing
  source-monitor color/HDR checks and the isolated capture worker remain in use.
  Original-item closure cancels preparation/sending; source availability and
  window process/thread identity are checked again before the worker starts.
  Getter availability is detected at runtime, not assumed for every Windows
  11 version. Runtimes without these public getters use the compatibility visual
  chooser: separate display/window groups, one-click tile selection, at most six
  visible sampled previews with one capture session at a time. Neither route
  saves thumbnails, starts preview capture at startup, or saves source selections.
  The getters are declared in Microsoft's public
  [Windows.Graphics.Capture.Interop.h](https://github.com/microsoft/win32metadata/blob/6d6617a8eee57d7c4f6c55d8c23e35064ea69b9e/generation/WinSDK/RecompiledIdlHeaders/um/Windows.Graphics.Capture.Interop.h#L31-L47);
  the app queries those interfaces rather than assuming a runtime build number.
  You can also connect by a numeric IP and TCP port.
  Manual input accepts spaced endpoints and bracketed IPv6 addresses.
- Incoming casts are accepted automatically. Once a real video frame is
  hardware-decoded, the video surface is exposed and playback enters fullscreen
  before its first Present, avoiding a covered-swapchain startup deadlock. When
  playback ends, the previous window presentation is restored.
  Enter/F toggles fullscreen; Esc exits fullscreen. End reception from the sender.
- The sender's **Receiver orientation** setting selects the playback layout.
  **Automatic** fits the stream as sent. If Windows sees a landscape monitor,
  **Portrait** turns the picture 90° counterclockwise for a physically turned monitor.
  **Landscape** turns it 90° counterclockwise on a portrait monitor. A matching
  monitor needs no extra turn. Resizing the window does not change the turn.
  The video still fits without cropping or
  stretching, and Windows display settings are unchanged.
  Forced SDR orientation requires hardware video rotation; if unavailable,
  the receiver rejects the request before capture and asks the sender to use **Automatic**.
- Receiving is paused while connecting/sending. The inline Stop action, a remote stop,
  or a handled outgoing failure automatically restores the listener.
  READY appears only after listening succeeds and a network address is known.
- The receiver first tries TCP port 54321. If binding fails, Windows assigns an
  available TCP port atomically, allowing multiple app instances to receive
  independently. Startup logs include the preferred-port failure when falling
  back. The actual bound port is displayed and advertised; it may change after
  listening restarts. Manual connections must use the receiver's current IP : Port.
  Isolated tests keep OS-assigned ports, and explicitly requested ports do not
  silently fall back.
  Normal listeners accept IPv4 and IPv6 on that same port using a dual-mode
  socket when the OS supports IPv6; otherwise they use IPv4. Explicit bind
  addresses remain restricted to that address and address family.
- Incoming/outgoing setup races have one atomic winner; additional sessions
  cannot evict an active cast. This app excludes its own listener from discovery.
- Video size uses the Android presets: Original size, 1280, 1920 (default), 2560, and 3840 px on the longest edge.
  Presets never upscale at cast start. Original size uses the starting capture dimensions with even-pixel encoder alignment
  and is unavailable above 3840 px; select a cap for larger sources. Existing custom caps remain selectable while saved.
  The preset list follows the selected display or window, not the display hosting RedrainCast. An active cast keeps
  its negotiated output size; restart the cast to use a resized window's new original dimensions. In Original size
  mode, the size measured during capture-worker preparation is the one used for the cast.
  Settings also retain FPS, video bitrate, codecs, orientation and audio.
  Video and Audio controls are grouped by track. Disabling a track hides its
  controls without clearing its saved preferences. Audio offers PCM or Opus,
  with Opus selected by default at a fixed target of 256 kbps. Unsupported
  saved audio codec selections report a settings load error; the app uses defaults.
  Windows sends 48 kHz stereo audio. An unavailable or incompatible
  selected encoder fails explicitly; there is no silent codec fallback.
  Maximum capture FPS uses a dropdown with **Uncapped (default)**, 15, 24, 25,
  30, 48, 50, 60, 90 and 120.
  Existing saved custom caps remain selectable. This is the sender's capture limit,
  not a guaranteed capture, decode or display rate.
  Video bitrate offers 1 through 30 Mbps in a dropdown; previously saved custom
  values remain selectable.
  Capture targets and active sessions are not persisted.
- Narrow windows stack the two panels; light, dark and high-contrast themes
  follow Windows. Starting a cast brings its inline session controls into view.
- Sharing settings include **Show playback statistics on receiver**, off by default.
  Compatible receivers display a compact, noninteractive video overlay. Unsupported
  receivers keep casting normally; the sender's active row explains why no overlay
  is available. The saved checkbox is not cleared by an unsupported destination.
  Audio-only casts do not show playback statistics; the saved video preference is
  retained. A Windows receiver provides a Stop button on its audio-only status card.
  The receiver uses a native, translucent, click-through statistics panel, separate
  from the home-page scroll area: four rate KPIs, right-aligned video/audio values,
  a six-column connections table, and a session footer. Packet count, span in ms,
  and payload size in KiB describe waiting encoded packets only. Span is the range
  of packet-start PTS values, not buffered duration. Each shows current (peak) / cap;
  peaks are exact for the receive queue's session lifetime, including between overlay
  samples and across lane recovery. Caps are admission ceilings, not remaining
  capacity: entry and independent byte ceilings can also be occupied by in-flight
  or retained work. Shared byte budgets are not per-lane caps and show N/A.
  Last activity and control RTT keep their existing meanings. Text is 16 DIP normally
  and at least 14 DIP in compact windows; very large metrics can use scientific
  notation (earlier in compact mode), not smaller text. Exact totals remain in
  the typed snapshot. It refreshes once per second from cached snapshots.
  Zero FPS on static content is not by itself a health warning. Skipped · recent
  is amber only when nonzero. Decoded/Presented/Skipped totals use three equal-width
  blocks, each with its label above its left-aligned count. These remain
  playback-epoch/generation totals, not recent percentages. Compact mode combines the clock
  caveats into one line without removing the source-PTS, sign, 1-Hz peak or latency
  qualifications.
- Session reports contain bounded local sender lifecycle, failure and pressure
  metadata, plus receiver telemetry when negotiated on the cast connection.
  The remote live telemetry listener and collector support have been removed;
  no collector is needed to capture or export a report. Use **Sharing settings →
  Advanced: session reports** to review or explicitly save one. See
  [session telemetry](docs/session-telemetry.md) and [privacy](PRIVACY.md).

### SCPY protocol status

The development protocol is SCPY v4 only. Discovery advertises version 4,
HELLO offers exactly `[4]`, and control and media packets use v4 framing.
Older v3 builds are rejected; there is no version negotiation or fallback.
The receiver closes connections that send no bytes before EOF without a reply.
It still attempts to reject invalid handshakes; failed replies to peers that
do not own a session or media lane do not make the listener unavailable.
Dual-track sessions require negotiated stream-recovery v2 and video-clock v1.
Independent presentation remains the default. Enabled tracks require negotiated receiver queue limits.
Single-track sessions do not select the dual-track video-clock mode.
Protocol selection is not a testing switch: ordinary casts also use v4.
Deliberate lane replacement and fault-injection tests remain explicit test
operations, not automatic test activation in the app.

### Receiver Q5 catch-up qualification

The Windows receiver has a bounded, streaming post-SWR/pre-Q5 PCM stretcher
for independent and Android estimated audio-led playback, separate from the native 48 kHz WASAPI output rate and unchanged
WASAPI initialization. Ordinary refill does not compress queued PCM.
Qualified residual Q5 at or above 180 ms for
100 ms requests +3% compression, slewing up to +10%; at 150 ms it slews back
to nominal. Source activity and actual native-head progress must remain fresh,
with no observation gap over 100 ms. Entry requires successful, fully mapped
source refill and the native head must have passed all older generated silence.
Startup, recovery, drain and source gaps retain nominal PCM.
Consumed source intervals remain in presentation
accounting; compression is not reported as discarded PCM.
During compression the regulator's drift compensation is nominal; after a
qualified ordinary exit its slowdown target is capped at 150 ms until the
retention target falls or rises again. This does not lower the FIFO's retention
ceiling. The stretcher uses 15 ms hops and waveform-matched 5 ms crossfades,
with fractional skip carry: at +10%, 792 post-SWR frames produce 720 Q5 frames.
Only unrepresented PCM is retained, bounded below 792 frames; no consumed
overlap history is replayed. Its fixed 792-frame PCM storage is reserved
inside the existing FIFO ceiling while allocated, not added to that ceiling.
The nominal path allocates no stretcher.

Original source is accounted in millionths of a frame, independently of
emitted PCM count. FIFO partial pulls/trims preserve those units; pending tail,
accepted output and discarded source are distinct. Regions are marked before
SWR using the original source interval's unrounded one-microsecond continuity
bound and carried through delayed mapping. Stale region commands are rejected.
Continuous cancellation/exit drains the tail nominally before newer converted
PCM and before drift resumes; recovery/source transitions retire it with
explicit original-source discard accounting. Ordinary refill cannot generate
silence ahead of a pending producer-owned tail: it cancels acceleration and
submits only available source, leaving settlement to the producer's next
conversion or ordered drain. Epoch teardown discards any remaining tail.
This avoids taking the producer/native-conversion gate on the output worker.

Independent playback uses a **practical Q5 cushion policy**, not the former
hard 10 ms unread-WASAPI reserve guarantee. It does not require a separate
discrete-engine-drain bound or a vendor/device allowlist. After accepted source
refill, the worker samples accurate native position, padding and written frames
on that same output. The read bracket and native timestamp must be ordered and
fresh within 100 ms, with actual native advance and source activity within
250 ms. Native positions beyond accepted output are invalid; older generated
silence must have passed the raw native head. The producer rechecks immutable
evidence before future stretch conversion. Output, generation, epoch and source
region ownership remain fenced. Device invalidation or a detected default
endpoint change fails the existing session rather than transferring eligibility.
Unknown/stale progress, source shortage or recovery cancels acceleration.

The sustained decoded-PCM cushion supplies the practical buffering margin.
No atomic native reserve, processing-quantum bound, acoustic/DAC guarantee or
physical-route certification is claimed. Native buffer size and initialization
remain unchanged; a matching virtual endpoint is not physically distinguished
by API progress alone. A zero/partial native write still fails the output epoch
without publishing that block's source presentation or recovery proof.

Profile scope under the unchanged contracts:

- **Independent PCM/Opus:** enabled on the existing default outlet when the
  activity/refill/cushion guards qualify; no sender changes or opt-in flag.
- **Android and Windows estimated audio-led v2:** enabled with usable original-source timing
  and a fresh confirmed device-frame scheduling bracket. Consumed source units,
  forward continuity and audible branch positions are separate. During a blend,
  the oldest contributing source bounds video pacing; the final right-only sample
  advances to the forward branch. The receiver interpolates native device frames,
  then resolves their accepted waveform support, never a consumed-interval slope
  across the splice. Native brackets require contiguous mapped output in one
  source region, nominal device cadence and at most 80 ms between anchors;
  the existing 36 ms presentation delay, 100 ms freshness and final owner/epoch
  admission fences remain. Missing proof holds video and cancels catch-up without
  an independent fallback. Source-timing loss clears command before conversion.
  Windows retains its exact captured RAW QPC anchors and coded origin/AU lattice.
  Legitimate +3–10% source advancement is resolved through accepted device frames
  and actual support, without v1's independent 80 ms source-gap cap. The native
  80 ms cadence bound remains. Neither estimated blend support nor independent
  consumed-interval compression advances the destructive audio-recovery floor;
  ordinary copied source can reanchor that separate floor.
- **Attested/qualified source clocks:** not offered or accepted by this Windows
  receiver; estimated v2 does not supply acoustic or splice attestation.

The intended, not-yet-verified Android parity policy proposes default-on splice catch-up for
LEGACY and Android ESTIMATED PCM/valid-coded-origin Opus, not ATTESTED or
WINDOWS_ESTIMATED. Its runtime route guard requires one observed known physical
sink and rejects unknown, virtual/submix, broadcast/multiple and invalidated routes;
without a static model/codec/speaker qualification allowlist. Android also carries separate
forward-position/crossfade-support metadata. Windows uses the corresponding
receiver-local device-frame/support scheduler for both estimated v2 identities;
the Windows identity is an intentional sender/receiver wire break, not acoustic
timing attestation.
The signed public Android v0.5.31 and current standard debug builds enable zero
Q5 rules. Historical phone tests covered built-in-speaker independent playback
or Android-specific estimated sync, not attested or Windows-estimated v1.

There is a platform admission difference: Windows pins one default render
endpoint's identity and output lifetime, rejects missing/invalid native output,
and fails on a detected default-endpoint change (the existing health check is
throttled to 500 ms). That identity does not establish a known physical sink,
exclude a virtual endpoint or expose multiple downstream sinks/route changes
behind the same endpoint. No existing receiver signal supplies Android's device
type/count/route-generation proof; names and driver guesses are not used.
Windows therefore retains its verified default-outlet practical policy, not
exact Android physical-route admission parity. Android's intended practical reserve
subtracts sample age and native-head stall debt from post-refill surplus,
including a small remaining cushion. Windows instead requires sustained Q5,
fresh accepted-source/native observations and bounded native-progress age;
it does not claim that native surplus/cushion calculation or a hard drain bound.
Android rollout and final reserve guards remain unsettled; independent Windows
validation does not depend on their release or qualification.

A bounded default-outlet independent zero-PCM production probe observed a 5.77%
peak command, accepted source/output ratio up to 1.056944 (above SWR's nominal
2% drift envelope), a fresh ordinary return to zero command near 150 ms, and
subsequent nominal refill. Original-source conservation was exact; recovery and
stop cleared the command/cache with no later writes. Accepted presentation spans
are not native release-packet boundaries, and this is runtime regression evidence,
not acoustic or physical-route qualification.

A corresponding Android-estimated-v2 zero-PCM probe observed a 6.44% peak
command and 48 complete accepted 720-frame hops: 36,167 post-SWR input frames
produced 34,560 output frames (ratio 1.046499), with exact original-source units.
At least 38 samples combined positive command with a valid cached device-frame
position; 57 later nominal samples retained valid positions with zero command
and pending tail. Original-source conservation and recovery/stop fences passed.
Local blend accounting ratios are not realized tempo. These bounded raw-PCM
probes do not qualify acoustic output or an Opus/physical-route combination.

A corresponding Windows-estimated-v2 passive raw-PCM probe observed a 6.44%
peak command, with all 44 positive-command samples retaining valid cached device
positions. Its 48 complete accepted 720-frame hops consumed 36,135 post-SWR
input frames for 34,560 output (ratio 1.045573), with exact original-source
conservation. Forty-one later nominal samples retained zero command, no pending
tail and valid positions. A bounded natural input pause demonstrated nominal
mapped-proof loss and fresh reanchoring; recovery/stop fences admitted no later
writes. Isolated software checks proved recovery-floor freeze/reanchor and actual
valid-origin Opus decoding. The passive runtime samples did not establish an
uninterrupted ineligible-floor interval or active-Q5 proof-loss cancellation.
This used test PCM/QPC, not process-loopback capture, full network/video playback,
physical-route or acoustic qualification; native Opus catch-up was not exercised.

Playback statistics appends **Requested Q5 speed** after the existing audio/sync
fields, preserving their priority. It is the commanded multiplier (`1.00×` nominal),
not a measured output-speed or latency estimate; absent audio is N/A. The UI
reads the existing worker-published cache, without native queries or added
diagnostic locks.
Normal, compact, exported and accessibility values share Android's value format:
positive commands append localized **Catching up**, for example `1.08× · Catching up`
at 800 basis points. Commands from 1 through 49 basis points use four decimals
(`1.0001×` at 1); other values use two, with midpoint rounding away from zero
(`1.01×` at 50). Numeric formatting follows the selected culture, while neutral
exports are invariant. Missing/cleared audio remains localized N/A.

### Optional video following audio

The sender's **Video → Sync video to audio** checkbox defaults off and is saved
for the next screen-and-audio cast. Single-track casts stay independent.
Windows sender selection uses the separate exact capability
`windowsEstimatedAudioLedPresentationVersion:2` and
`sourceTiming:"windows-wgc-process-loopback-estimated-pcm-v2"`. This is additive
to V4, recovery v2, audio recovery COMMIT revision 2 and video clock v1;
an Android estimated-v2 ACK is not a substitute. Windows v1 offers receive no
Windows timing ACK; v1 ACKs and source selections are rejected, without alias,
downgrade or backward compatibility. The selection envelope stays
`{version:1,mode:"audio-led",sourceTiming:"windows-wgc-process-loopback-estimated-pcm-v2"}`.
Missing base features or
Windows support fails before capture/media setup, without downgrade, a hidden
override, or independent fallback. Current Android peers do not support this
new Windows profile. Missing selected-profile prerequisites use the localized
Sync video to audio unavailable action, not address/network troubleshooting;
malformed protocol replies and actual network failures retain their classification.
Known acknowledgement fields are shape-validated before selected compatibility,
so a missing Windows ACK cannot hide a malformed capability.
Selected direct preparation honors a validated existing extended-setup ACK
with the established 45-second setup/30-second preparation limits. Without that
ACK the remaining HELLO budget applies; Nearby setup budgets are unchanged.

Windows selected sync accepts the existing WGC paths below without a timing
vendor, device or Media Foundation CLSID allowlist:

| Actual WGC source | Encoded output | Additional live combination agreement |
| --- | --- | --- |
| SDR | H.264 / HEVC SDR | Windows timing v2 only |
| SDR | AV1 Profile 0, 8-bit 4:2:0 SDR | `videoClock.windows.av1.sdr.v1` |
| HDR display | HEVC Main10 HDR10 | `videoClock.windows.hevc.hdr10.v1` and existing usable HDR-v1 negotiation |
| HDR display/window | H.264 / HEVC sender-tone-mapped SDR | Windows timing v2 only (identical SDR wire output) |

The two additive exact, case-sensitive versioned feature IDs use the existing
bounded `optionalFeatures` HELLO intersection and SESSION_ACCEPT envelope.
Base Windows timing plus HDR-v1 does **not** imply either combination.
The sender requires the selected combination in both its live offer and the
receiver's live HELLO ACK **before** capture preparation, START or SESSION_REQUEST,
then requires it again in SESSION_ACCEPT before capture starts. Receiver request
admission and actual factory/playback support enforce the same intersection.
Discovery is never agreement. Retired Windows timing-v1 peers cannot select
audio-led presentation; independent and single-track behavior remain unchanged.
Android's existing exact capability revision 2 and unversioned source identity
`android-projection-estimated-pcm` remain unchanged; there is no active Android-v1
compatibility path. Independently versioned combination/HDR/recovery metadata
and the base video-clock envelope retain their own versions.

AUTO chooses native versus SDR output once from that live HELLO and the existing
initial native-HDR eligibility (whole HDR display, HEVC/P010 hardware candidate).
A receiver with usable HDR-to-SDR mapping can receive native HDR10 even without an
HDR display. If HDR is truly unusable or native sending was not initially eligible,
the sender reports intended sender tone mapping before its single configuration/
preparation; this is initial AUTO policy, not failure fallback. If otherwise
selected native HDR lacks its exact combination ACK, or native acceptance,
preparation or runtime fails, sharing stops without switching codec/color.
Selected source-mode/texture transitions that invalidate AV1 SDR or native HDR
also fail explicitly. Qualcomm AV1 (both vendor IDs), all HDR-source AV1,
AV1 HDR and non-WGC timing sources remain excluded.

Enumeration,
hardware registration and the existing asynchronous D3D11/format/low-latency
checks still apply, but do not establish timing eligibility. Every selected
encoder must preserve exact native 100-ns submitted/output timestamp identity
for every picture before exposing encoded video or its initial configuration.
Missing CLSID metadata is diagnostic, not a substitute timing test or rejection.
Selected AV1 additionally uses the receiver's shared sequence/configuration and
displayed-frame/OBU validation at the actual encoder output boundary, before
releasing configuration or media. It rejects unsupported depth, profile, color,
spatial layers, duplicate headers, missing/empty tile framing, truncated OBUs,
hidden/show-existing frames and mixed or misordered pictures; independent sender
admission remains unchanged. The initial selected AV1 output must be an actual
keyframe. Its canonical CSD is limited to 4 KiB before release: at most 5,464
base64 characters (32,784 bytes even with worst-case JSON escaping), leaving over
31 KiB for the fixed SDR configuration envelope within the 65,536-byte control
limit, and also fitting the worker pipe's binary CSD limit.
These failures retain the typed selected encoder cause. This is framing and
configuration validation, not full tile entropy validation; decoder-level
bitstream validation still applies.
An incompatible encoder fails explicitly at runtime without independent fallback
or timestamp repair. In selected dual-track sync, this is a session-terminal
`CAPTURE_FAILED` even when audio is healthy; both tracks stop. Such failures retain
their typed encoder cause and use the normal localized action/details
plumbing, not the generic network-troubleshooting message.
Isolated capture workers identify these faults with an exact bounded internal
failure reason; source closure, private-memory limits and unrelated worker failures
do not become encoder/timestamp incompatibilities merely because sync is selected.
The typed reason is emitted before video retirement, and primary/cleanup failures
are aggregated. A separately retained reason survives watchdog cancellation and
is reconciled after a bounded diagnostic drain, retaining watchdog detail.
Reasons latch before diagnostic observers run; observer and shutdown errors are
aggregated with the primary failure rather than replacing its typed cause.
Final worker-state reconciliation also runs after successful forced retirement,
so a received late reason cannot be lost merely because shutdown returned success.
Shutdown itself owns this bounded final drain and reconciliation, including
pre-START disposal without a frame iterator; a failed Stop diagnostic cannot
prevent reason parsing, and a successful Stop without a reason remains successful.
Only the admitted one-shot read owner can retire its capture worker.
After the first diagnostic-observer fault, the parent keeps draining and parsing
stderr while retaining that fault; WGC channel, reporter and final-diagnostic
failures are combined without replacing the original capture failure.
The WGC worker also owns its capture failure independently of channel reads:
reporter cancellation cannot hide a later capture error, and joining/disposing
the worker retains shared causes once without changing normal user Stop.
WASAPI Process_Loopback output capture retains PCM/Opus mapping. The WGC
AV1 SDR, native HEVC HDR10 and sender-tone-mapped SDR combinations follow the
matrix and exact live agreement above; AV1 HDR, HDR-source AV1 and
non-WGC/synthetic profile sources remain unsupported for selected sync.
Selected GPU converter creation/conversion capability or format failures retain
the terminal typed encoder cause, including initial P010 render/view rejection
or an SDR tone-mapping source transition. No recolor or retry is attempted.
Queue, watchdog, ordinary source closure and independent failures are not
reclassified. Lazy selected native P010 surface allocation treats only explicit
invalid-descriptor (`E_INVALIDARG`) or unsupported (`DXGI_ERROR_UNSUPPORTED`)
results as typed format failures. Pool exhaustion, recycling, out-of-memory and
device-removal/reset failures keep their original handling.
Generic eligibility does not mean every encoder
will pass, or attest capture continuity. RAW retains each
captured packet's QPC anchor; captured SILENT frames remain source PCM.
Forward anchors do not attest continuity or permit extrapolation through
unmapped spans. Coded audio uses the first captured QPC origin plus delivered
PCM count, not subsequent QPC correction or a hidden-loss/long-run drift claim.

Selected Windows Opus CONFIG requires a canonical positive decimal
`estimatedSourcePcmOriginUs` and canonical OpusHead v1/family 0 with matching
actual pre-skip in `0..9600`, delay and 80-ms preroll. Opus CONFIGs use
`audioRecovery:"deferred-v1"`.
Invalid/missing mapping, including an origin/priming combination mapping AU0
below zero, fails before READY; Android-v2 omission/unknown-delay
behavior is not inherited. Initial CONFIG waits for validated O/P/first AU
within the existing lane deadline. Source mapping is immutable on transport
replacement; audio capture/encoder/source restarts require a new cast. Video
recovery may advance its generation on the same lane without restarting audio;
unchanged video CONFIG replay still requires a newer lane incarnation.

For Windows Opus, wire PTS is
`O + floor((N-P)*1000000/48000)` with checked signed-floor arithmetic.
The receiver validates the exact sample lattice and AU alignment, encoder AU0
for initial bootstrap, and cumulative ordinals from actual decoded frame counts
thereafter. Native decoded PTS/count must match before samples gain timing
authority; cadence alone cannot validate a constant timestamp shift.
An internally consistent whole-AU shift at a midstream start is indistinguishable
from selecting a different legitimate start; these checks do not attest capture.
Recovery freshness instead compares the checked unshifted capture end
`O + floor((N+F)*1000000/48000)` against the wall-QPC cutoff, where N is the
valid encoder-start AU ordinal and F its verified frame count.
Replacement warmup requires 3840 contiguous Opus frames, not rounded
timestamps or fabricated padding.
COMMIT identifies the exact selected first AU's shifted wire PTS.
Cancellation/expiry wins before incomplete bootstrap or COMMIT admission.

The Windows receiver supports the existing Android sender's
`estimatedAudioLedPresentationVersion:2`, in addition to `videoClockVersion:1`.
It accepts the exact selection
`videoClock:{"version":1,"mode":"audio-led","sourceTiming":"android-projection-estimated-pcm"}`
for playback/output capture using PCM or Opus. The interoperability reference
is Android release commit `780da99867763988089b376a594a2b63b554e84d`
([Android protocol contract](https://github.com/arisewanggithub/RedrainCast-Android/blob/780da99867763988089b376a594a2b63b554e84d/protocol/README.md)).
This is estimated timing, not capture attestation. Windows neither offers the
strict qualified profiles nor accepts `sourceClockQualified`.

For Android-v2, RAW uses its first-PCM-frame packet PTS. Opus configurations may
supply `estimatedSourcePcmOriginUs` and use the actual OpusHead pre-skip.
Native decoder PTS, decoded frame count and lane continuity
must match the submitted access units. Missing or lost mapping disables sync
authority without silently changing the selected video mode. Samples before a
declared origin are removed, including on replacement lanes; recovery warmup
and lifecycle proof remain separate. Android Opus without a declared origin
still applies OpusHead pre-skip on initial bootstrap only, never on midstream
replacement, and does not gain played-source timing authority.

Only post-decode ordinary pictures wait for usable played-source audio. The
receiver maps fresh WASAPI hardware positions to successfully submitted source
PCM spans, without audio locks or native/access queries from video. Native
observations expire after 100 ms; consumption estimates, interpolation and
inserted silence cannot refresh them. A qualified native position in confirmed
unmapped submitted output clears only the current epoch's published clock;
later mapped native progress can republish in that same epoch. Unknown/stale,
regressed, or beyond-submission observations do not assert a confirmed gap.
Native positions are not clamped to client consumption before source mapping;
legacy `PlayedFrames` consumption bounds remain unchanged.
Captured silent PCM remains mapped source.
Repeated native positions at an exact source-span end retain that boundary's
mapping without refreshing its observation time; advancing into an unmapped
gap revokes the clock. There is no independent-clock or 50-ms-skew fallback in
this manual profile. Startup and protected recovery
pictures may bypass audio to establish existing proof; audio startup and track
recovery remain independent. Video holds one picture plus the bounded mailbox
successor, and catch-up only replaces a due picture with another due picture.
Occlusion retains a held protected picture and may coalesce only due ordinary
successors using fresh mapped audio. Future/protected successors and stale or
unmapped clocks cannot enable this coalescing. Protected occlusion is not an
audio wait; the existing bounded pressure/recovery rules still apply.
Audio-wait pressure requires a held picture that is currently not due under the
selected clock, not a prior display-status transition. A due ordinary picture
blocked by occlusion is not an audio wait even before the first Following audio.
Queue budgets and the existing 500-ms admission wait do not increase; expiry
while video is held for audio stops the cast with a visible error instead of
cycling recovery pictures. Only the current packet owner can claim that fatal
failure: retirement-first cannot stop a replacement, while failure-claim-first
retains the terminal outcome.
Final ordinary-frame admission atomically orders current video ownership,
the current audio epoch/publication and retirement at an owner CAS before native
Draw/Blt, after readiness and existing GPU-context acquisition. Due/freshness
checks precede the CAS and the same immutable bracket is sampled afterward,
rejecting expiry or loss of coverage across the transaction without rereading
ownership. This cannot bound arbitrary preemption after the last time sample.
Video-owner retirement fences admission
synchronously before native cleanup: retirement-first rejects ordinary and
protected pictures; admission-first may finish only that admitted picture.
Retries do not retain authorization. Protected pictures still require current
video/session ownership.

The receiver's playback-statistics **Video clock** row distinguishes
**Following audio**, **Waiting for audio**, **Timing unavailable**,
**Audio lost**, and **Independent**. Missing or lost timing pauses ordinary video. Following audio
means successful ordinary-picture presentation used the current video's admitted
owner and current mapped audio epoch, not mere capability negotiation or an old
audio epoch's presentation. Once established, Following audio persists while the
next ordinary picture is held ahead of fresh mapped audio for that same owner and
epoch; the picture is still held until due. Protected pictures do not establish
this state.
Current-owner terminal peer audio failure also reports Audio lost when the
native output worker remains healthy; recoverable audio retirement remains
Waiting for audio. Terminal loss cannot be cleared by a stale configuration.
Device-to-device Android interoperability and
Windows-to-Windows manual sync are not established by protocol/unit tests.

For an explicitly isolated, metadata-only incoming-cast observation, run
`RedrainCast.App.exe --receive-clock-test <new-report-directory> <bind-address> <port> <seconds>`.
The port is explicit (1..65535); the test duration is 30..300 seconds.
The listener does not advertise or change shared LAN/device settings and stops
at the test deadline. The new directory's `receive-clock.jsonl` starts with a
`listening` marker and ends with a pass/fail summary. Use a private local report
directory and exactly one accepted cast per run (multiple accepted casts fail
the summary instead of combining unrelated proof). The report omits endpoints,
device names, session IDs, media payload,
and source PTS. It records the accepted exact profile, selected clock version
and negotiated capability revisions, lane incarnations, and the same clock-state
enum used by the visible statistics row (initial state plus 100-ms samples;
shorter transitions can be missed). `PublishedVideoComplete` comes from existing
current-owner successful COMPLETE write settlement, not presentation counters,
scanout, or proof of peer receipt. Queue drops make the evidence incomplete.
Both selected Android-v2 and Windows-v2 runs require latched `AudioLedPresentation`
evidence as well as protected COMPLETE; protected proof alone cannot pass a
selected audio-led run. The latch comes only after a successful ordinary
presentation using its actual admitted audio epoch/video owner, checked together
as current after presentation. Held, failed, protected and redraw paths cannot
establish it, nor can a retired owner. This is historical presentation evidence,
not a change to the visible clock state or proof of scanout. `followingObserved`
still describes sampled status; `followingPresentationObserved` is the authoritative
pass criterion, including a success followed by waiting between timer ticks.
Independent runs retain their proof-only clock requirement.
This operation injects **no live impairment**: muting is not clock loss, and
stopping real audio is not a reversible clock-authority test. Focused
`ReceiverClockTestDiagnosticsTests` inject retired/new audio-clock epochs with
continued video offers; `RecoveryPlaybackV4LaneTests.ClockTest*` separately
exercise authoritative proof and audio transport replacement. These deterministic
tests are not live OnePlus loss/resume or native playback measurements. Existing
500-ms admission and ten-second recovery deadlines are unchanged.

The same opt-in command's schema 2 also records cumulative `ClockEvidence` at
most once per second, on clock-state changes, and at final drain. Native
timestamp qualification/position-gap reasons, audio source-span regions and
publication reasons/counters distinguish unavailable native observations from
fresh positions with no new source content. Video decision reasons distinguish
no publication, retired/future/stale observations, missing brackets, a fresh
clock with video merely ahead, and protected bypass. `due` is the actual decision;
its adjacent reason and audio/video snapshots are not an atomic cross-thread
transaction (epoch retirement or another native poll may race observation).
The native clock and its qualification evidence share one immutable per-poll
cache publication, including unqualified polls whose clock is null.
`nativeSampleMatches` checks that paired snapshot; a mismatch or absent evidence
leaves qualification/age fields unknown rather than attributing another poll.
Relative ages/lead are clipped to +/-60 seconds; frame deltas and loop gaps
are metadata only, never absolute PTS/device positions. Snapshot local elapsed
times reveal evidence age, not peer time or causality. Counters are cumulative
observations/decisions, not distinct glitch counts. A zero-dropped report still
does not prove unsampled states never occurred. `WaitingForAudio` alone does
not prove native clock loss: the current video owner and audio epoch may not yet
have a successful ordinary-picture presentation. An ordinary picture ahead of
fresh mapped audio does not clear established Following for that same owner and
epoch. These diagnostics do not change status, native qualification, or
admission behavior.

For both explicitly selected profiles, the receiver evaluates one monotonic
target at receiver QPC time minus 36 ms. It interpolates only between two
already-published positions on the native QPC timeline. The delay covers the
modeled 31 ms interval plus 3 ms arrival jitter with 2 ms of margin. It is an
uncalibrated validation candidate, not an established product default. Ordinary pictures wait
without a bracket, including during startup and after a reset or coverage
underrun; raw position is not a fallback. Protected proof still bypasses audio.
Output padding and source discontinuities break the bracket even if a poll
jumps over them. Adjacent PCM spans allow a one-us integer-rounding difference.
Inaccurate, unqualified, or out-of-order progress invalidates the bracket;
repeated positions never refresh it. Scheduling, catch-up, and final admission
use the same bounded history of up to 64 clock anchors; there are no additional
frame slots, polls, or wire changes. At capacity, new observations can update
the raw upper bound but cannot replace retained brackets until space opens.
Within a continuous run with bracket coverage, a new publication does not
restart or rewind the cursor, even if the producer was delayed before publishing.
Following audio requires a successful ordinary picture in the current confirmed run.

The sampled schema 2 snapshots do not quantify advancing publication cadence.
Receiver tests compare stepped versus interpolated admission on synthetic regular,
fast and irregular, slow, and overloaded schedules. They count covered decision
ticks, holds without brackets and holds for a picture ahead of the cursor,
catch-up skips, frame age, and upstream pressure. These traces are not hardware
measurements; two-PC/device validation is separate.

### SCPY v4 track lifecycle

V4 retains the 40-byte header and existing message types. It separates source
configuration generation from a positive signed-int32 lane
incarnation allocated per session and enabled track. Replacement lanes require
strictly newer incarnations without wrapping. Media HELLO carries
`role`, `channel`, `token` and `incarnation`; its ACK echoes `channel` and
`incarnation`. Every STREAM_CONFIG and STREAM_READY carries `incarnation`;
READY must match session, track, source generation and lane incarnation.
Recovery STATUS proofs carry the same lane identity. A source generation replay
cannot change its configuration.
Audio proofs from an already retired, canceled or failed writer attempt cannot
complete its replacement or be checked against the replacement's source cutoff,
including the short interval before its newer incarnation attaches. This applies
to PCM and Opus alike. Current-owner source-window validation and malformed or
future protocol-identity failures remain unchanged.

Recoverable media transport and native playback faults retire the affected lane,
not the healthy sibling or control connection. Native ownership must actually
settle before replacement construction. Blocked cleanup retains that track's
native slot until genuine success; a cleanup exception (including canceled cleanup) or actual join timeout
quarantines it permanently. Invalid protocol/control identity remains fatal.
After the first successful current-owner video COMPLETE, the original unresolved
video recovery budget is ten seconds, including time
with an attached or detached video lane. Replacement lanes and attempts cannot
reset it. Expiry is a fatal session `ERROR` (`code:"TIMEOUT"`, `fatal:true`),
retiring control and both media tracks, including healthy audio. This terminal
expiry is the deliberate exception to independent audio/video recovery; only
timely current-owner video COMPLETE writer-completion publication resolves the
budget. Publication is atomic before track-gate settlement: a timely application
writer completion remains valid if settlement is delayed, but a publication at
or after the deadline, or from a retired lane/generation/epoch, cannot clear it.
This is an application publication boundary, not a kernel transport timestamp.
Before a current-owner audio-wait queue failure is claimed, timely protected
COMPLETE publication settles first. Otherwise an expired original video recovery
budget takes precedence as fatal `TIMEOUT`, without a new budget or a second
queue failure.
Initial video setup and READY-without-proof timeouts retain lane retry behavior;
they do not establish the post-ACTIVE terminal recovery budget.
Video READY expiry uses this same classification before writer admission and
after a successful control-frame write, regardless of clock profile. Stale
settlement cannot expire a replacement; actual writer failures are not local
READY expiry.
Video completion requires protected-key decode and native presentation. RAW
audio COMPLETE retains legacy lifecycle progress. Compressed audio COMPLETE
indicates a current-owner decoded-content write, not native presentation or
acoustic proof. READY alone does not establish output progress.

Both V4 control HELLOs require `audioRecoveryCommitRevision:2`; revision 1 is
not compatible. Every compressed audio configuration, including initial setup,
declares `audioRecovery:"deferred-v1"` and omits `recoveryPtsUs`. READY carries
a fresh 128-bit nonce. The sender writes `AUDIO_RECOVERY_COMMIT` on the control
connection before sending selected audio packets. Its incarnation, nonce,
canonical `recoveryPtsUs` and `bootstrap` bind the attempt to the first selected
encoded packet. Audio received before the commit is held until it is admitted.
`bootstrap` is `initial` only when that packet is the encoder epoch's first
access unit; otherwise it is `midstream`. Initial Opus preSkip is applied once,
not repeated for a midstream decoder. Normal codec warmup remains bounded.
Once video is ready, selected coded-audio bootstrap expiry remains audio-only
without extending its deadline. Matching current-owner COMMIT expiry also uses
audio's existing TIMEOUT path, including a pre-write timeout coinciding with
audio EOF; unrelated control-writer or protocol failures remain session failures.
Audio READY expiry is also handled locally, both before writer admission and
after a successful write; successful writing does not extend its deadline.
Stale READY settlement or a COMMIT waiting on publication cannot admit or expire
a replacement. Actual control-write failures remain session failures.
Direct and deferred audio READY use the same current issued-CONFIG expiry
handling; settling a successful replacement CONFIG after its deadline cannot
release a late COMMIT or turn that local expiry into a writer failure.
Audio COMPLETE echoes the commit marker and nonce after current-owner decoded
PCM is written to native output; the sender also requires a successful
current-attempt media write. This is lifecycle progress, not sample-origin,
native presentation or acoustic proof. Audio replacement uses a new lane
incarnation and admits only one CONFIG on that lane, including before READY;
a transport-only retry retains the source generation and canonical format. A
supported new encoder epoch also uses a new lane and source generation without
changing format. The Windows sender currently requires a new session for a new
encoder epoch. Video can still advance generations on its existing lane.
RAW
source packets starting before the sender's release floor are discarded whole,
not partially forwarded.

Each enabled track requires negotiated
`receiverOptions` v1 queue limits. The Windows sender always requests 2000 ms
per enabled track; this is not a user setting. The Windows receiver still accepts
250, 500, 750, 1000 or 2000 ms from compatible senders and echoes
the exact selections in `SESSION_ACCEPT` before media attachment. Disabled-track
selections, missing support and malformed values fail explicitly.
Limits bound waiting encoded packet-start PTS spans independently, including
reordered timestamps; packets already in codec work do not count toward that
span. Separate byte/packet safety budgets still include retained input: video is
limited to 512 packets and 64 MiB, audio to 512 packets and 1 MiB. These limits
can be reached before the selected duration. A peer that cannot accept and
echo 2000 ms cannot cast from the Windows sender; it does not retry with a lower limit.

Audio-only requires `audioOnlyVersion:1` acknowledgement and accepts track 2
without video capture or configuration. Only enabled media lanes attach.
The current dual-track implementation requires recovery v2 plus negotiated
`videoClockVersion:1`, selecting `videoClock:{"version":1,"mode":"independent"}`.
Each track starts after its own READY and recovers under its own generation and
deadline; another track's pending startup or recovery is not a media barrier.
The video timeline anchors at the first decoder input, before decode latency,
and does not depend on audio. Single-track requests omit the video-clock selection.

Portable tests establish bounded managed protocol, queue and synthetic output
behavior. They are not proof of end-to-end Android interoperability, physical
presentation, native hardware recovery or diagnostics integration. Android has
implemented V4 sender and receiver behavior; its latest coordinated source and
local test results must not be confused with a published or deployed build.
Direct bilateral/device validation is excluded from this migration.

### Sender audio scheduling

WASAPI capture runs synchronously on a dedicated MTA thread registered with
MMCSS's `Audio` task at `AVRT_PRIORITY_NORMAL`, including in Release builds.
Capture resources, MMCSS registration and COM initialization are released on
that same thread before shutdown completes. Scheduling setup or cleanup failures
are surfaced as audio failures. PCM format, timestamps and transport are unchanged;
audio scheduling is independent of video scheduling.
Virtual process-loopback capture is not tied to one physical endpoint and can
return a constant device position. That value is diagnostic only, never
fabricated into a device clock. Capture preserves the supplied QPC timestamp and
validates native discontinuity/timestamp-error flags; backwards timestamps fail
the audio lane. For encoded process-loopback audio, timestamps are anchored to
the first captured packet and advance by captured sample count, as on Android.
They do not track later capture-clock skew and cannot prove that Windows did not
omit samples without flagging them. Other encoded sources retain bounded phase
slew and the 5 ms residual audio/video clock-tracking bound. Sources providing
actual frame positions retain exact missing/overlapping-frame checks; sources
without positions or validated capture flags retain the 1 ms adjacent timestamp
guard. Failures include measured clock/position values.

### Sender video scheduling

The existing synchronous, dedicated `WindowsVideoSource.Capture` worker registers
with MMCSS task `Capture` at `AVRT_PRIORITY_NORMAL` and reverts on that same native
thread before completing its output channel, including startup failure and cancellation.
`SENDER_VIDEO_THREAD` records the native thread ID and registration/priority/revert
outcomes; native failures propagate as video failures. Capture, conversion and encoder
servicing remain single-owner. No additional workers or changes to audio/network
priority, frame queues, PTS, pacing or transport are introduced. MMCSS is a scheduling
preference, not a latency guarantee.

### Receiver video scheduling

The existing synchronous, long-running `VideoPlayback.RenderLoop` worker registers
with MMCSS task `Playback` at `AVRT_PRIORITY_NORMAL`, then reverts on that same
native thread on shutdown, cancellation or failure. `RECEIVER_VIDEO_THREAD`
reports native thread ID and registration/priority/revert outcomes through existing
status diagnostics. Setup and cleanup errors surface through renderer health and
disposal; cleanup errors retain any original render failure. Sender video retains
`Capture`/NORMAL and audio scheduling is unchanged. No new threads, process priority,
registry/timer adjustments, GPU ownership, frame pacing/drop or timestamp changes
are introduced. This is a scheduling preference, not a latency guarantee.

### System language

The app's presentation follows the first supported entry in Windows' ordered
**Preferred languages** list, read from
`Windows.System.UserProfile.GlobalizationPreferences.Languages`, independently of
Windows' display language and cached .NET thread culture. The property is queried
afresh on setting-change notifications and window activation, visibility and
resume reconciliation. The app recreates its MRT context with an explicit
Language qualifier and refreshes existing controls without a restart.
For example, placing Simplified Chinese above English should select Chinese in
the app while Windows' display language remains English. No sign-out is required
for this app preference-order refresh. Changing Windows' display language itself
may require sign-out; that is a separate OS operation. No language override is
persisted and no OS/profile setting is changed by the app.

The canonical catalog is `src\RedrainCast.App\Strings\en-US\Resources.resw`.
The localization infrastructure targets the reference application's 22 locales:
ar, de, en-US, es, fr, hi, id, it, ja, ko, ms, nl, pl, pt-BR, ru, sv, th, tr,
uk, vi, zh-Hans and zh-Hant. All 22 catalogs are included. Unsupported preferences fall back to English;
Chinese regions resolve to the appropriate script and pt-PT uses pt-BR.

Home controls, open app dialogs and cached playback-statistics presentation refresh
without restarting capture or discarding form values. Sharing settings retain
the selected values while their labels update. Arabic label containers use right-to-left layout;
video and thumbnails are never mirrored, and addresses/codec/numeric values retain
left-to-right presentation. The native Windows source picker is OS-owned, so its
language cannot be rewritten by the app. Original peer/window names and technical
error details are retained verbatim; localized wrappers explain the action.
Protocol strings and the shared English statistics contract are not translated.

Raw OS/native diagnostic details can remain in their original language; the app's
actionable headings and wrappers are localized.

Catalog tests enforce exact keys, valid UTF-8/XML, nonempty values, and unchanged
indexed placeholders. Missing runtime resources log a diagnostic and explicitly
fall back to canonical English; unknown canonical keys are programming errors.
No new package/framework or periodic localization polling is used.
`tools\Validate-Localization.ps1` compares every compiled PRI candidate and Unicode
value with its source catalog and verifies the MSIX language declarations.
The existing isolated statistics UI harness also checks live language notifications,
open dialogs, RTL/LTR boundaries and preservation of sampler/peak/session state;
it never needs to capture a screen or open the OS picker.
Its first phase observes the real production preference reader and rendered UI
before any synthetic language provider is installed, then verifies fresh real
API reads after owned-window setting notifications and activation.

### Shared playback-statistics names

The portable display contract is
`tests\RedrainCast.Tests\fixtures\playback-statistics-display-contract.json`.
Windows and Android use the same ordered names and units, not necessarily
identical native APIs. Missing measurements are `N/A`; inapplicable table cells
are `—`. No receiver-option or media wire format changes are involved.

| Category | Common meaning / intentional native difference |
|---|---|
| Received / Decoded / Presented FPS | Actual one-second deltas; first or reset sample is N/A. Windows Presented counts successful swap-chain submissions excluding redraws; Android counts frame-rendered callbacks, not scheduled releases. Neither proves physical scanout. |
| Codec / Encoded size / Capture limit / Receiver canvas / Rotation | Actual encoded raster; requested FPS maximum, not observed rate; canvas in physical pixels, not DIP; applied rotation and requested orientation. |
| Stream range / Profile / depth / Output | Incoming validated HDR10 or SDR, plus actual decoded transfer (e.g. `HDR10 · PQ`); decoder profile and surface bit depth (e.g. `Main 10 · 10-bit`). Output is separately `HDR output`, `SDR (tone-mapped)`, `SDR output`, or N/A before successful presentation. Windows caches the last successful submission/redraw policy and refreshes it after monitor changes, without extra 1-Hz device queries. FP16 scRGB HDR output does not claim the display's physical HDR wire protocol. SDR streams remain SDR on HDR displays; absent metadata remains unknown. |
| Video bitrate / Audio bitrate / Configured bitrate / Network loss | Received video payload and configured video target in Mbps; received audio payload in kbps. Network loss remains N/A rather than treating renderer skips as lost packets. |
| Audio format / PCM buffer / target / Device padding | PCM/Opus/Off; buffer/target and cached padding in ms, without new UI-thread device queries. |
| Inserted silence / Discarded PCM | Total ms plus `(+recent)` one-second delta; these are PCM counters, not acoustic silence or encoded packet loss. |
| A/V skew / Peak observed skew | Video source PTS minus played-source audio PTS; positive means video ahead, not end-to-end latency. Peak is the absolute maximum of valid 1-Hz overlay samples; reset on session/generation/playback epoch, counter regression or hide/Stop. Native high-frequency diagnostic peaks remain unchanged. |
| Channel / Queued / Span / Last activity / RTT | Video/audio encoded **waiting** packets and payload bytes (`count · bytes B`), excluding dequeued/in-flight work; waiting PTS range in ms; age since actual received packet, not oldest queue entry. Control has no queue/span; media has no measured RTT. Control RTT requires a locally generated matching nonce. Inclusive diagnostic snapshots and admission bounds are unchanged. |
| State / Generation / Playback epoch / Occluded | Playing or Recovering, actual generation, Windows native playback-instance/rebuild epoch and cached occlusion. Android uses N/A without equivalent measurements; Audio epoch must not be renamed Playback epoch. |

Scheduled frames, Audio epoch, Device played and Configured audio bitrate are
optional platform-specific details, not substitutes for shared measurements.
Windows does not display unmeasured configured audio bitrate or Android-only
counters. Synthetic statistics UI proofs verify native layout and lifecycle,
not live decoder performance, physical scanout, or phone interoperability.

## Network and media

### Receiver media scheduling and latest-frame rendering

Receiver media reading/framing/admission and per-track decoding now use dedicated
thread-affine MMCSS workers by default. Video uses `Playback` at
`AVRT_PRIORITY_NORMAL`; audio retains its existing `Audio` policy. Rendering
and audio output retain their dedicated MMCSS workers. For a process-only
rollback comparison, set `REDRAIN_MEDIA_MMCSS_LANES=0`; `1` explicitly enables
the default. No shared ThreadPool thread is registered. Lifecycle diagnostics
include lane names, native thread IDs and registration/revert outcomes; native
failures surface instead of silently running unregistered.

The initial channel identification, control/UI/recovery coordination and CLR
I/O-completion/kernel/driver internals are outside this guarantee. MMCSS is a
scheduling preference, not a zero-delay or latency guarantee. Sender scheduling
is unchanged by this receiver-only change.

Video decode uses one paced pending-picture mailbox. Catch-up replaces a held
picture only with another already-due picture; an overdue picture receives no
additional grace delay. During DXGI occlusion, pending pictures coalesce without
blocking decode or retiring the renderer's protected recovery picture. Visible
presentation and generation reset restore normal pacing. Video deadlines use
their own source-PTS timeline. Audio recovery trims against its explicit cutoff
and observed played-audio source floor, never advancing video or a detached
clock. Recovered audio does not wait for video time before its first write.
Redraw, recovery and disposal
preserve their ownership rules. D3D11 immediate-context operations are serialized
separately from presentation waits. Audio PCM conversion and WASAPI work no longer
hold the PCM FIFO lock. Health and diagnostic callbacks lease their output and
regulator while running outside producer/control gates. Diagnostic formatting
uses copied state outside playback/device gates, and endpoint enumeration runs
outside the device gate. Short device clock/refill transactions and retirement
joins remain necessary; see
[receiver audio locking](docs/receiver-audio-locking.md).

Receiver queue statistics use incremental ownership/byte accounting and an
ordered PTS index rather than per-mutation queue snapshots/scans. Admission timers
and space notifications are created only when congestion actually requires
waiting. Production independent-budget queues use separate track guards and
space notifications; legacy aggregate-budget queues retain shared accounting.
Session/control liveness, per-track recovery deadlines and native health
observations run independently. Each track has at most one outstanding native
health observation; retirement joins it even if cancellation cannot stop the
native call. Retired-epoch health failures do not terminate a replacement, and
fatal control delivery never waits for playback diagnostic getters. Audio
statistics are published by the refill worker for lock-free UI reads.
Watchdog activity is operation-local, receive counters are track-local,
and their diagnostic text is formatted from snapshots rather than on every
payload read.

### Optional bounded receiver diagnostics

Optional frame tracing remains disabled unless `REDRAIN_VIDEO_TRACE=1`. This does
not disable normal lifecycle/watchdog diagnostics or negotiated telemetry: those
paths still capture bounded counters and immutable metadata on producing threads;
they are not literally free. Production playback UI notifications do not wait
for UI execution or log I/O: at most 32 are pending, with omissions counted in
`uiDiagnosticOmitted` and summarized when the UI resumes. Ordered trace output
retains its separate awaited sink, so a trace dump cannot flood that notification
queue. Optional process-only
`REDRAIN_VIDEO_TRACE_SECONDS` selects 1-600 seconds (default 30).
`REDRAIN_VIDEO_TRACE_STAGES=1` enables stage metadata;
`REDRAIN_VIDEO_TRACE_READINESS=1` and `REDRAIN_VIDEO_TRACE_READS=1` additionally
enable readiness and framing/admission observations when stages are enabled.
Recordings have fixed capacities, explicit overflow/completeness outcomes, and
contain timestamps/counters/identifiers, not media payloads. Exact
`STATISTICS_SAMPLE` records preserve the actual overlay sampling/reset window:
recent skipped percentage is delta-skipped / (delta-presented + delta-skipped).
Read completion is an application observation, not kernel/network arrival;
readiness observation and successful presentation do not prove physical scanout.
Diagnostic perturbation and workload differences limit comparisons.

**Trusted local networks only.** Incoming casts require no approval and custom
TCP/discovery are unauthenticated and unencrypted. Use a trusted Private network
and application-based Windows Firewall rules. TCP listener ports are OS-assigned;
UDP 27183 remains the sender's known discovery listening port. Do not expose
either to the internet. Network access does not grant remote mouse/keyboard control.

Protocol-v4 multicast advertisements require an `instanceId` UUID and the full
displayed `addresses` list. The UUID groups a receiver across port changes,
and each app filters its own identity without hiding other local app instances.
Only the observed packet source is refreshed, and it must be a member of the
advertised address list. Endpoints expire independently after five seconds
using monotonic elapsed time; the receiver entry disappears after its last
endpoint expires. Discovery expiry does not stop an active cast.
Legacy advertisements without an ID or address list are not supported.
The identifier is not authentication.

For Nearby sending, the original address selection is rechecked against live
discovery after the source picker, before each connection attempt, and after
TCP connects. Expired, busy, changed, or conflicting observations are rejected;
Auto tries only addresses from the original selection, while an explicit address
never falls back. This is a best-effort stale-discovery check: an endpoint can
change after the check, and neither discovery nor HELLO authenticates the peer.

Manual IP/port connections keep the entered endpoint without acquiring a
discovery identity. After choosing a missing video source, matching discovery
observations are only busy/self rejection hints; any such claim blocks the
attempt, regardless of discovery order. Hints require the same port and exact
address, including any explicitly entered IPv6 scope. An unscoped link-local
address (including a copied receiver address) conservatively matches equal address
bytes on any discovered interface for busy/self rejection only; it does not select
an interface, acquire a scope or adopt discovery identity. Other conflicting
identities remain separate cards, and discovery expiry does not remove the manual
active control.

The receive engine accepts uncapped (0) or 1–240 FPS requests for hardware H.264, HEVC and AV1, with
optional PCM/Opus audio. The send engine uses Windows Graphics Capture,
hardware Media Foundation H.264/HEVC/AV1, and optional receiver-only audio.
There is no software video or codec fallback. Hardware support is device/driver
dependent. Enabled outgoing audio suppresses local playback and restores owned
mute changes on normal Stop/close/handled failures. A crash or force kill cannot
guarantee mute restoration.

Outgoing audio and video use separate queue/recovery gates. Native audio setup
and failed-audio cleanup run outside those gates; cleanup joins setup/capture
before restoring owned mute changes, without stopping healthy video. Brief shared
lifecycle/CONFIG accounting and complete-frame control-stream serialization
remain; the application is not globally lock-free. Queue diagnostic accounting
is incremental; status descriptions are detached under their lane gate, then
formatted and delivered after release. Actual observation/worker retirement
fences are retained.
Receiver media admission waits for queue space for at most 500 ms, including
V4 recovery lanes. A transient arrival burst does not enlarge the configured
queue budget or trigger recovery by itself. Each retry rechecks the lane's
generation/epoch before insertion; retirement and cancellation discard the
pending admission. Only a final capacity rejection records queue-pressure
telemetry and requests affected-track recovery.
Video keyframe IPC no longer occupies the common heartbeat, and failed video
capture has its own cancellation/retirement path. Actual source/keyframe work
must finish before its resources are released.

Receiver admission is not a throughput certification: actual codec, negotiated SDR
or HDR10 profile, raster and hardware decoding/processing must configure successfully,
and failures stay visible without software fallback or FPS coercion.
The D3D11 video processor uses the session's positive requested content rate for both
input/output descriptors, including rebuilds and resize/rotation resets; these
descriptors are not measured presentation FPS or a conversion to display Hz.
For uncapped requests it uses a nominal 60/1 descriptor hint only; this does not
pace capture, decoding or presentation. The decoder uses packet timestamps and
does not set a frame-rate hint. Statistics show **Uncapped** for the capture limit
while received, decoded and presented FPS remain independently measured.
A 60 Hz panel can present the latest available picture while decoding a faster
stream. Capture, decode and display rates depend on codec, resolution, source
and hardware. The Windows sender defaults to uncapped capture, offers positive
caps through 120 FPS, and preserves existing saved limits. Discovery does not advertise an FPS
capability. HDR AV1 and Qualcomm AV1 sending remain unsupported.

`tools\Test-HighFpsReceiver.ps1 -App <published-exe> -ReportDirectory <new-directory>`
runs a bounded, isolated, loopback-only native receiver proof. Its fresh interactive
desktop gate must pass without waking or unlocking the machine: any visible,
non-minimized foreground window and a visible, non-minimized owned helper are
required. The receiver-only probe injects no input; foreground ownership is
required only for input injection, which this probe does not perform.
It generates one small 640x360 SDR H.264 key picture without capture, replays that
synthetic picture for five seconds each at requested uncapped/90/120 FPS with source-clock
timestamps, and rebuilds native playback halfway through each rate. No audio,
capture worker, user-window capture, remote receiver or HDR/AV1 is involved.
The existing 1 GiB/80%-budget GPU guard, 35-second internal/45-second external
deadlines and owned-process cleanup bound the work. The native JSON reports actual
descriptor rates, decoded/presented rates, drops, original PTS proofs and READY/
surface cleanup. Bounded opt-in successful-present snapshots prove PTS independently
of audio/timeline recording. Control heartbeats are continuously serviced; STOP
serializes with PONG, requires a matching SESSION_END, and retires media before
the control reader/socket. Transport reset or a missing acknowledgement is failure.
Consult that run's report for measured evidence; admission,
configuration and repeated synthetic pictures do not certify sustained capture
or arbitrary codec/resolution throughput, nor require a 60 Hz display to present
90/120 distinct pictures per second.

### Additive receiver options (SCPY v4)

This session-only extension does not change framing, message types, enabled TCP
lanes, media tokens, media flags, generation rules, media quality, permissions
or remote input. It cannot change OS preferences or execute commands.

The sender offers `receiverOptions` v1 with `playbackStats`,
`videoQueueLimitMs` and `audioQueueLimitMs`. The receiver acknowledges the
intersection of that offer and its implemented options. Queue-limit support is
required for every enabled track; `playbackStats` remains optional. The Windows
receiver supports both queue limits, while playback-statistics support depends on
the playback factory.

The SESSION_REQUEST includes a queue-limit selection for each enabled track and
omits selections for disabled tracks. A checked setting and mutual acknowledgement
also include `playbackStats:true`; otherwise statistics remain off. The receiver
must echo the exact selection in SESSION_ACCEPT. Missing queue support, selections
or an exact echo fail the session instead of falling back to a legacy cast.
Recovery rebuilds retain the same immutable request; Stop, failure and detach
clear the overlay and rate baseline. The sender's persisted setting is
`ShowPlaybackStatistics` (strict JSON Boolean, default `false`).

Revision 1 is additive: future stable names and typed request members can be
added without changing it. Unknown supported names and unknown optional request
members are ignored, never activated or treated as authority to change other
configuration. An unknown positive revision is well-formed but negotiates no
options; queue selections without negotiated support are rejected. Without a
common revision providing the required queue limits, casting fails closed.
Known malformed fields remain `PROTOCOL` errors, even without negotiation or
under a future revision. `version` must be a positive exact signed-int32 JSON
integer (`1.0`, strings, overflow and zero are invalid); `playbackStats` must be
Boolean, not truthy/coerced. Capabilities require a `supported` array. Each
envelope is at most 2048 UTF-8 bytes, 16 unique members, and names are 1–64
characters; supported arrays contain at most 16 unique non-control-character
strings. Duplicate envelopes/members/names are rejected. Existing required-field
and transport-override validation remains in force.

Android compatibility evidence is source inspection and Windows-hosted wire
fixtures, not physical-phone validation.

#### General optional feature discovery (SCPY v4)

Control HELLO can include `optionalFeatures:{"version":1,"supported":[...]}`.
The sender lists feature IDs it understands; the receiver replies with the
intersection of that list and its implementations. SESSION_ACCEPT can further
limit this to features actually available in that session. Missing envelopes,
empty lists, unfamiliar feature IDs and unknown positive envelope revisions
mean no mutually supported optional feature, not a failed cast. Senders intersect
acceptance with the negotiated list and clear discovery when the session ends.
This extension does not weaken required V4 recovery, clock or queue contracts.
Ignored revisions must still preserve the common `version` integer and
`supported` string-array envelope, uniqueness and size limits. Unknown-capability
tolerance is not tolerance of malformed JSON or malformed common fields.

IDs name immutable, versioned semantics. Add an ID to advertise a new feature;
remove it from the implementation's list to withdraw support. Never reuse an
existing ID for incompatible behavior. Compatible fixes and implementation
improvements retain the same ID. A breaking feature-contract change requires a
new versioned ID; different versions do not match or automatically downgrade.
An implementation may advertise multiple versions only if it genuinely supports
each contract. IDs match exactly and case-sensitively. The generic parser does
not require changes for each feature. Envelopes are bounded to 2048 UTF-8 bytes, 16 unique members and
16 unique supported IDs of 1--64 non-control characters. Revision must be an
exact positive signed-int32 integer. Malformed or duplicate envelopes, members
and IDs are explicit protocol errors even under an unfamiliar revision.

The [local video cuts](docs/receiver-video-cuts.md) are Debug-only tools and do
not advertise optional feature IDs.

#### Uncapped capture FPS (optional SCPY v4 capability)

Control sender HELLO may offer `"uncappedFps":true`. The Windows receiver always
advertises `"uncappedFps":true` in its control HELLO, even if the sender omitted
the offer or offered false. A present offer must be Boolean; null, numbers,
strings, arrays, objects and duplicate properties are rejected as `PROTOCOL`.
`SESSION_REQUEST.video.maxFps` must be an exact JSON integer from 0 through 240:
0 means uncapped/unknown capture rate, and 1–240 remain capture caps. Negative,
over-range, fractional/exponent, string/coerced and duplicate values are rejected.
Senders must send zero only when the receiver explicitly acknowledges true;
otherwise they must report an update/select-cap error, not silently choose 60.
The Windows sender offers this capability and defaults to zero for new settings;
existing saved positive caps remain unchanged. A receiver without this capability
requires the user to select a positive cap before any SESSION_REQUEST is sent;
the receiver must still support the required track contract.
Both normal and recovery sessions use the same capability gate. Windows capture
pacing is disabled at zero, but encoder credits, bounded surfaces and transport
backpressure remain active. Media Foundation and D3D11 receive a positive nominal
60 FPS media-type hint for uncapped streams, not a capture/encoding throttle.
On Windows builds exposing `GraphicsCaptureSession.MinUpdateInterval`, every
new or rearmed capture session explicitly requests zero update interval. Recent
Windows versions otherwise apply a separate WGC default interval that can limit
capture to roughly 50–60 FPS even on high-refresh displays. Positive FPS caps
remain enforced by the application pacer. Diagnostics report the previous and
effective OS interval, or explicitly report when the API is unavailable.
Actual capture/encoding rates depend on source updates and hardware/driver support;
uncapped does not promise unlimited FPS or physical display refresh rates.
The uncapped FPS extension does not affect audio, video bitrate or resolution.
Updated Android peers implement this extension; the earlier Android inspection
above describes the legacy baseline, not the updated Android behavior.
`--sharing-settings-self-test <report.json>` checks the real isolated settings
dialog, including narrow-layout scrollbar clearance in both reading directions,
audio codec choices without a bitrate input, the default FPS
label, positive presets and a saved custom cap,
without injected input, capture, audio or persisted settings changes. It shares
the assertions used by the full UI self-test.

Native sender validation uses generated GPU frames, not a user's display, audio,
or network receiver. On the tested ARM64/NVIDIA setup, uncapped 640x360 H.264 and
HEVC each encoded 600 frames above 300 FPS with nominal 60 FPS media types,
exact source timestamps, no dropped inputs, and bounded surface/timing queues.
Separate 30/60/120 FPS probes retained their pacing caps. This proves the nominal
hint is not an application encoding throttle on that hardware; it does not
certify other drivers, AV1, larger rasters, or live capture rates.

#### Statistics definitions and limits

The top-left translucent panel is above the video surface, outside HomeScroll,
cannot take focus or intercept input, and is bounded to the client area.
Text is now 16 DIP (formerly 11), with a maximum panel width of 1100 DIP and
height bounded by the available viewport minus 24 DIP. Windows below 800 DIP
wide or 600 DIP tall use 14-DIP text with shorter labels, retaining all statistic
categories and units. Compact V/A means video/audio; Δ means recent delta.
The panel does not scroll or intercept the video's input.
A one-second UI timer runs only for requested, visible reception; off/default
sessions have no statistics timer. No per-frame UI, JSON, extra network traffic,
diagnostic-string parsing, timing-trace enablement or native device polling is
introduced. WASAPI padding/played frames come from already cached output-thread
samples; the overlay never calls COM, DXGI or the playback-position method.

* **Stream:** codec, actual STREAM_CONFIG encoded raster, requested FPS cap
  (not measured FPS), configured video bitrate separately from actual traffic.
* **Playback:** received media-packet, decoded-picture and successful-present
  counter deltas divided by elapsed monotonic time. The first sample is N/A;
  unchanged counters yield zero on subsequent samples. Baselines reset for a
  session, playback epoch, generation, counter regression or unavailable epoch.
  Native redraws are not new presented pictures. Canvas pixels use composition
  scale; DIP dimensions and stream rotation/orientation are labeled separately.
* **Throughput:** payload-byte deltas × 8 / elapsed time, displayed in decimal Mbps for video and kbps for audio,
  excluding TCP/framing overhead; not network capacity or a throughput promise.
* **Video:** decoded/presented/renderer-skipped epoch totals; recent skipped
  percentage = skipped / (presented + skipped). Empty denominators are N/A.
  Skips are not network loss; receive-minus-decode is not loss.
* **Audio:** buffered/target PCM and cached device padding in milliseconds at
  48,000 sample frames/s; inserted-silence/discarded-PCM totals and recent deltas
  use the same units. These are sample frames, not encoded packets. Source
  content PTS and device-played frames are distinct; unavailable values are N/A.
* **Sync:** last cached video source PTS minus WASAPI-played source-audio PTS,
  signed (positive = video ahead), with the current-generation absolute peak.
  It is not end-to-end latency; no AV timing issue is claimed fixed.
* **Queues/connections:** per-track encoded media bytes/entries/PTS span
  (including in-flight media), actual combined queue byte budget and existing
  count/span bounds; decoded PCM is separate. Media age is since the last
  complete received media packet. Control RTT matches one outstanding locally
  generated heartbeat nonce to its own monotonic timestamp; peer ping echoes
  cannot create RTT. Last valid control-message age is separate.
  Recovery generation/state, playback epoch and cached occlusion are labeled;
  an empty queue is not a green health assertion.

`tools\Test-PlaybackStatistics.ps1 -App <immutable-published-exe>
-ReportDirectory <fresh-directory>` runs a fresh Default-desktop/visible-helper/
visible-foreground gate, then a new owned isolated XAML window. It uses typed
synthetic snapshots to check default-off, on, resize, own fullscreen, simulated
recovery baseline reset and Stop/timer cleanup. Native text trimming, unconstrained
desired height and the last character's rectangle are checked at 560×420 and
1100×760 DIP and fullscreen with long synthetic counters. It does not capture any window,
start MFT/audio, inject input, write user settings, or validate real media rates.
See `artifacts\v0.1.20-playback-stats\playback-stats-validation.json` for exact
test/build/native evidence and release limitations. Do not deploy or restart
existing user apps based solely on these bounded proofs.

### Terminal errors and shutdown

Control connects first and is retired last. If a media socket closes cleanly at
a packet boundary, the sender keeps that EOF provisional for at most two seconds
so a valid fatal receiver error on the control connection can explain it.
Only that provisional EOF can be superseded: an earlier capture, congestion,
protocol or transport failure keeps precedence. Peer fatal errors must belong
to the current session and carry a recognized code, a strict Boolean fatal flag
and a bounded, nonempty message. Malformed, wrong-session and nonfatal messages
cannot turn a failure into success or replace a genuine earlier error.

Normal Stop acknowledgements and playback retirement remain separately bounded;
the diagnostic grace does not add a delay to every normal Stop. Started control
frames finish under their existing write deadline instead of being truncated and
reusing a partial stream. Receiver shutdown retires media and playback before
closing control. EOF between packets is distinguished from truncated packet
headers/payloads, which remain protocol failures.

Rejected media handshakes, including late attachments for an ended session, are
reported as connection-local diagnostics. Their wire rejection remains explicit,
but they do not replace READY or the active cast's playback state. Accepted-session
failures and resource cleanup failures remain visible.

If native retirement outlasts its socket-close budget, connection resources and
the session lease remain owned until the pending operations and actual disposal
finish. The receiver reports failed/busy, not READY, during that period. A
noncooperative native component can still retain resources; error delivery after
a native crash or broken control transport is not guaranteed. Late cleanup
diagnostics identify bounded origin/code/type without adding raw peer-message
logging.

### Android video rotation

Receivers negotiate the optional Boolean `videoRotation:true` HELLO capability
when the sender offers it and the local GPU supports video-processor rotation.
Legacy senders keep zero-rotation behavior; nonzero rotation flags without
negotiation, malformed capability values, and reserved flag bits are rejected.

On each `VIDEO_FRAME`, flag bit 0 remains the keyframe bit; bits 1-2 encode
clockwise quarter-turns (0, 90, 180, 270 degrees). The encoded raster, codec
configuration and original PTS are unchanged. FFmpeg copies a per-packet opaque
rotation tag onto the decoded picture, so duplicate timestamps, frame cloning,
redraws and reconfiguration cannot pair a picture with another picture's angle.
Direct3D rotates the NV12 stream on the GPU and letterboxes using the rotated
aspect ratio. No CPU rotation or ignored-angle fallback is used.
The color self-test additionally checks all four angles and the reset to zero
using asymmetric synthetic corner pixels in portrait/landscape viewports, and
verifies per-picture rotation/PTS propagation through all available decoders.
`RedrainCast.App.exe --rotation-self-test <report.json>` exercises negotiated
rotation on real three-socket loopback transport through the hardware decoder
and WinUI presenter, including non-key pictures, a second configuration generation,
reset to zero, fullscreen, Stop and return to READY. It uses only generated video;
it does not claim that a physical Android cast has been tested.

### Independent track recovery v2

Both control HELLOs must explicitly acknowledge Boolean `streamRecovery:true`
and integer `streamRecoveryVersion:2`. An unsupported offer does not negotiate
recovery; an explicit true acknowledgement with a missing or incompatible
revision is rejected. Dual-track casting requires recovery v2; single-track
casting can proceed without it. There is no shared-reset v1 fallback.

Recovery uses session-scoped STATUS packets with header track/generation zero,
PTS -1 and flags zero. Every recovery STATUS, including KEY and COMPLETE,
requires `state`, a string `message` of at most 2048 characters, a track (1 video,
2 enabled audio), and that track's positive sequential signed-int32 generation.
REQUEST has no proof. Video KEY and COMPLETE carry the exact `keyPtsUs` sent
for that generation; audio COMPLETE carries `audioPtsUs` and no video-key
dependency. Timestamps are canonical nonnegative signed-int64 decimal strings.
Valid stale generations are ignored, future or conflicting proofs fail, and
matching duplicate proofs are idempotent.

Video and audio have independent bounded queues, generations, workers and
first-unresolved ten-second deadlines. Pressure or reconstruction on one track
does not intentionally reset or gate the healthy track. Initial startup and
subsequent recovery wait only for the affected track's READY, never an all-track
barrier. Retrying, configuration, READY and proof receipt do not extend a pending
deadline. A started transport frame completes before another frame or Stop;
failed writes retire the transport.
For v2, a receiver-initiated Stop allows up to 22 seconds after its STOP frame
is written for started media/control writes (each bounded to ten seconds) and
SESSION_END to finish. Sessions without recovery retain their two-second acknowledgement
bound. This does not extend any media recovery deadline.

Video resumes from a verified fresh random-access picture with matching codec
configuration; decoded KEY and COMPLETE prove the exact sent key. A valid proof
is not rejected merely because decoding or transport delayed its receipt. Audio
recovery keeps the negotiated format. RAW retains its existing source cutoff and
PCM trimming. For compressed audio the COMMIT marker identifies the first encoded
access unit; it is not a decoded-source cutoff. COMPLETE echoes the marker and
nonce after a decoded-content write, with a matching sender media write. Neither
the estimated audio clock nor this lifecycle signal proves native presentation
or acoustic output. Temporary A/V mismatch is not itself a reason to reset either
track.
V4 isolates recoverable media/native faults to the matching lane; invalid
protocol/control identities remain fatal. Deliberate fault injection remains a
test operation. Local scheduling and ownership tests do not establish native
hardware behavior or bilateral interoperability.
Resampling may consume tiny source intervals without producing an output frame;
those intervals are retired without inventing output spans or failing playback.

The isolated Windows capture worker is prepared before connecting to the receiver,
under a separate 30-second bootstrap bound. Its private `RCW2` READY handshake
validates the fixed codec and raster and confirms console/COM, source metadata,
GPU and encoder initialization only: no WGC
capture session or audio capture starts during preparation. The parent sends START
only after receiver acceptance and media attachment; initial CSD and picture PTS
come from real encoder output after START. Rejection, cancellation and parent exit
retire the prepared worker through the existing owned job and bounded Stop path.
Cold runtime loading (including launch from a network share) therefore does not
consume the unchanged ten-second first-unresolved media/recovery deadline.
The private worker command also requires `--prepare`; older helpers reject the
extra argument before opening a capture source rather than starting capture early.

Windows sends PCM in packets of at most 120 ms, preserving source sample
timestamps. Midstream Opus reconstruction does not reapply initial pre-skip.
The native recovery self-test uses an owned animated window, H.264 hardware and
generated PCM; portable socket regressions use explicitly fake codecs. Neither
substitutes for a physical Android interoperability test.
Native recovery probes require generation-local decode/presentation deltas and
a presented source timestamp at or after that generation's verified key; prior
generation lifetime counters cannot satisfy recovery success.

Prior art inspected: scrcpy's [demuxer](https://github.com/Genymobile/scrcpy/blob/a60891aea193d92e7e5c3942700eca63f9d19a5f/app/src/demuxer.c),
[decoder](https://github.com/Genymobile/scrcpy/blob/a60891aea193d92e7e5c3942700eca63f9d19a5f/app/src/decoder.c)
and [frame buffer](https://github.com/Genymobile/scrcpy/blob/a60891aea193d92e7e5c3942700eca63f9d19a5f/app/src/frame_buffer.c).
Independent demux/decode and replacing already-decoded pending frames are useful;
this negotiated recovery protocol is not claimed to be scrcpy's protocol/policy.

### HDR displays

Windows HDR can stay enabled. HDR sources use floating-point scRGB capture
(80 nits per linear 1.0), followed by reference-generated BT.2390 tone mapping
and perceptual gamut conversion on Direct3D. A GPU histogram measures the
content's peak rather than assuming the monitor's peak is the video peak.
The 99.995th percentile rejects isolated extreme pixels; small changes are
smoothed while scene cuts react immediately. Eight 65-cubed transform banks
cover 100-10,000 nits, with tetrahedral color interpolation and smooth
interpolation between peak banks.

The old fixed shoulder and blanket division by Windows' SDR-white setting
are removed. SDR sources retain their existing BGRA8 conversion path.
The SDR path signals BT.709 primaries, transfer, matrix and limited range.

For a desktop (not a window), selecting HEVC enables native HDR10 when the
source display currently has HDR enabled and the receiver explicitly acknowledges
a usable HDR10 playback mode. Capture remains FP16 scRGB; a GPU conversion produces
limited-range P010 with BT.2020/PQ signaling for hardware HEVC Main10 encoding.
No codec is silently substituted. H.264, AV1, window capture and older/incompatible
receivers retain the existing SDR behavior. Known AV1 exclusions still apply.

Native HDR10 sharing remains enabled when display-reported desktop color-volume
metadata is missing, invalid, or cannot be represented after quantization. The
sender logs the omission and sends HDR10 without optional static metadata; it
does not clamp luminance, substitute BT.2020 mastering primaries, or invent
mastering/content peaks. Source closure, unavailable displays, and HDR-active
state changes remain errors requiring restart rather than silently switching
native sharing to SDR.

HDR is an optional version-1 capability of SCPY wire version 4. Discovery carries
`receiveCapabilities`: complete codec/profile/color tuples, current
`nativeHdrAvailable` (Boolean or unknown), and verified `hdrToSdr` capability.
The connection HELLO rechecks support, the request and acceptance agree on an exact
`videoColor`, and every video configuration/recovery generation repeats it.
Missing support or acknowledgement never permits sending HDR optimistically.
Discovery remains limited to 1024 bytes; decoder and display probes are cached,
not repeated on every multicast offer. HDR-eligible capture sources negotiate color mode
from the live receiver HELLO before preparation. A validated HDR capability v1
reply allows the current receiver's 45-second setup deadline. Legacy receivers
(or unknown capability revisions) use an SDR-only preflight: the sender closes
that connection without SESSION_REQUEST or capture, prepares once within the
separate 30-second capture-preparation budget, then reconnects and renegotiates
recovery and receiver options under a fresh 10-second setup deadline. Late HDR
capabilities do not upgrade already-prepared SDR resources. Nearby instead has
one absolute 10-second setup deadline starting when connecting begins, with no
HDR extension and no control reconnect or address fallback after the first
successful control TCP connection. Non-HDR-eligible sources retain
preparation before connecting; capture starts only after SESSION_ACCEPT.
While preparing on the negotiated control connection, the sender services setup
PING/PONG with session zero and exact signed-int32 nonces. The same reader carries
any partially received frame into session acceptance and handles queued setup
liveness before SESSION_ACCEPT, without extending setup deadlines. Invalid setup
identity, malformed liveness and unexpected controls remain protocol errors.
The shared [HDR wire fixture](protocol/fixtures/hdr-video.json) gives the exact
tuple and integer metadata units, including chromaticities normalized to 50,000
and minimum mastering luminance in 0.0001-nit units.
Wire metadata must agree exactly. Decoded mastering chromaticities allow at most
one 1/50,000 unit of hardware requantization from Media Foundation's float
primaries; larger differences remain fatal, as do mismatched luminance bounds,
content light levels or coded BT.2020/PQ color information.
Minimum mastering luminance is also limited to 65,535 of those units (and cannot
exceed the maximum), preserving Android's CTA-861.3 unsigned 16-bit descriptor
without truncation; the usual 0.005-nit value remains 50.

Windows receiving uses hardware HEVC Main10/P010 decoding and high-precision
Direct3D presentation. HDR-enabled displays use native HDR presentation; SDR outputs
use explicit GPU tone/gamut mapping rather than relying on Windows' clipping.
Moving the receiver or toggling HDR changes the local output policy without
changing the encoded stream. A window spanning displays uses its primary output;
identical native HDR on mixed HDR/SDR displays is not promised.
Turning HDR off on the sending display during a native-HDR cast requires restarting
the cast rather than reinterpreting SDR frames as HDR.

Native HDR output requires Windows HDR to be active on the current monitor and a
finite DXGI monitor peak luminance between 80 and 10,000 nits. If that peak is
missing or invalid, RedrainCast does not guess a display limit: it explicitly uses
the hardware-verified local HDR-to-SDR BT.2390/BT.709 renderer, reports the reason,
and advertises `nativeHdrAvailable=false` while HDR10 reception remains available
only after the local decoder/converter preflight succeeds. This changes only the
application's output; Windows HDR settings, encoded network video, and decoded HDR
source data remain unchanged. Existing monitor/display notifications refresh the
cached policy and restore native output when a valid peak becomes available.
Physical HDR panel appearance is not verified by these automated checks.

Transient DXGI display-detection or monitor-metadata failures (for example while
moving the window between monitors) leave the Windows HDR setting unknown and
disable native HDR output without guessing monitor luminance. Once the GPU HDR
renderer has passed preflight, HDR10 reception remains available and an active
HDR stream uses explicit BT.2390/BT.709 SDR tone-mapping; an unverified renderer
is not advertised as supported. A later valid display query restores native HDR
with the validated 80-10000-nit DXGI peak without restarting the decoder or
session. Actual GPU rendering, device-removal, or swapchain failures remain fatal.
Playback statistics reflect the output only after successful rendering; these
checks do not verify physical HDR-panel appearance.

Display-policy and viewport updates share an immutable pending presentation request.
The renderer captures that request before presenting or redrawing and acknowledges
only the exact request successfully submitted; busy, occluded, failed, or superseded
attempts cannot consume newer updates. On a static desktop, the retained last decoded
frame is redrawn with the latest HDR/SDR mode, validated monitor peak, and viewport
without requiring another network frame or repeated metadata query. A held
not-yet-due picture does not block this retained redraw; redraw does not admit the
held picture or replay protected recovery proof. Display queries
retain cached renderer verification, output statistics describe the last successful
presentation, and UI updates never wait for the native decode/render gate. The
encoded HDR source and Windows HDR settings are unchanged.

Static metadata, when available, describes the desktop's source display color
volume, not the original video's mastering display. Unknown content-light levels
remain unspecified. Composed desktop capture cannot recover original Dolby Vision
or HDR10+ dynamic metadata. Native HDR still depends on the actual device/driver,
decoder, output display and rendering path; capability lists are not a guarantee
of real-time throughput or visually identical output. Android receivers need the
compatible negotiated HDR implementation and an HDR-preserving SurfaceView path;
universal uninterrupted Android HDR-to-SDR fallback is not assumed.

Video pixels stay on the GPU. Every fourth frame, the GPU copies only a
256-bin luminance histogram (1 KiB of aggregate metadata) for asynchronous
CPU analysis. The initial histogram is awaited to avoid an incorrectly exposed
first frame. Subsequent reads are nonblocking; no video pixels are read back
or processed on the CPU in production.

The display/window selector is target-aware instead of using the opaque system
picker: it retains the selected monitor/window identity so HDR settings are read
from the correct display, including a captured window moved between monitors.
The capture pipeline checks color settings every 500 ms and recreates its frame
pool/converter when needed. It never toggles the user's HDR setting. Missing or
out-of-range display white/peak values are logged and represented as unknown;
they are not used by the content-measured tone mapper. HDR mode and floating-point
capture are preserved, never replaced by clipped 8-bit capture. Explicit invalid
values passed directly to the color model still fail validation.
Protected/minimized windows remain subject to Windows capture restrictions.

### Isolated production capture

Worker bootstrap diagnostics identify entry into managed capture, source opening,
display-color/device initialization and each hardware encoder setup stage.
If no bootstrap entry appears after the child starts, the log does not establish
an encoder failure: the child may be stalled before managed worker entry.

Normal Send starts a second process of `RedrainCast.App.exe` with
`--capture-worker`. The app's custom entry point routes that mode directly to
the capture worker before initializing WinUI, so both processes share the same
apphost, dependency graph and runtime configuration without starting a second
UI or packaging a dedicated worker executable. The entire published folder is
required. The existing native WGC/D3D11/Media Foundation path and BT.2390 mapping
are preserved; standalone FFmpeg capture is not part of the sender.
Only compressed packets cross the pipe, with original absolute QPC timestamps.
Audio still uses the normal sender's WASAPI path and shares that clock.
Capture owns a persistent thread with a WinRT dispatcher and message pump,
including while waiting for frames. This fixes the reproduced first-frame-only
stall in the headless worker; waiting never abandons the capture thread's queue.

NV12 surfaces are recycled only after Media Foundation releases a tracked input
sample, not merely when an encoded output arrives. The pool is bounded to 32
surfaces, targeting 128 MiB of nominal pixel storage with a minimum of one surface
(a single large surface can exceed that target); video-processor views are cached
only for those surfaces and the current stable input. This reduces allocation
churn but does not prove that the earlier HDR/AV1 watchdog reset is fixed.
The worker checks DXGI usage against 80% of its segment budget and a 1 GiB total
GPU-usage limit; the parent checks worker private memory against 1 GiB. Guard
failures report errors, rather than lowering quality or changing codecs.
These guards and process isolation cannot prevent a kernel graphics-driver hang.
DXGI checks observe current usage at startup and once per second; they are not
allocation reservations. Raw capture buffers, the latest-frame copy, HDR
conversion resources and encoder/driver allocations are outside the NV12 pool's
nominal-storage target and can increase usage between checks.

The parent bounds startup and stalled-video waits, allows idle unchanged windows
only with fresh capture-status reports, and bounds Stop before terminating its
owned worker. A kill-on-close Windows job also prevents an orphaned capture worker
when the parent exits. Qualcomm AV1 is rejected because of incompatible hidden/
reordered frames. HDR-to-SDR AV1 sending is temporarily rejected on every adapter
pending stability validation; H.264 and HEVC remain available. No codec is silently
substituted, including when a previously saved setting is unsupported.
The codec picker and outgoing session display use **H.264 / H.265 (HEVC) / AV1**;
the internal HEVC protocol value remains `h265`.
Sharing settings hide AV1 for both Qualcomm vendor IDs and for a selected HDR
source on any adapter. Without a selected source, other adapters may still list
AV1 with an SDR-only notice. This filters known incompatibilities, not actual
hardware encoder availability or codec/FPS/resolution certification. Adapter
metadata comes from the same default hardware D3D11 device path as capture;
metadata-query failures are reported rather than assumed to mean SDR/support.
An unavailable saved AV1 choice leaves the selection empty and requires an
explicit supported choice before Save; opening settings or Cancel never rewrites
it. Save refreshes adapter/source metadata, and capture retains its own guards.
The manually verified NVIDIA SDR AV1-to-Surface direction does not establish HDR
stability or Qualcomm AV1 sending support. HDR AV1 remains disabled; the earlier
watchdog failure is not proven fixed.
Capture-start color is revalidated before creating its frame pool or converter
and starting the encoder, closing an SDR-to-HDR admission gap after construction.
Periodic color-change validation still precedes pool recreation and encoder reuse.
This closes a policy bypass, not the unproven HDR/AV1 watchdog failure.
Stopping media does not cancel an in-progress control frame: a queued Pong must
finish intact before the Stop acknowledgement uses that same control connection.
Selected audio bootstrap admission also recognizes a normal stop before media
tokens are canceled. Only its explicit stop-admission cancellation is expected;
unrelated cancellation, timeout, I/O and protocol failures keep their existing
handling.

The entire home page scrolls at short window heights, including long error
details, both responsive cards and the version/help footer. Headers and footers
can scroll out of view; receiving video stays outside this scroller. Keyboard
Tab navigation brings home controls into view without changing playback shortcuts.
`tools\Test-HomeLayout.ps1 -App <published RedrainCast.App.exe> -ReportDirectory <fresh directory>`
requires a fresh Default-desktop/visible foreground owned-helper gate, AC power,
no capture workers or active app peer connections, and launches
`--layout-self-test <report.json>`. This opens only an isolated loopback-ready window,
checks short stacked/two-column layouts with the error banner closed and with
32 synthetic AV1 failure lines. It also checks the public capture-item HWND getter,
retention of the original item, source-monitor color metadata, source-closed
cancellation and stale-handle rejection using one generated 640×360 owned window.
It never opens the system picker or compatibility chooser and never starts a
capture session. Natural picker selection, native picker cancellation UI and real
display selection remain manual checks. No encoder, audio or saved settings are touched.
Cancellation requests the native picker's cancellation, but retains ownership
until its actual WinRT operation completes before calling `Close`. A late result
after role/lifetime cancellation is discarded. WinRT does not promise immediate
native UI dismissal; app shutdown waits for that tracked operation rather than
closing it prematurely or abandoning it.
Its 45-second deadline is supplemented by a 60-second external launcher timeout;
it tests native scrolling and injected Tab navigation (only while its exact HWND/PID
owns foreground), not physical wheel/touch input. It aborts without injecting keys
if another window takes foreground.

`tools\Test-AppPeers.ps1 -App <published RedrainCast.App.exe>` opens two separate
app UIs and the sender's capture worker, exercising normal Send, real three-TCP
hardware playback, fullscreen, both Stop directions, released surfaces/child exit,
and return to READY. The test captures only its own animated window, sends no
audio and uses loopback by default; reports go to a fresh per-run local directory.
The acceptance-only harness optionally supports `-SilentPcm -DurationSeconds 300
-SampleSeconds 5`. It sends generated zero PCM (48 kHz stereo s16le), never desktop
audio or a microphone, through the real receiver WASAPI output. Normal Send is
unchanged. Duration is zero (the original sixty-frame proof) or 60–600 seconds;
only the self-test outer deadline becomes duration + 75 seconds. Production
preparation/media deadlines and quality settings are unchanged.

For a bounded process-only timing investigation, add `-Timeline -SilentPcm
-DurationSeconds 60` (direct CLI: `--peer-timeline`). This flag is rejected outside
the isolated peer test, or without generated PCM and a sixty-second duration.
Each process preallocates at most 262144 numeric events (about 22 MiB), without
payloads, disk I/O, JSON, observer callbacks or waiting in the recording path. Recording
uses atomic reservations; overflow is counted and makes the trace incomplete.
After media workers stop, each role saves its own `*-timeline.json`, including
PID, managed thread ID, QPC frequency/timestamps, attempted/dropped events and
aggregate/maximum recording ticks. These instrumentation times are not proof
of global OS saturation, and do not include all call-site/atomic tail overhead.
QPC differences are comparable only on the same host. Use session/track/generation
and source PTS, not unrelated lifetime maxima, to correlate stages.

### Known issue: receiver A/V timing

Surface playback can exceed the 250 ms A/V skew check. The 2026-11-06 fixed-order
Audio/Pro Audio localhost experiment showed no improvement: absolute skew p95 was
201586/239385 us and peak was 245450/294187 us. The experimental role option and
its code have been removed; all audio workers retain `Audio` scheduling.
Historical A/B reports and immutable candidates remain evidence, not supported
runtime options or release acceptance.

The historical sampling experiment's largest output intervals consumed the worker's own CPU with no recorded
GC pause, but the exact consuming code remains unidentified. The earlier 109 ms
post-wait gap did not recur; do not treat these as the same event. The A/V timing
issue remains open; no buffer, timestamp, codec or quality-limit workaround has
been applied.

Stages cover source PCM receipt, TCP write begin/end, complete socket reads,
admission, queue admit/take, decode/push and output wake/pull/write. Output pull
begin A/B/C/D are requested/buffered/padding/target frames; pull end are
total/content/inserted-silence/output-start frames. Each output span carries
first/end source PTS and output-start/count, retaining discontinuities. Write
events carry output-start/count. Wake precedes the played-position query;
position carries played source PTS/content frames. Wait begin/end delimit the
WASAPI event wait (end A: 0 signaled, 258 timeout, -1 cancellation);
real video presentation carries video PTS, played audio PTS, content frames and
signed skew. Stage enum values are serialized numerically. A failed/interrupted
run or missing stage/partner remains incomplete evidence, even without overflow.
The sender's separate twelve-second unchanged-window survival phase is retained.
For isolated static-before-capture startup coverage, run `tools\Test-AppPeers.ps1`
with `-StaticSource -SilentPcm -StopSide sender-stop`. Only this bounded loopback
probe uses a one-frame hardware decode/presentation requirement; the normal
animated sixty-frame proof is unchanged. The owned 640-pixel H.264/20-fps source
never animates, and audio is generated silent stereo PCM (not device capture).
Random-access control requests wake idle capture independently of WGC arrival
counters. If no real input is pending, capture replaces its owned WGC session and
frame pool together once per admitted request after fresh
color/size admission, retaining the new WGC frame's original SystemRelativeTime.
Duplicate requests coalesce with the existing 500-ms sync limit; no cached-frame
retimestamping, encoder restart, quality changes or recovery deadline relaxation
is used.
The flag changes no media queues, deadlines, quality settings or firewall rules.

The one-off native output-thread CPU/cycle/GC sampling experiment has been
removed. Bounded wake/wait/source-PTS stage markers remain for reusable peer A/V
timelines, without native thread probes or changes to audio scheduling.

Direct cross-PC roles additionally accept the exact receiver IPv4 after the Stop
side, then `--peer-duration-seconds 300 --peer-silent-pcm --peer-sample-seconds 5`.
Use fresh shared report directories, exact endpoint instance IDs, interactive
owners, and sequential sessions. The sender checks that its synthetic capture
HWND belongs to its PID and is visible/not minimized before selecting it. An
unlocked Default input desktop and visible owned test window are sufficient for
the helper gate; Windows foreground-focus arbitration is not a failure.

Reports retain actual presentations, decoded/hardware frames, WASAPI content
frames, first source audio PTS, clock-source diagnostics, AV skew, skipped frames,
audio silence/drop counts, five-second private/working-set samples with a
15-second warmup baseline, and Stop/READY/child/surface cleanup evidence. The app
guard is 2 GiB private memory and the existing worker cap remains 1 GiB. GPU bytes
are explicitly null with a reason when unavailable; an external LAN orchestrator
may query PID-scoped GPU counters and enforce a combined GPU cap. Never interpret
missing counters as zero. Keep acceptance builds in separate output directories,
not the immutable release candidate.

Stability reports also retain session/generation ownership, playback epoch
transitions, and signed A/V samples taken at a real video presentation against
the WASAPI-played source-content PTS (positive means video is ahead). Sample age
is explicit; received audio packet PTS is not a played position. A temporary
surface detach is allowed only during recovery of the same receiving session.
Native counter resets are epoch-aware, but reconstruction alone never resets
the five-second decode/presentation/source-audio progress bound. Sender transport
diagnostics record queue depth/bytes/PTS, capture receipt gaps, gate waits and
TCP write durations, including a snapshot before a pressure-triggered reset.
These measurements do not compare wall clocks between computers.
The isolated silent-PCM source samples its pacing clock once per packet, so
crossing a scheduled deadline cannot pass a negative duration to `Task.Delay`.
Late packets retain their original source PTS; pacing does not rewrite timestamps
or expand the media queues.
Playback measurements are retained before Stop; disposed audio counters cannot
replace live content/silence/drop totals with zeros. The separate
`avWithin250ms` field distinguishes measured A/V quality from functional session
survival. Samples include receiver read/admission/queue timing, process CPU time
and thread-pool state. Receive gaps of at least 100 ms retain scheduling context
at the largest gap, without introducing additional live socket-stat queries.
Recovery preserves the native audio-decode worker's existing MMCSS thread scope.
That scope belongs to the track pump, survives native output reconstruction, and
is reverted on the same worker thread at shutdown; it is not an audio-device lease.

The 2026-11-06 controlled validation is **not release acceptance**. Although all
695 portable tests and ARM64/x64 publications passed, a Surface local-loopback
300-second run still reached +258,092 us steady A/V skew, exceeding the 250 ms
check. The synthetic pacing race and lost recovery audio-thread scope are fixed,
but the broader physical A/V degradation remains unresolved. Fresh cross-PC
validation is also blocked by missing approval for the new receiver executable
paths; no firewall permissions were changed. Silent PCM does not establish
audible quality or optical synchronization.

`tools\Test-AppLanPeers.ps1` provides that controlled LAN orchestration. Specify
`-App`, `-RemoteApp`, `-LocalAddress`, `-RemoteAddress`, a new `-ReportDirectory`,
and its existing interactive-user-accessible UNC `-SharedReportDirectory`.
The remote bundle must already be deployed; the script checks matching app,
protocol and worker SHA-256 hashes, resolves the current Explorer owner, and
uses least-privilege interactive scheduled tasks. It never grants firewall
permissions, unlocks a desktop, captures existing user windows, or scans ports.
Default `-Repetitions 3` runs sender/receiver/sender Stop in each direction.
After short sessions pass, `-SilentPcm -DurationSeconds 300 -Repetitions 1`
runs five-minute A/V sessions sequentially. PID-scoped dedicated plus shared GPU
counters have a 1 GiB combined per-host test guard when available; unavailable
counters retain null and the query error, while existing native GPU guards remain
unchanged. External samples target five-second intervals; their recorded UTC
timestamps remain authoritative if management/counter queries take longer.

This does not validate LAN discovery/firewall, different GPU drivers,
cross-machine clock alignment, audible quality, desktop muting, optical latency,
or full-resolution HDR stability. Silent PCM proves servicing, not audibility.
Local ARM64 and x64 runs each presented at least 60 frames per Stop direction,
returned all tracked surfaces, exited the worker, and restored READY. Observed
Stop times were 155-352 ms. The x64 run also recorded more than 12 seconds waiting
for an unchanged source without incorrectly ending the session. These are local
release-candidate checks, not a substitute for physical cross-device validation.

For an explicitly controlled two-PC check, run
`--peer-self-test receiver <fresh-shared-report-directory> sender-stop <receiver-IP>`
on the receiver and the matching `sender` command on the other PC. Both instances
must use the same report directory and receiver IP. The optional IP changes only
this owned-window test destination; reports identify non-loopback runs explicitly.
Capture remains limited to the test's own small H.264 window, with audio disabled.
Use `receiver-stop` with a separate fresh directory for the opposite Stop direction.
An acknowledged receiver Stop may precede shared-file visibility; the sender still
requires the actual sixty-frame playback report within the existing test deadline.

Custom TCP is the only media transport. Windows sends and receives PCM (`raw`)
or Opus (`opus`). Requests specifying unsupported audio codecs are rejected
with `UNSUPPORTED_CONFIG`; no other codec is substituted.
There is no transport selector,
alternate transport backend or MP4 muxer. Old settings selecting an unsupported
transport report an explicit load error; open Settings and save to replace them.
Legacy TCP settings retain their existing sharing values.

SCPY v4 uses a control TCP connection (bidirectional) and one media
TCP connection for each enabled track (sender to receiver), all to the same
OS-assigned receiver port. Disabled tracks do not attach idle sockets.
Media configuration travels on its matching
media connection; readiness, heartbeat and Stop acknowledgements stay on control.
Independent socket readers/writers keep a blocked video transfer from directly
blocking audio or control. All connections still share available network bandwidth.
Timestamps, not cross-socket arrival order, synchronize audio and video.

The control connection negotiates the session first. `SESSION_ACCEPT` includes
a random 256-bit `mediaToken`. Control remains responsive while media connections
attach, so a receiver Stop cancels setup and is acknowledged before cleanup.
Each media connection starts with a `HELLO` using
the accepted session ID and
`{ role: "media", channel: "video" | "audio", token, incarnation }`.
The ACK identifies both channel and incarnation before media starts. Unknown
sessions and stale/equal lane incarnations are rejected; a newer incarnation
replaces only its own track. Enabled tracks must start independently, without
waiting for a sibling's configuration or readiness. Control loss or Stop ends
the session; complete track-local retry and retirement behavior remains under
validation. The token pairs
sockets only: it is not user authentication and traffic remains unencrypted.
This replaces the previous single-connection layout without a legacy fallback;
both peers must use SCPY v4 framing and lane identity.
An attachment matching a session that is stopping is rejected with
`SESSION_ENDED` and that session's ID. Only this rejection may be treated as
normal cleanup after an acknowledged receiver Stop; malformed replies, unrelated
rejections and connection failures remain visible errors.
During recovery setup, a valid matching attachment rejection is held separately
from terminal failures for the existing two-second Stop acknowledgement budget.
Success requires the control reader to confirm that session's receiver Stop and
successfully send SESSION_END; SESSION_END alone is not Stop proof, and independent
control or acknowledgement failures are never suppressed.

Receivers offer discovery using source-bound IPv4 multicast `239.255.83.67`
and IPv6 multicast `ff12::d343:5243` on UDP 27183, with TTL/hop limit 1.
Each eligible multicast source sends the displayed address list immediately
and approximately every two seconds with bounded jitter. On Wi-Fi and wired LAN,
the IPv6 addresses and offer sources are link-local rather than ULA/global;
other interface types retain the existing non-link-local IPv6 policy.
Wire address literals omit receiver-local IPv6 scope IDs. Senders match the packet
source by address bytes and retain their own ingress network/interface context;
receiver-local scoped identities and native multicast interface selection stay local.
Only listener-covered, multicast-capable paths
send offers. There is no broadcast fallback. Snapshots exceeding 16 addresses
or 1024 serialized bytes disable automatic offers with an explicit warning,
without truncation; address refresh and manual TCP connection remain available.
Normal receivers listen on both IPv4 and IPv6. The displayed address list
does not change listener binding.
Startup logs record the actual TCP bind separately from displayed local candidates;
the bind address, routing, and firewall rules determine whether a candidate is
reachable. Explicit IPv4-only binds do not accept IPv6 just because it is listed.
Android interoperability requires a companion implementing the agreed enabled-lane
layout and SCPY v4 framing, not
Miracast, Google Cast or an arbitrary smart TV receiver.

### Receiver address classification limits

The display excludes IPv4 `0.0.0.0/8`, loopback, multicast, reserved/broadcast
addresses, the non-routed `192.0.0.0/29` service-continuity range (including CLAT
`192.0.0.2`), dummy `192.0.0.8`, and NAT64/DNS64 discovery-only
`192.0.0.170`/`192.0.0.171`. This is a bounded display filter, not an Internet
routability test or a complete special-purpose registry filter. Private,
shared/CGNAT and IPv4 link-local addresses remain eligible, as do globally usable
special-purpose exceptions such as `192.0.0.9` and `192.0.0.10`.
See [RFC 7335 §§1–4](https://www.rfc-editor.org/rfc/rfc7335.html#section-1)
and the [IANA IPv4 special-purpose registry](https://www.iana.org/assignments/iana-ipv4-special-registry/).
Binding and IPv4-first display ordering are unchanged.

**IMS limitation:** the current .NET/IP Helper address enumeration and
[`MIB_IF_ROW2`](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/ns-netioapi-mib_if_row2)
hardware metadata do not classify a unicast address as IMS-only. Windows defines
[`WwanContextTypeIms`](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/wwan/ne-wwan-_wwan_context_type)
for mobile-broadband contexts, not as a per-address flag in these APIs.
Without a verified context-to-address association, IMS-only addresses cannot
safely be hidden. Adapter names, descriptions and cellular types are not evidence;
normal cellular Internet addresses remain eligible.

**IPv6 privacy limitation:** all otherwise eligible non-LAN IPv6 addresses are retained;
no stable-over-temporary preference is applied. Windows supports temporary
addresses, but a reliable per-unicast privacy classifier has **not been verified
in the documented contracts reviewed below**. This is not a claim that no such
Windows facility exists.

The native APIs and other public surfaces were checked, not just .NET:

- [`GetAdaptersAddresses`](https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-getadaptersaddresses)
  returns adapter records whose `FirstUnicastAddress` list contains
  [`IP_ADAPTER_UNICAST_ADDRESS_LH`](https://learn.microsoft.com/en-us/windows/win32/api/iptypes/ns-iptypes-ip_adapter_unicast_address_lh).
  Its documented per-address `Flags` are `IP_ADAPTER_ADDRESS_DNS_ELIGIBLE`
  (legal to appear in DNS) and `IP_ADAPTER_ADDRESS_TRANSIENT` (**cluster**
  address, not a privacy classification). The latter is also exposed by
  [`.NET IsTransient`](https://learn.microsoft.com/en-us/dotnet/api/system.net.networkinformation.ipaddressinformation.istransient).
  [`SuffixOrigin.Random`](https://learn.microsoft.com/en-us/windows/win32/api/nldef/ne-nldef-nl_suffix_origin)
  means a random source;
  [`PrefixOrigin`](https://learn.microsoft.com/en-us/windows/win32/api/nldef/ne-nldef-nl_prefix_origin)
  identifies prefix acquisition, such as RA or DHCP. Neither contract promises
  that a random/RA address is temporary rather than stable.
- [`GetUnicastIpAddressTable`](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/nf-netioapi-getunicastipaddresstable)
  (Vista+) returns
  [`MIB_UNICASTIPADDRESS_ROW`](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/ns-netioapi-mib_unicastipaddress_row)
  entries: address, interface LUID/index, origins, lifetimes, prefix length,
  `SkipAsSource`, DAD state, scope ID and creation timestamp. These documented
  fields do not provide an explicit temporary/privacy flag. `SkipAsSource`
  concerns source-address use (and DNS/name-resolution behavior), not privacy
  or inbound reachability. Even
  [`NotifyStableUnicastIpAddressTable`](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/nf-netioapi-notifystableunicastipaddresstable)
  uses "stable" to mean preferred DAD state for ordinary unicast addresses,
  not non-temporary privacy status.
- Windows Runtime's
  [`NetworkInformation.GetHostNames`](https://learn.microsoft.com/en-us/uwp/api/windows.networking.connectivity.networkinformation.gethostnames)
  returns local host names;
  [`HostName.IPInformation`](https://learn.microsoft.com/en-us/uwp/api/windows.networking.hostname)
  leads to [`IPInformation`](https://learn.microsoft.com/en-us/uwp/api/windows.networking.connectivity.ipinformation),
  whose documented properties are `NetworkAdapter` and nullable `PrefixLength`.
  This association/prefix contract does not expose a privacy classification.
- NetTCPIP's
  [`MSFT_NetIPAddress`](https://learn.microsoft.com/en-us/windows/win32/fwp/wmi/nettcpipprov/msft-netipaddress)
  CIM class (Windows 8+) documents `Type` as **Unicast/Anycast**, not
  Public/Temporary. Origins, address state, preferred/valid lifetimes and
  `SkipAsSource` are separate properties; `SkipAsSource = true` prevents
  outgoing source use unless explicitly requested.
  [`Set-NetIPAddress`](https://learn.microsoft.com/en-us/powershell/module/nettcpip/set-netipaddress)
  exposes lifetime setters independently of origin filters. Finite lifetimes,
  random suffixes and RA origin, separately or combined with `SkipAsSource`,
  are not a verified privacy classifier.
- The [`netsh interface` reference](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/netsh-interface)
  documents `ipv6 show addresses` and temporary-address generation settings
  under `ipv6 set privacy`. Those settings establish that temporary-address
  support exists, not which individual address is temporary. The reviewed
  reference does not define a supported machine-readable Public/Temporary
  output-field contract or its mapping to a native per-address flag. Such a
  classifier remains unverified here; the app does not parse diagnostic text
  or infer privacy from protocol-wide settings. Active/persistent stores
  concern configuration persistence, not privacy-address lifetime.

**Installed Windows evidence (SDK 10.0.22621.0):** declarations and comments
were inspected under `%ProgramFiles(x86)%\Windows Kits\10\Include\10.0.22621.0`,
not inferred from managed wrappers:

| File and lines | Evidence |
| --- | --- |
| `shared\netioapi.h:748–775` | The unicast-management row groups address/LUID/index as keys, origins/lifetimes/prefix length/`SkipAsSource` as read-write fields, and DAD/scope/timestamp as read-only fields. No temporary/privacy member is declared. |
| `shared\netioapi.h:907–910`; `um\iphlpapi.h:923–932` | Public `GetUnicastIpAddressTable` and `GetAdaptersAddresses` declarations, respectively. |
| `um\IPTypes.h:109–133,163–167` | Native origin aliases, complete unicast-address layout, and the two address-flag constants: DNS eligibility and transient. No temporary/privacy flag is declared here. |
| `shared\nldef.h:31–75` | Prefix/suffix origin enums describe acquisition sources; the suffix enum includes `IpSuffixOriginRandom`, not a distinct privacy lifetime category. |
| `shared\ws2def.h:608–630` | Scope levels and the documented `SCOPE_ID` layout (`Zone:28`, `Level:4`). |

Installed, readable NetTCPIP sources were also inspected under
`%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules\NetTCPIP`:

- `MSFT_NetIPAddress.cdxml:399–422` defines the origin enums and **Unicast/Anycast**
  `Type`; `Tcpip.Types.ps1xml:73–104` casts the CIM origin/type properties to
  those enums. `Tcpip.Format.ps1xml:150–183` displays these properties directly.
  A schema-only `Get-CimClass -Namespace root\StandardCimv2 -ClassName
  MSFT_NetIPAddress` inspection likewise found no temporary/privacy property.
- **The PowerShell temporary-address display is not an independent flag:**
  `NetIPConfiguration.psm1:230–247` populates `IPv6TemporaryAddress` by testing
  `PrefixOrigin == RouterAdvertisement && SuffixOrigin == Random`.
  `Tcpip.Format.ps1xml:1593–1608` displays that collection in detailed output.
  This explains an installed display mechanism, but does not strengthen the
  native origin contracts into a reliable stable-versus-temporary guarantee.
  The official [`Get-NetIPConfiguration`](https://learn.microsoft.com/en-us/powershell/module/nettcpip/get-netipconfiguration)
  reference describes configuration/detail output, while
  [`Get-NetIPAddress`](https://learn.microsoft.com/en-us/powershell/module/nettcpip/get-netipaddress)
  exposes origin filters rather than a separate privacy flag.

Read-only checks used `netsh interface ipv6 show help`,
`netsh interface ipv6 show addresses help` (also singular `show address help`),
`netsh interface ipv6 show privacy help`, and `netsh interface ipv6 set privacy
help` (help only; no setting was changed). Installed help documents
`show addresses [interface=...] [level=normal|verbose] [store=active|persistent]`
and `show privacy [store=active|persistent]`; privacy-generation help lists
state, lifetime and regeneration settings. A read-only
`netsh interface ipv6 show addresses level=normal store=active` query was reduced
in memory to allowlisted category labels only: **Other, Public, Temporary**
were observed; no addresses or interface identifiers were recorded.
Thus Public/Temporary diagnostic labels demonstrably exist, but neither their
existence nor PowerShell's origin-based grouping establishes a documented
per-address SDK privacy contract. The reviewed public references and installed
headers do not verify how netsh obtains those labels. No undocumented flags,
binary inspection or guessed mapping was used.

**Equivalence metadata is available, but is not privacy evidence.** The native
unicast row supplies an interface LUID and a non-persistent interface index;
adapter display names are not identity. `OnLinkPrefixLength` in both native
unicast structures is a bit count: IPv6 values 0–128 are legal, values above
128 are illegal, and 255 commonly represents an illegal value. The adapter
structure's prefix-length member is Vista+; its `Length` identifies the
structure version. Any future suppression would require reliable privacy
classification **and** the same interface, compatible scope/zone, equal valid
prefix lengths and matching masked prefix bits. Missing/illegal metadata or
an overly broad prefix that does not establish equivalence must retain
addresses; do not assume `/64` or compare just prefix lengths/origins.

The row's IPv6 `ScopeId` is automatically determined by the interface. In
[`SCOPE_ID`](https://learn.microsoft.com/en-us/windows/win32/api/ws2ipdef/ns-ws2ipdef-sockaddr_in6_lh),
`Level` is scope and `Zone` identifies a zone within it (zero means the default
zone); equal numeric scope IDs alone do not prove interface/prefix equivalence.
In particular, ULA has global scope by default
([RFC 4193 §3.3](https://www.rfc-editor.org/rfc/rfc4193.html#section-3.3)):
scope alone must not merge ULA with globally routed unicast addresses.
Temporary-only addresses, different interfaces and distinct prefixes remain
eligible where permitted by the IPv6 display filters and exact-address deduplication.

## Diagnosing a failed cast

Each normal app instance writes metadata-only logs in
`%LOCALAPPDATA%\RedrainCast\Logs`. The exact file is included in sender failure
messages, and Connection help shows the directory. Copy the newest logs from
**both devices** after reproducing the problem. Logs include local addresses,
device/encoder names, settings, error stacks and timestamps; review them before
sharing. No captured images, video payloads or audio recordings are logged.
The directory is local to the account running the app on each device, even when
the executable is launched from a shared/network artifacts folder. Nothing is
written alongside the executable, and the two devices' logs are not combined.

Sender startup snapshots report the current capture stage and its duration,
capture notification/frame counts, GPU-converted frames, submitted encoder
inputs, encoded outputs and hardware encoder input/output events. Snapshots
arrive every second until the first encoded frame, then every five seconds;
a final snapshot is recorded on termination and included in sender errors.
This distinguishes absent Windows capture frames from an encoder that accepts
input but produces no output, independently of control-channel liveness.
Sender memory snapshots also report process private/working-set bytes, managed
heap/commit and collection counts, and per-process DXGI local/nonlocal GPU usage
and budgets. Unavailable budget APIs are explicitly marked. GPU conversion
failures identify the specific allocation/view/tone-map/blit operation and the
cumulative NV12 allocation count (not a count of still-live textures).
These diagnostics do not establish that a previous out-of-memory event was an
application leak. Do not reproduce an HDR/AV1 workload that caused a system hang
without a separately agreed, resource-bounded diagnostic plan.
Hardware input admission follows Media Foundation `METransformNeedInput` credits,
not a fixed number of frames in flight. Some encoders buffer more than four
inputs before their first output (for example Qualcomm AV1); an extra client-side
four-frame cap can deadlock their startup. No input is submitted without a credit,
and the existing startup/stall deadlines and encoded-queue budgets still apply.
DXGI input buffers also explicitly set and verify their valid length using the
buffer's reported maximum before submission. Qualcomm hardware encoders can
depend on this metadata even though the pixels remain on the GPU. Diagnostics
include the input buffer length before/after initialization and its capacity.
The hardware self-test checks these actual buffer lengths for every tested codec.
Invalid encoder output errors retain the payload-size limit and report the
actual byte count, buffer capacity and both Media Foundation output statuses.
On Qualcomm GPUs (vendor IDs `0x5143` and DXGI FourCC `0x4D4F4351`), the encoder also requests
`AVScenarioInfo=CameraRecord` and zero B frames. This follows the documented
Qualcomm frame-dropping/timestamp workaround used by Chromium. Other vendors'
codec policy is unchanged. Diagnostics record the GPU vendor and requested policy;
failure to apply a required property is explicit, and empty encoded output is
rejected except for the narrowly identified Qualcomm H.264/HEVC no-payload behavior described
below.

Initial codec configuration comes from the first encoded picture's parameter
sets when present, falling back to the Media Foundation sequence header only
when the picture has none. Qualcomm HEVC can expose a different PPS in that
media type than it actually uses in the bitstream. Dimensions, profile and
per-picture validation still apply; later parameter-set changes remain fatal
in a fixed-format session.

Qualcomm H.264 and HEVC have reported a successful, driver-provided whole-sample
output with a valid submitted-input timestamp but zero payload. Only an exact
`S_OK`, zero sample/transform statuses, positive buffer capacity, provided/whole/
single-sample flags, no caller allocation and a known pending nonnegative PTS
qualify. That exact case is retired as a driver-dropped input: it is counted and
reported as a nonfatal encoder warning, never sent as an empty media packet.
Timestamp accounting also retires inputs skipped by the driver without an output
event. Recovered encoder frame drops remain in diagnostics and counters only;
they do not open a user-facing warning, because casting continues and no user
action is required. Fatal encoder/session failures still show an explicit error.
Capture progress accounts for both real outputs and drops, while missing
or unrelated timestamps, malformed nonempty data, oversized payloads and native
errors remain fatal. First-frame readiness still requires real encoded data.
The same FIFO policy applies only to both Qualcomm vendor IDs and these two
codecs. Timestamp bookkeeping is bounded at 256 entries and validated before
submission; exceeding that bookkeeping bound is an explicit fault, not a new
MF credit limit, throttle or FPS cap. Tracked surface callbacks, not timestamp
accounting, continue to own surface recycling.

Every selected encoder uses a bounded set of unique submitted native timestamps.
Generic matching consumes only that exact timestamp, never guesses earlier
inputs were dropped, and does not infer
source time from output order, frame rate or sample duration. Missing, changed,
duplicate, ambiguous or unknown timestamps, unmatched-input overflow, empty
outputs and nonmonotonic release fail explicitly without timing substitution.
The existing narrowly classified Qualcomm FIFO/drop repair is retained: only
its validated classifier may explicitly retire known skipped/empty inputs from
the exact ledger. Non-sync accounting is unchanged; generic/reordered paths
never inherit this repair.
The verifier remains attached to the encoder across key requests, WGC
reconfiguration and transport/source-generation recovery; only a new encoder
gets a fresh ledger. Fixed-format configuration changes still fail. Tracked
surface callbacks remain the release owner. This is submitted-frame identity,
not proof that every compositor/capture frame was delivered.

The headless `--encoder-timing-probe <new-report-file>` diagnostic uses only
synthetic GPU textures: H.264/HEVC SDR, independent and selected encoder checks,
30-FPS and uncapped variable-QPC input, fresh encoder epochs and requested
keyframes. It never creates a window, WGC session, audio source or cast, and
never qualifies live WGC/system-loopback capture or native receiver playback.
Each available codec is attempted separately and failures are recorded without
claiming another codec/device passed. Available-hardware results do not qualify
all hardware, sustained load or live capture. Live private-window validation
requires separate operator consent.

The legacy MPEG profile attribute is left unspecified for AV1; its actual
bitstream must still satisfy the supported AV1 Main/low-latency constraints.
The tested Qualcomm AV1 driver emits hidden/reordered frames that the current
parser rejects. AV1 sending is conservatively rejected for both Qualcomm vendor
IDs above, not just one driver version; select
H.264 or HEVC rather than relying on an automatic codec fallback.
Hardware-MFT enumeration proves neither this displayed-frame contract nor
driver stability. Low-latency, CameraRecord and zero-B-frame settings do not
guarantee AV1 output without hidden or show-existing frames. Supporting those
frames requires a decode/display-order, timestamp, random-access and recovery
design, not removing the parser's displayed-frame check. Small SDR H.264 tests
cannot establish Qualcomm AV1 compatibility or full-resolution HDR stability.
Receiver GPU diagnostics distinguish readiness waits, rejected/occluded Presents
and actual presentation attempts. An empty/resized swapchain can submit its first
frame without a readiness signal, and rejected nonblocking Presents retain their
slot until a frame is successfully submitted. Only real presentations count as
playback progress. If Windows reports occlusion after actual frames are decoded
and all tracks are configured, only the presentation deadline is suspended.
Network liveness, configuration deadlines and decoder/audio health checks remain
active; visibility restoration starts a fresh ten-second presentation deadline.
Incoming video requests window activation, but Windows focus policy may still
require bringing the receiver to the foreground manually.
See [Chromium's Media Foundation encoder](https://github.com/chromium/chromium/blob/main/media/gpu/windows/media_foundation_video_encode_accelerator_win.cc)
for the same GPU-buffer length requirement.

Each instance has a separate UTF-8 log capped at 2 MiB, plus one rolling backup.
Startup retains ten closed log files in addition to active instances' files;
oversized individual entries are marked as truncated. Logging failures appear
as visible app errors rather than silently discarding diagnostic data.
Isolated self-tests do not write production logs.

For an already-restored offline candidate, `tools\Publish.ps1 -NoRestore` keeps
both app and worker publication from initiating a restore; publication validation
and the requirement for a new/empty output directory are unchanged.

## Build and test

Debug builds display a `-Debug-<build timestamp>` version suffix using the build
machine's local time. The timestamp identifies the build, not the
time the app was launched; Release version labels and package identities are unchanged.

### Official MSIX releases and Actions storage

Pull requests still test and package both architectures, but do not upload large
Actions artifacts or receive release-write permissions. Successful main pushes
and manual main builds publish official **non-prerelease** `vX.Y.Z` GitHub
releases in this source repository (access still follows repository visibility).
The canonical Windows source repository may be public or private; release
provenance is bound to its exact repository identity, trusted main workflow,
commit, run and attempt, not to visibility. Public-repository MSIX assets are
publicly downloadable build/Store inputs; Store publication remains separately
owner-approved. Android binaries remain in the separate Android releases repository.
The only download assets are `RedrainCast-arm64.msix`, `RedrainCast-x64.msix`,
their `.sha256` files, and `ci-manifest.json`; there is **no portable ZIP**.
Both packages are downloaded and verified before the run/attempt/commit/version-bound
manifest is uploaded and the draft is published. Store automation downloads
these exact MSIX bytes, never a rebuild or an Actions binary artifact.
Release status is not Store approval. Failed packaging can leave an incomplete draft, which
is never accepted by the Store workflow. To retry, use **Re-run all jobs** or a
new main build so the draft and both architectures share the new run attempt.

Download release files with authorized `gh release download vX.Y.Z` access.
GitHub Release assets do not consume Actions artifact storage. Successful
tests retain no TRX artifact; failed-test diagnostics expire after one day.
Small sanitized Store receipts remain private Actions artifacts for 14 days
because explicit draft submission depends on them. Store publication remains
manual and separately confirmed; nothing automatically dispatches a Store upload.

CI overrides the local default version for **both architectures**: publishing
receives `X.Y.Z`, packaging receives `X.Y.Z.0` with the same version identity.
PR packaging uses an explicit non-default `0.2.1` version to verify that both
executable manifests, file versions and assemblies follow version overrides.
The source executable manifest is versioned before Windows App SDK captures
and merges its self-contained activation declarations.
With workflow run number
`N` and run attempt `A`, its three-component version is
`0.(2 + floor((N - 1) / 655)).(100 * ((N - 1) % 655) + A)`.
Thus run 42/attempt 2 is `v0.2.4102`; MSIX uses `0.2.4102.0`.
Every version exceeds the previous `0.1.20` baseline. Supported run numbers
are 1–42,924,770 and attempts 1–99, keeping every MSIX component at most 65535.
Exhaustion fails closed and requires a reviewed version-epoch change; values
never wrap. Versions increase by run number then attempt, not completion time:
rerunning an older run yields a unique historical version, but cannot demote
the current higher version marked **Latest**. Use **Re-run all jobs**, not only
failed jobs, so preparation and both architectures use the same attempt.

#### Optional signing for direct installation

Without signing credentials the release MSIX files are **unsigned and not
directly installable**. Store submission accepts these inputs and the Store
signs the published packages independently. For installable GitHub downloads,
the owner can configure repository Actions secrets `MSIX_SIGNING_PFX_BASE64`
(a persistent code-signing PFX encoded as base64) and `MSIX_SIGNING_PASSWORD`.
Both secrets are supplied only to the trusted main release packaging step,
never PR builds. The certificate subject must exactly match the `Publisher`
in `StoreIdentity.json`; retain the same certificate across updates. Do not
generate a new throwaway publisher certificate per build. Signed releases and
Store submission still consume the **same signed MSIX bytes**; the Store's
final distribution signature may differ.

For private testing with a self-signed certificate, manually trust only its
public certificate after independently confirming its origin and fingerprint;
never import a private key on test machines or blindly trust a downloaded
certificate. The pipeline does not install packages or alter certificate trust.
These packages use the same identity as the installed Store app: testing can
interact with or update that app and its data. Review the installed identity
and version first; never automatically replace a Store installation.

`Package.ps1` only orchestrates and validates the pinned official
`Microsoft.Windows.SDK.BuildTools.MSIX` SDK. Its MSBuild targets create the
package manifest, root `resources.pri`, and MSIX; no handwritten MakePri/MakeAppx
packaging path is used. Validation checks the complete compiled WinUI/framework
resources, every supported language/key, and shell resource lookup, and verifies
the app/helper published payload remains byte-identical inside the package.
Both PR and main release builds also launch the extracted x64 staging payload
with `--package-startup-self-test` through a bounded 90-second owned-process
startup smoke check, requiring exit code zero and a JSON report with `passed=true`.
It verifies an isolated window, a finite positive XAML root, resources and an
initialized loopback receiver without input injection, capture or settings changes.
The x64 hosted runner cannot launch ARM64. This is an **extracted-payload startup
smoke test**, not input/layout acceptance, installation, an installed-identity/Store
test, or physical-device acceptance.
The three Windows test projects run in parallel on separate CI runners.
Within each project, xUnit collections remain serialized to avoid CPU scheduling
noise in wall-clock protocol deadline tests; global single-CPU/build limits
are unnecessary for these single-project jobs. Read-only PR packaging for ARM64
and x64 starts alongside the tests. On main, private draft preparation and
ARM64/x64 signing/packaging also run alongside tests. Only final release
publication waits for all test projects, the CI/Store guards and both package
builds to pass; a failed prerequisite leaves the release unpublished as a draft.
All test cases, concurrent scenarios inside tests, assertions and timeout
bounds remain unchanged; no test filter or skip is applied.
The video-recovery isolation and delayed-video-key-proof fixtures run their
synthetic senders on a dedicated serial context so shared test-runner scheduling does not stall the healthy audio
source and writer. Production queue-pressure limits and recovery assertions
remain unchanged.

### Production and regression boundaries

The production backend remains Windows Graphics Capture plus direct Media
Foundation encoding in the dedicated capture worker. The disposable recording
archive/export feature, sender-cadence probe, native thread/CPU sampling,
constructed native empty-output experiment and standalone FFmpeg capture prototype have been removed from source,
not retained behind a build flight. Historical bundles/reports are unchanged.
There is no recording option, receive tap, mux helper or diagnostic publish switch.
Unsupported command-line options fail locally before normal window startup.

Reusable isolated UI/layout/Statistics, encoder/color, media/occlusion,
Stop/peer, recovery, rotation and high-FPS self-tests remain available for native
regression acceptance. Their local flags are explicit; normal startup does not
run them. Peer timeline/long-session tools and bounded numeric timing diagnostics
remain useful for reproducible A/V/recovery acceptance. These do not replace real
audible/manual synchronization, mute, installed-package or long-session checks.
Production capture cadence/PTS, credit/surface ownership, strict Qualcomm repair,
GPU budgets, runtime errors and aligned Statistics are unchanged.

Publishing and packaging enforce a file/dependency denylist: no recording-export
helper, standalone FFmpeg/test launcher, mux/new media ABI, FFmpeg.AutoGen 8.x or
PDBs. The production decoder remains bound through FFmpeg.AutoGen 7.1.1 to
avcodec 61, avutil 59 and swresample 5. The packaged shared libraries are built
from checksum-pinned FFmpeg 7.1.3; no extra runtime dependencies are introduced.

`RCF1` remains the internal production worker format, not a network protocol change. Its
16-byte big-endian header contains magic, width, height and codec-configuration
length, followed by that configuration. Each packet has a 16-byte header:
payload length (`u32`), microsecond capture PTS (`i64`) and keyframe flag (`u32`),
then encoded H.264 bytes. The reader rejects dimension changes, configuration
over 64 KiB, payloads outside 1..4 MiB, unsupported flags, reversed timestamps
and truncated data. Actual SPS dimensions/profile, access-unit syntax and the
first random-access picture are also checked before transport.

```powershell
dotnet test .\tests\RedrainCast.Tests.slnx -c Release
.\tools\PrepareNative.ps1 -Architecture arm64
dotnet build .\src\RedrainCast.App\RedrainCast.App.csproj -c Release -p:Platform=ARM64 -r win-arm64 -p:SelfContained=true
.\src\RedrainCast.App\bin\ARM64\Release\net10.0-windows10.0.26100.0\win-arm64\RedrainCast.App.exe
```

For x64, prepare `-Architecture x64` and build with `-p:Platform=x64 -r win-x64`.

### Remote development deployment (existing build only)

Deploy and launch an already-built Windows output with one command (the target
must have the matching Windows App Runtime installed; .NET is bundled):

```powershell
.\tools\Deploy-Remote.ps1 `
  -BuiltDirectory .\src\RedrainCast.App\bin\ARM64\Release\net10.0-windows10.0.26100.0\win-arm64 `
  -RemoteHost <remote-host> -SSHUser <ssh-user> -KeyPath "$HOME\.ssh\id_ed25519"
```

Packaging, the single ZIP transfer, integrity verification and extraction to a
fresh directory happen **while the existing remote app remains running**. Only
then does one interactive launch command close **all verified RedrainCast instances in the selected desktop**,
including active casts, and start the new app. Closure uses an eight-second
graceful wait followed by verified-process force closure if necessary. Each target
handle is pinned before checking its executable path and creation time, and that
same handle is retained through graceful waiting, forced termination and exit
confirmation. Already-exited targets are retired benignly; PID reuse never
redirects closure to another process.
Owned capture workers are included; unrelated applications and the local app
are untouched. No active-cast check or rebuild is performed. One ZIP preserves
the complete runtime and is transferred once, SHA256-verified, and extracted to
a fresh directory beneath the interactive owner's `RedrainCast-DevDeploy` folder.
Old deployments and user preferences are retained.

The SSH account needs permission to register an interactive scheduled task and
must have a **different SID from the interactive desktop owner**. Same-account
elevated SSH plus a Limited interactive token is unsupported: that token still
owns the controller's profile and can rewrite requests or replace protected child
paths through writable ancestors. Deployment resolves the desktop owner from the
OS and rejects this configuration before creating a request or scheduled task.
Use a distinct SSH controller account; changing only the task's RunLevel or a
read-only ACE does not make a shared SID safe.
The detached task bootstrap uses Task Scheduler `IRegisteredTask.RunEx` with
`TASK_RUN_USE_SESSION_ID` (4), the resolved desktop ID and its owner's SID, not
account-only task startup or the SSH session. The helper checks its actual session
and account against that selection before any close or launch, and the new app
must be in the selected session with one visible RedrainCast window within 30 seconds.
Use `-InteractiveSessionId` when multiple desktops exist, `-RemoteDirectory` to
choose a deployment parent, or `-WhatIf` to validate inputs without changing the
remote host. Offline `-WhatIf` also displays the distinct-SID prerequisite but
cannot resolve remote accounts without connecting. Commands have bounded timeouts
and failures are explicit.
The executable stays in the chosen payload directory, including a read-only
`Program Files` destination. Helper identity/results and their temporary files
instead use a unique request's `reports` directory under the SSH account's profile.
Protected ACLs grant only the resolved interactive SID inherited Modify access
there, alongside the controller, SYSTEM and Administrators; the request descriptor
and parent cancellation marker remain read-only to the interactive user. No payload
or global parent write permissions are broadened.
Failure cancels the unique deployment request before any later close or launch.
The detached helper publishes its PID, creation time and request/script identity
before querying app processes; cancellation and expiry are checked before each
close or launch. Writable identity reports supply only a PID/creation hint.
Cleanup verifies the actual executable, creation time and session on the same
pinned handle against the controller-owned read-only request descriptor. An
independent CIM query runs in an owned child with a three-second deadline, using
the controller's `PSHOME\powershell.exe`, never a descriptor-supplied executable;
`CommandLineToArgvW` tokenization must match the descriptor's complete launcher
arguments, script path and request parameters exactly. Forged report command lines,
substring matches, extra arguments and unavailable queries never authorize a kill.
Unconfirmed authentication or retirement is an explicit failure. Cleanup
terminates only that verified helper and waits up to five seconds for its exit
before removing the scheduled task. The newly launched app is not killed by helper
cleanup. An SSH failure also attempts bounded cancellation through a separate
connection; if termination cannot be confirmed, the command reports that explicitly
rather than claiming successful cleanup. Cancelled request markers are retained
in request-specific directories to reject late-starting helpers.
Recovery independently resolves the desktop from the original caller's session
selection and the OS, not stored SID/session/controller/version claims. It rejects
shared SIDs before reading descriptor authority and checks executable, helper,
report, cancellation path, request ID, SID and session against trusted caller
configuration and that resolved desktop before any task/query/retirement action.
Malformed, mismatched or unverifiable old requests fail explicitly with cleanup
unconfirmed; they never authorize a descriptor-controlled executable.
`tests\tools\Test-DeployRemote.ps1` exercises isolated fake-helper stalls and races,
identity mismatches, independent dummy-app survival, script parsing and offline
`-WhatIf`/unsafe-input guards; it never connects to a peer or closes a user app.
It also checks pinned-target exit/reuse races and report-directory SID permissions,
and runs synthetic helpers against a temporary payload with a real write-deny ACL.
Forged writable-report tests include an unrelated executable, a same-executable
wrong request, embedded/extra arguments and unavailable/error queries; only exact
actual argv permits same-handle retirement. Session tests cover requested desktop
2 versus actual desktop 7 with the same SID, zero wrong-session close/launch
markers, and the RunEx flag/session/SID contract.
Same-SID controller tests use the real current SID and exercise pre-request remote
rejection plus old on-disk recovery with forged SID/session/version claims. A real
owned marker executable proves forged descriptor executables never start.
Distinct-SID recovery, a mocked remote success path retaining Limited/RunEx and
extraction-before-task ordering, and malformed/canonical-field validation are
also covered.
These checks do not impersonate a real Limited interactive user, exercise real
multi-session Terminal Services or deploy remotely.
The result reports old/forced PIDs, new PID/session/window, assembly and archive
hashes, archive bytes/runtime file count, and measured ProcessClose, Package,
Transfer, Extract, LaunchReady and Total seconds. Total is deployment-command
wall time, excludes rebuilding, and is separate from first-time script implementation.

### Project naming and runtime

The send libraries and tests use `RedrainCast.Send.Core`,
`RedrainCast.Send.Media` and `RedrainCast.Send.Tests`; the receive equivalents
use `RedrainCast.Receive.*`. Project folders, namespaces and assembly outputs
follow those names. Shipping checks reject obsolete Scrcpy project binaries
and dependency entries while retaining genuine upstream license notices.
This naming cleanup does not change protocol identifiers or existing settings
and diagnostic locations.

The application executable dispatches `--capture-worker` before starting WinUI.
The capture worker is a separate process of that same executable, launched with
the app's dependency graph and runtime configuration; no second apphost or
worker-specific runtime configuration is published.
The app references the Windows App SDK WinUI component and its required
dependency closure rather than the umbrella SDK package. Windows App SDK is
framework-dependent: Store installation resolves the Microsoft Windows App
Runtime framework declared by the MSIX. Its shared payload is separate from
the app and may include AI/ML, Search and Widgets components; shipping checks
reject copies of those unused DLLs inside our app. .NET remains self-contained,
and managed trimming remains disabled. Direct/extracted launches require the
matching architecture's Windows App Runtime to be installed; sideloading must
also resolve the manifest's framework dependencies. A smaller app package does
not imply a smaller total first installation when the framework is absent.
CI extracted-package smoke tests explicitly install the SDK-produced matching
framework dependency if missing; local smoke tests require it to be installed
unless `Test-PackageLaunch.ps1 -InstallFrameworkDependency` is requested.
The shared executable's bootstrapper initializes the framework only when running
unpackaged. With package identity it is a no-op: MSIX dependencies already supply
the framework, and bootstrapping again is unsupported.
Extracted startup cannot validate that packaged path. On a development-test
machine that permits development registration, run
`tools\Test-PackageIdentityLaunch.ps1 -StagingDirectory <staging> -ReportPath <new-report>`.
It registers a unique temporary external-content identity, verifies the launched
process's package identity, runs the isolated startup test and removes only that
temporary registration. It never replaces the installed production app, changes
development policy, or installs a signing certificate.
The native preparation script downloads immutable `redraincast-ffmpeg-7.1.3-r3`
ARM64/x64 archives into a user-local cache. `tools\NativePackage.ps1` pins the
downloaded archive SHA256 and every extracted runtime/notice file. The package
includes libopus encoding (statically linked into avcodec), FFmpeg's native
Opus decoder and swresample. No separate Opus DLL is required. The pinned
bundle still contains unused AAC components; the Windows app does not use them.
Its LGPL license, credits, libopus 1.5.2 BSD notice, generated configurations and
build manifest (including libopus source/license hashes) are retained through
build, publication and MSIX packaging. Publication and extracted-MSIX validation
check the immutable file pins, not just another local copy.
Existing nonempty native directories are never overwritten: preserve stale
inputs and prepare in a clean checkout. Old or modified native inputs fail
publication even if filenames match. Run `tests\tools\Test-NativePackage.ps1`
for offline guard tests; pass `-ArchiveDirectory <cache>` to also validate both
actual downloaded ZIPs. No native compiler or network-transport library is needed.
Preparation does not install drivers or change system PATH.

```powershell
.\tools\Publish.ps1 -Architecture arm64
.\tools\Package.ps1 -Architecture arm64 -PublishedDirectory .\artifacts\win-arm64 `
  -OutputDirectory .\artifacts\msix-arm64
```

Publication/package output directories must be new or empty. Packaging checks
PE architecture, required notices, assembly/package version and the exact
Partner Center identity. See [STORE.md](STORE.md).
The optional [Store update pipeline](docs/store/pipeline.md) consumes paired
verified private CI release packages only after a first manual publication, with separate
owner-dispatched upload and certification stages and automatic publication after
successful certification. An explicit
listing-enabled upload can include all 22 translations and 44 screenshots
after confirmation of the exact reviewed commit. Package-only uploads preserve
listings. Both modes retain the supported .NET-self-contained, untrimmed MSIX format
with a shared Windows App Runtime dependency;
single-file executables are not used for Store distribution.

Store submission can use trimmed self-contained MSIX, but no trimmed RedrainCast
candidate is accepted with the current dependency set. Native ARM64 full and
partial trim experiments exposed unresolved WinRT/SharpGen linker diagnostics
and built-in COM requirements for audio, even after moving JSON serialization
to trim-safe metadata. Normal publication and the Store workflow therefore
remain untrimmed; no failing trimmed publish option is exposed.

Do not suppress linker warnings, remove native media/WinUI dependencies, or
disable audio COM support to make a smaller build pass. Any future candidate
needs package, localization, worker, synthetic hardware media and lifecycle
checks before Store submission; a smaller successful build alone is not
release acceptance.

The repository release version in `Directory.Build.props` supplies the default
publication version; packaging infers it from the published app instead of an
independently hard-coded default. An explicit `Publish.ps1 -Version` is still
supported. Both executable manifests are generated from that build's assembly
version. Publication checks the app, worker and internal library assembly/file
versions and both embedded executable manifest versions against one release;
mixed-version bundles fail rather than displaying a misleading version.

Interactive Windows self-tests use an isolated loopback listener without
discovery or persisted settings. The UI self-test also selects the default
display and preflights its hardware encoder to verify outgoing connection
failure recovery, but never captures that display. It then captures only its
own RedrainCast window to an in-process loopback test peer to verify the real
inline Cancel/Stop controls, discovery expiry and acknowledged cleanup.
No captured content is recorded or sent to another device:

The UI self-test writes a bounded, flushed phase journal beside its requested
report, in `<report-name>-diagnostics`. It starts before window/receiver
initialization and records the last phase even when the process times out before
writing its final JSON. This journal is isolated from normal app logs. Its final
report also records the actual displayed version; a timeout without JSON is not
a successful test.

```powershell
RedrainCast.App.exe --self-test C:\temp\redrain-ui.json
RedrainCast.App.exe --color-self-test C:\temp\redrain-color.json
RedrainCast.App.exe --encoder-self-test C:\temp\redrain-encoder.json
RedrainCast.App.exe --hdr-self-test C:\temp\redrain-hdr.json
RedrainCast.App.exe --media-self-test `
  .\tests\RedrainCast.Receive.Tests\fixtures\synthetic-h264.json `
  C:\temp\redrain-media.json
RedrainCast.App.exe --occlusion-self-test `
  .\tests\RedrainCast.Receive.Tests\fixtures\synthetic-h264.json `
  C:\temp\redrain-occlusion.json
```

Media self-tests transmit labeled synthetic video and silent stereo PCM over
the three TCP connections through receiver admission, the hardware decoder,
WinUI video surface and actual audio playback. They require at least five video
frames and 4,800 played audio frames, and verify fullscreen entry/restoration.
The isolated media test temporarily raises its own synthetic-video window to
ensure presentation can actually be observed, then restores its prior topmost
state. Normal receiving does not force an always-on-top window.
The separate occlusion test hides only its own synthetic receiver window and
requires decoded video, explicit DXGI occlusion and a healthy connection for
eleven seconds, beyond the normal startup deadline. Its report distinguishes
occlusion survival from actual visible presentation; it is not a substitute for
the normal media presentation check. If DXGI keeps accepting Presents while the
test window is hidden, the occlusion check reports that its prerequisite was not
observed rather than claiming success.
They are not a substitute for testing two physical devices and real audio.
The encoder-only self-test uses 600 generated GPU frames per available
hardware codec to test sustained encoding, actual input-buffer lengths and encoded color metadata. It
does not create a display capture item or require a network peer, so it can
isolate encoder problems from capture/network startup. Its report explicitly
marks the display-color probe as excluded; use the full color test for that check.
The color self-test uses synthetic HDR/SDR patches and diagnostic-only pixel
readback to check GPU lookup interpolation within 2 RGB code values, NV12
luma/chroma within 3 code values, and distinct HDR highlights above SDR white.
Independent non-vertex libplacebo swatches, not the old custom formula, provide
unit-test references. It also checks each available hardware encoder and verifies
encoded color metadata through hardware decoding. Real HDR frame comparisons
are a separate visual acceptance check, not inferred from these numeric tests.

The separate `--hdr-self-test` requires a real HEVC Main10 hardware encoder and
decoder; unavailable hardware is an explicit failed report, not an SDR substitution.
It generates synthetic FP16 scRGB white and saturated color quadrants, checks the
GPU limited-range P010 conversion, validates actual Main10/10-bit BT.2020/PQ VUI
on both sender and receiver, and roundtrips the exact wire color/static metadata.
The hardware-decoded pictures are checked numerically through the production
SDR tone/gamut mapper and native FP16 scRGB presentation, including all four
rotations, decoder/display configuration and local SDR/HDR output transitions.
Additional synthetic renderer checks cover black, SDR white, highlights,
saturated colors and content-peak histogram/temporal policy.
The capture GPU processor's existing synthetic HDR-to-SDR and SDR conversion
checks run too, without adding a sustained HDR or multi-codec benchmark.
The native encode probe runs FP16 scRGB through the actual capture GPU processor
and settings-derived downscale into P010 before Main10 encoding.
The diagnostic also uses the production sender, loopback TCP receiver and native
video playback for both ordinary and recovery transports. It checks acceptance
before synthetic capture, exact source PTS/color/static metadata, generation-2
recovery after a bounded test-only decoder delay, and acknowledged Stop/resource
retirement. This listener binds only loopback and never advertises discovery.
Its typed JSON report includes measured errors and explicit failures; its process
exit code is 0 on success and 1 on diagnostic failure. Pixel readback is confined
to this synthetic diagnostic. It does not capture a desktop, change Windows HDR,
contact a LAN peer or verify physical HDR-panel appearance or Android interoperability.
The existing color and 600-frame encoder-only tests do not automatically add this
Main10 workload.
The HDR and color/encoder self-tests also flush bounded phase journals beside
their reports in `<report-name>-diagnostics`; a native crash or timeout without
a completed report is not a successful test.

Windows ARM64 integration validation on 2026-11-07 used an NVIDIA RTX Spark N1X:
the Release app built with zero warnings/errors. The full core suite passed 1,212
tests; late metadata-bound and loopback changes then passed 94 targeted tests.
The app HDR diagnostic measured zero P010 code error; eight decoded color pictures
covered four rotations in SDR/native policies, with maximum SDR error 1.112 codes
and native error 5.625 nits. Synthetic renderer errors were below 0.929 SDR codes
and 0.00766 scRGB units; the 400-nit mapping error was 0.313 nits, with four
swapchain-policy transitions. Additional checks verified point-sampled P010
up/downscaling, 2x2 chroma and SDR dither (two distinct codes, one-code span,
mean error 0.053 codes). The coded probe covered three decoder reconfigurations
and four generations. Two final app runs passed both TCP paths: ordinary playback
decoded eight pictures; recovery decoded 16 in generation 2, with exact metadata,
source PTS, presentation and acknowledged native/source cleanup.
Production decoder/presenter replay of the original 1080p and 4K fixtures passed
360 metadata-free and 76 full-metadata pictures per raster, with exact assigned
PTS/rotation/color, 23 bounded hardware surfaces and decoder reconfiguration.
Legacy synthetic SDR H.264, HEVC and AV1 each passed 30 access units with no dropped
inputs and all rotation/reconfiguration checks. An initial uninstrumented color
test had a native `ntdll.dll` access violation (`0xC0000005`, offset `0x36e48`);
seven isolated reruns passed, including five further runs bounded to 90 seconds
each. This CLI branch returns before constructing the main window/video host, so
their new asynchronous HDR capability startup probe does not run in this check.
The original crash phase and native/driver/lifetime cause remain unisolated;
the reruns do not prove it fixed or long-term SDR stability.
These numeric results do not verify physical HDR-panel
appearance, Android interoperability or live desktop capture/performance.

### Regenerating color tables

Normal builds use the checked-in numeric tables; no FFmpeg executable,
Vulkan runtime or libplacebo library is needed by the app. Regeneration is a
developer-only operation requiring FFmpeg with libplacebo, 12-bit libx265 and a
working Vulkan reference device:

```powershell
.\tools\GenerateToneMaps.ps1 -FfmpegPath C:\tools\ffmpeg.exe -WorkDirectory C:\temp\tone-map-generation
```

The generator uses lossless 4:4:4 HDR reference transport, explicit per-bank
HDR10 peak metadata, BT.2390 knee offset 1.0, perceptual gamut mapping and no
spatial contrast recovery. It also regenerates independent test swatches.
The manifest records the reference executable hash, version, layout and table
hashes. It is not run by normal builds or CI.

## Source provenance

This is an independent repository. Neither existing Windows app is modified.
The original engine provenance is retained below; active project and output
names use `RedrainCast.Send.*` and `RedrainCast.Receive.*`:

- [ScrcpyReceive-Windows](https://github.com/arisewanggithub/ScrcpyReceive-Windows),
  revision `e148c3e26d0ed7998c249a87fc111b284287d548`.
- [ScrcpySend-Windows](https://github.com/arisewanggithub/ScrcpySend-Windows),
  revision `76032580c678b51dc04f9b252ccd4c6c6e7cc029`.

Receiver source retains its [MIT license](licenses/ScrcpyReceive-Windows-LICENSE.txt).
Sender source was copied at the repository owner's direction; its upstream
revision had no standalone license. No new redistribution license is inferred
for that code or for the merged application. Dependency licenses and provenance
are described in [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).

The app is not affiliated with or endorsed by the scrcpy project.
Existing apps have separate identities and are not replaced by this package.

## Status

Initial development implementation. Store signing, certification, listing
screenshots and physical multi-device/audio acceptance remain release steps.
