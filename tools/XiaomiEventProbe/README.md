# Read-only Xiaomi event access probe

This standalone console tool checks the saved XCam account against Xiaomi's regional camera event services. It does not modify XCam, its bridge, saved sessions, camera settings, or surveillance configuration. It never opens a camera stream.

It reuses XCam's Windows DPAPI session reader. Pass tokens, service cookies, signing keys, device IDs, media IDs and signed URLs remain in memory and are excluded from the report. One successfully decoded event thumbnail per sampled camera is saved locally; these images contain actual camera footage.

```powershell
dotnet run --project tools/XiaomiEventProbe -- --self-test
dotnet run --project tools/XiaomiEventProbe -- --output artifacts/xiaomi-event-probe
```

Options: `--session-file PATH`, `--output DIR`, `--days 1..7` (default 7), `--limit 1..20` (default 5), `--max-cameras 1..20` (default 4). The default session lookup also checks the normal user profile because the Codex shell can redirect LocalApplicationData into a sandbox.

The probe only allows device discovery, event list, alarm playlist and event thumbnail routes. Empty event lists do not prove image access or that surveillance is enabled. It tries the older alarm playlist when the event list supplies no usable image IDs. Events explicitly marked `isShowImg=false` are counted but skipped for image downloads. Reports contain model names, response field names, a small sample of event types/timestamps/lens fields, API outcomes, and image verification outcomes. Exit code 1 means a prerequisite failed; check the report's status for the outcome of individual endpoints even when exit code is 0.

Protocol references:

- Existing bridge `internal/cloud/cloud.go` in the supplied Xiaomi Camera Viewer source (MIT): token restoration, nonce generation and RC4 signing.
- [hass-xiaomi-miot camera implementation](https://github.com/al-one/hass-xiaomi-miot/blob/master/custom_components/xiaomi_miot/camera.py): regional event, playlist and encrypted image routes.
- [hass-xiaomi-miot cloud implementation](https://github.com/al-one/hass-xiaomi-miot/blob/master/custom_components/xiaomi_miot/core/xiaomi_cloud.py): camera API GET signing and service-token cookies.

This is a diagnostic experiment, not a production integration. A positive result only establishes access for the sampled account, region, models and time window.

Use `--events-only` to read event metadata without downloading camera thumbnails. Access to historical events does not establish real-time event delivery, a trustworthy human/animal classification, or lens-channel mappings suitable for triggering recordings.
