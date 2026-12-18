# Local AI image probe

Runs the production detector against a local image with the full-frame scan and the overlapping small-object scan. Nothing is uploaded or saved from the image. Requires the XCam ONNX Runtime package and bundled YOLOX-S model.

```powershell
dotnet run --project tools/AiImageProbe -- ABSOLUTE_IMAGE_PATH ABSOLUTE_YOLOX_S_MODEL_PATH [cropX cropY cropWidth cropHeight [confidence]]
```

Use crop arguments to exclude app chrome and black borders from a screenshot. Printed counts and timing are diagnostic observations, not a general accuracy benchmark. The owner's cat screenshot produced zero animals with the full-frame pass and one cat with overlapping scans at the default 30% threshold. Private reference screenshots are not copied into this tool.


Confidence is an optional decimal such as `0.1` after the four crop arguments. The tool prints accepted boxes and counts; production Inspect AI can additionally display weak candidates separately.

Offline model comparison uses `--compare PROFILE MANIFEST MODEL_PATH REPORT_PATH`. The models remain under `artifacts/model-comparison/models`; the app is not changed. `compare-models.ps1` reproduces all 13 profiles sequentially after the official model files have been downloaded. See `artifacts/model-comparison/REPORT.md` for sources, hashes, methodology and limitations. `ModelComparison.cs` supports the bundled YOLOX models, YOLOv10 end-to-end exports, raw YOLO11 exports and the downloaded YOLO26 end-to-end exports. Each alternative is tested at 640px, on CPU with one thread, with and without overlapping scans. The same XCam category filtering and duplicate suppression is applied.

The comparison writes box coordinates and reports, not camera images. The current input manifest references private local saved event images and temporary attachments; those inputs must exist to reproduce it. Current-model results are cross-checked against the earlier threshold audit. Accuracy results are a small count/class audit, not a general accuracy percentage or mAP. Timing excludes video capture, image decoding and model loading; private memory refers to the isolated harness process, not the full CCTV application.
