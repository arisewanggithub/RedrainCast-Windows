# Local Windows receiver video cuts (Debug builds only)

These controls are compiled out of Release. They create no listener, change no
wire format, and grant no LAN telemetry/control permission. They apply only to
the current receiver's recovery-capable **video** playback; audio keeps running.
They are not implemented for legacy/non-recovery or audio-only playback.

## Practical use

Build a Debug ARM64 app, then start a cast normally. The currently running app
must already contain this implementation; building does not change it.
With the receiver window focused:

| Shortcut | Operation |
|---|---|
| Ctrl+Shift+0 | Request NORMAL restoration |
| Ctrl+Shift+1 | RECEIVE_DROP |
| Ctrl+Shift+2 | QUEUE_DROP |
| Ctrl+Shift+3 | DECODE_DROP |
| Ctrl+Shift+9 | Sample local state/evidence into existing app diagnostics |

The existing local diagnostic log under `%LOCALAPPDATA%\RedrainCast\Logs`
includes `LOCAL VIDEO CUT` JSON samples. Take samples before, during, and after
each cut (Ctrl+Shift+9 appends a sample; it does not open a dialog). Shortcuts
select a 15-second lease, never extend an existing cut, and never modify saved
settings. The in-process Debug-only `ReceiverServer.SetVideoCut` API accepts a
1–30 second lease and requires the exact owner/session/generation/revision from
`VideoCutSnapshot`. Stale owners or transitions are rejected. Only confirmed
NORMAL can start a cut; restore fully between experiments.

* **RECEIVE_DROP:** validates the real current media lane/session/generation and
  source packet first, then discards before the bounded encoded queue.
* **QUEUE_DROP:** admits into that real queue, then discards after removal and
  current-epoch validation, before native decode.
* **DECODE_DROP:** decodes real admitted packets and disposes actual decoded
  surfaces without mailbox publication or presentation.

Entering any cut fences native decode/publication/render access, invalidates
pending mailbox revisions, and releases held/last output. Old queued or
in-flight packets cannot establish coverage for the new transition. Already
submitted GPU/compositor output cannot be recalled; a frozen last screen image
does not imply further presentation. Normal display power behavior is unchanged.

## Restoration and interpretation

All cuts restore through the existing **video-only recovery request**, including
DECODE_DROP for a consistent, conservative boundary. Pre-decode cuts break
inter-picture dependencies: resuming deltas would be unsafe. NORMAL requests,
lease expiry, and external lane retirement invalidate coverage. State remains
`Restoring` until real current-lane decoded-key **and presented-key** proof and
recovery completion succeed. No synthetic keyframes/proofs are produced.
Timeout/failure is incomplete evidence, not NORMAL; shutdown invalidates it.
Recovery can require sender cooperation and can fail/time out. The lease bounds
intentional dropping, not successful recovery or time to visible output.

`Requested=0` means no intentional cut, **not** confirmed NORMAL: inspect
`State`. `Transitioning` explicitly includes outstanding native work; it is not
cut coverage. `Armed` means output is fenced but the target boundary has not yet been
observed. `Covered` proves at least one real target-boundary operation, not
continuous source delivery, a successful recovery, or a zero-FPS benchmark.
`Expired` clears coverage while restoration is awaiting admission; receive and
dequeue boundaries also enforce expiry if the independent timer is delayed.
Compare two samples: counters, `FirstPtsUs`/`LastPtsUs`, `LastProgressMs`,
`ObservedAtMs`, `QueuePackets`, and `MaximumQueueAgeMs`. Queue age is local elapsed
time from validated receive admission to decode-lane handling (including lane
wait); it is not kernel arrival age. Decode counts are **released outputs**,
not encoded packet counts, and reorder/delayed output PTS may differ from input
PTS. `ValidatedPackets`, `FirstInputPtsUs`/`LastInputPtsUs`, `LastValidatedAtMs`,
`DequeuedPackets`, and `LastDequeuedAtMs` show source/local input progress even
when no decoded output appears; those alone never establish decode coverage.
Validation is before queue admission, so it includes intentional receive drops
and subsequent queue rejections. Existing receiver queue/decode/render diagnostics provide complementary
rates and pressure information. Audio is not part of video cut evidence.

Evidence is local and transition-scoped, not automatically exported through LAN
telemetry. Missing output or missing samples remains unknown; do not infer
coverage or physical playback verification from flags/counters alone.

A stuck native decode/present cannot be forcibly interrupted safely. The lease
starts before fencing and cannot be renewed by queued controls. If fencing
outlasts it, recovery is requested instead of arming a fresh lease once fencing
returns; meanwhile state stays `Transitioning` with zero remaining lease and no
coverage. Existing native health deadlines remain enabled; no diagnostic
operation bypasses shutdown or native failure handling.
