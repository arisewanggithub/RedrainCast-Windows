# Session telemetry and incident reports

Windows retains bounded, passive progress, queue and recovery observations.
When both peers negotiate `sessionTelemetry` v2, the sender can include the
receiver's evidence in a local incident report. This runs on the cast control
connection, not a separate diagnostics service. The LAN listener, collector
support and experimental remote diagnostic paths are no longer available.

Automatic reports retain bounded first-pressure or first-failure context and
later observations when available. They are stored by a bounded worker, and
queued writes are not a durability guarantee. A clean cast without observed
pressure or failure does not generate an automatic report. In **Sharing settings
→ Advanced: session reports**, review a report and explicitly save a copy or
clear the local reports. See [privacy](../PRIVACY.md) for retention and contents.

On negotiated stop or fatal retirement, the receiver attempts to publish a final
batch before the terminal reference. Cleanup outcome, skipped final publication
and missing or incomplete evidence remain distinct. A final report is not proof
that receiver evidence is complete. Playback progress, queue age and recovery
observations describe software events; they do not prove physical latency,
acoustic output or A/V sync. Treat missing or stale observations as unknown.
