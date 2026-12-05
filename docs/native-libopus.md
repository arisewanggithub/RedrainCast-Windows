# Standalone Windows libopus foundation

This is a distinct, **unpublished ARM64 development artifact**, not an installed,
shipped or integrated application runtime. It does not replace or modify the
immutable FFmpeg 7.1.3-r3 package. Existing application publication accepts its
exact existing native file set; do not copy this DLL into `native\win-arm64` or
an application publication. Supported shipping/package-path integration still
requires separate coordinated implementation and validation.

**OPUS-SW-48K20-V1 remains disabled and is not advertised.** Native library tests
are not end-to-end mapping, PTS agreement, presentation, recovery or bilateral
proof. No protocol or runtime behavior is enabled by these files.

The sender also has an internal, disabled-by-default capture-to-framer diagnostic
path. It preserves actual process-loopback QPC 100-ns anchors and bounded PCM
span slices, without changing legacy timestamps. Its evidence is always
unverified: flags, assigned indices and virtual device positions do not prove
capture continuity or absence of loss. Cancellation, invalid observations,
gaps and span-capacity exhaustion retire the diagnostic epoch. These spans are
not encoder-access-unit or successful-write witnesses, are not used by recovery,
and do not resolve READY ordering or native presentation.

## Source and tools

- Official source: <https://downloads.xiph.org/releases/opus/opus-1.5.2.tar.gz>
- Required SHA256:
  `65c1d2f78b9f2fb20082c38cbe47c951ad5839345876e46941612ee87f9a7ce1`
- Official `COPYING` / packaged `Opus-LICENSE.txt` SHA256:
  `01e1167d54a096d123cf6dfbbeb19587278845c6481d2d66d545669846079551`
- Package identity: `redraincast-libopus-windows`, version `1.5.2-r1`, ARM64.
- Reuse installed native ARM64 LLVM-mingw, CMake and Ninja. The build installs
  nothing and refuses non-ARM64 hosts or non-ARM64 tool executables. Defaults
  locate the existing versioned shared installations; override explicit paths
  when needed. Never overwrite another session's tools.

The archive checksum is checked before extraction, including cached downloads.
Sources are not patched. A failed build retains its private output for diagnosis;
reruns require a new output directory. Neither shared runtime inputs nor r3
publication scripts are touched.

## Build and validate

Run from the repository root in native ARM64 Windows PowerShell:

```powershell
$out = Join-Path $env:LOCALAPPDATA ('RedrainCast-build-cache\libopus-' + [guid]::NewGuid().ToString('N'))
.\tools\Build-LibOpus.ps1 -OutputDirectory $out
$zip = Join-Path $out 'redraincast-libopus-windows-arm64-1.5.2-r1.zip'
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
.\tests\tools\Test-LibOpusPackage.ps1 -Archive $zip -ExpectedArchiveHash $hash `
    -SourceArchive "$env:LOCALAPPDATA\RedrainCast-build-cache\opus-1.5.2.tar.gz"
```

For transfer/revalidation use the independently recorded build hash, not a hash
freshly computed from an untrusted received archive. The adjacent `.zip.sha256`
records this local build's archive pin; it is **not** a published release pin.
ZIP timestamps and absolute build paths are retained, so byte-for-byte identical
archives across build locations/times are not claimed.

The flat ZIP contains exactly:

- `libopus.dll` (ARM64 PE, normalized standalone filename).
- `Opus-LICENSE.txt` (unmodified upstream notice and patent references).
- `LLVM-LICENSE.txt`, `MinGW-COPYING.txt`, `COPYING.MinGW-w64-runtime.txt`,
  `COPYING.MinGW-w64.txt`, `COPYING.winpthreads.txt`,
  `COPYING.winstorecompat.txt`: unmodified, hash-checked installed toolchain
  notices, conservatively retaining the compiler/runtime license bundle for
  statically linked startup/runtime code. Windows system DLLs are not bundled.
- `opus.h`, `opus_defines.h`, `opus_types.h`, `opus_multistream.h`,
  `opus_projection.h` (upstream public headers).
- `config.h`, `CMakeCache.txt`, `configure.log`, `build.log`,
  `compile_commands.json`, `build.ninja` (actual compile/link definitions),
  `aarch64-w64-windows-gnu.cfg`, `mingw32-common.cfg` (compiler target defaults).
- `pe-inspection.txt`, `abi-test.json`.
- Build recipe snapshots: `Build-LibOpus.ps1`, `LibOpusPackage.ps1`,
  `LibOpusAbiTest.c`, `Test-LibOpusPackage.ps1`. These preserve repository-relative
  recipe dependencies, rather than forming an executable flat source tree.
- `manifest.json`: exact payload sizes/hashes, official source and license pins,
  unmodified-source declaration, tool executable hashes/versions/paths (including
  compiler wrapper/backend, linker and archiver), host,
  actual command argument arrays and explicit test/status limitations.

The manifest is covered by the externally recorded ZIP hash. Payload hashes
inside a manifest alone do not authenticate an archive. Build output, executable,
source extraction and repeated-process evidence remain outside the ZIP in the
private output directory. Provenance logs include local absolute build/tool
paths; review before sharing outside the development environment.
The repository ABI test source is [LibOpusAbiTest.c](../tests/tools/LibOpusAbiTest.c);
it is intentionally outside ignored native-runtime directories.

## Validation boundary

PE validation checks ARM64 machine, DLL flag, actual named exports and imports
(only Windows CRT/system DLLs; no undeclared third-party runtime dependency).
The ABI executable loads the exact absolute DLL with restricted dependency search,
not an ambient DLL on PATH. It calls exported version, encoder create/destroy,
encode, encoder ctl including configured lookahead, decoder create/destroy,
decode, decoder ctl and packet-duration APIs.

The candidate test uses stereo 48 kHz signed 16-bit PCM, 960 samples/channel,
`OPUS_APPLICATION_AUDIO`, 192000 bit/s and FEC/DTX off. It reads configuration
back, queries lookahead **after** configuration and never mutates the encoder
afterward. Two independent encoder/decoder pairs process twelve deterministic
non-silent frames, checking packet equality, 960-sample durations and equal
non-silent decoded output. A second process must produce identical evidence.
These are same-build determinism checks, not cross-platform bitstream promises.
Upstream CMake's static-library-only test suite is not claimed as run.

Package tests verify the archive/source hashes, rerun the ABI test against an
extracted package and reject tampered binaries/headers/licenses/config/evidence,
missing notices, extra files, incomplete tool provenance, incompatible
provenance/status, wrong PE architecture and a missing required ABI export.
Compiler/runtime notices are also checked against reviewed independent pins,
not just hashes supplied by the manifest.

Before any shipping integration: coordinate ownership of existing package paths,
update application loader/publication allowlists and notices deliberately, and
establish whole end-to-end mapping/presentation and bilateral proof. This
standalone foundation does not complete those gates.
