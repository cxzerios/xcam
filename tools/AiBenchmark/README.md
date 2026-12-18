# AI performance benchmark

This tool builds the pre-optimization AI service (`Baseline=true`) or the current service. The baseline source is preserved under `Baseline` for repeatable comparisons. Both use the same ONNX Runtime version and bundled weights. Reports exclude account credentials and do not copy reference images.

Build into separate directories:

```powershell
dotnet build tools/AiBenchmark -c Release -p:Baseline=true -o artifacts/ai-performance/baseline-bin
dotnet build tools/AiBenchmark -c Release -o artifacts/ai-performance/optimized-bin
```

Run service replay in a fresh process for each case:

```powershell
artifacts/ai-performance/optimized-bin/AiBenchmark.exe --mode detailed --lenses 3 --seconds 18 --image ABSOLUTE_IMAGE_PATH --crop 14,281,940,529 --report artifacts/ai-performance/after-detailed-3.json
```

Modes: `off`, `economy`, `balanced`, `detailed`. Baseline supports `off`, `balanced` (single pass), and `detailed` (overlapping scans). The baseline program represents frames as planar floats, matching the old service. The optimized program uses reusable packed bytes, matching the new capture path. Warm-up is excluded. Explicit garbage collection occurs only before measurement and after AI off, never during the measured window; the product does not force GC. Private bytes and working set are sampled every 100ms. CPU is reported both as one-core equivalent and normalized by logical processor count. Allocations are cumulative managed allocations, not a memory leak or retained RAM. Model memory, initial input fixture and runtime overhead are included.

`--accuracy` runs the three optimized modes against the supplied crop and reports accepted/weak detections. It is a small regression set, not an accuracy benchmark or a guarantee for other footage. Image and crop arguments are optional; a neutral synthetic frame is used otherwise.

`--video` runs a hidden WPF helper with independent 640x360 H.264/H.265 GPU surfaces at approximately 15fps per lens. It includes native frame readback, conversion, inference, and a 100ms dispatcher heartbeat, but excludes network access, 2.5K camera streams and the full XCam shell. It never signs in or moves a real camera. `--seconds`, `--lenses`, `--mode`, and `--report` still apply; image arguments do not.

Run cases sequentially without other benchmarks/builds competing for CPU. Short replay results vary with background activity and do not establish low-spec PC minimum requirements.
