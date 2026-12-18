[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$executable = Join-Path $PSScriptRoot 'bin\Release\net8.0-windows\AiImageProbe.exe'
$manifest = Join-Path $workspace 'artifacts\detection-audit\samples.json'
$destination = Join-Path $workspace 'artifacts\model-comparison'
# Downloaded models are diagnostic data under artifacts, never installed in XCam/Models.
$cases = @(
    @('yolox-nano', 'XCam\Models\AI\yolox_nano.onnx'),
    @('yolox-s-full', 'XCam\Models\AI\yolox_s.onnx'),
    @('yolox-s-detailed', 'XCam\Models\AI\yolox_s.onnx'),
    @('yolov10n-full', 'artifacts\model-comparison\models\yolov10n.onnx'),
    @('yolov10n-detailed', 'artifacts\model-comparison\models\yolov10n.onnx'),
    @('yolov10s-full', 'artifacts\model-comparison\models\yolov10s.onnx'),
    @('yolov10s-detailed', 'artifacts\model-comparison\models\yolov10s.onnx'),
    @('yolo11n-full', 'artifacts\model-comparison\models\yolo11n.onnx'),
    @('yolo11n-detailed', 'artifacts\model-comparison\models\yolo11n.onnx'),
    @('yolo26n-full', 'artifacts\model-comparison\models\yolo26n.onnx'),
    @('yolo26n-detailed', 'artifacts\model-comparison\models\yolo26n.onnx'),
    @('yolo26s-full', 'artifacts\model-comparison\models\yolo26s.onnx'),
    @('yolo26s-detailed', 'artifacts\model-comparison\models\yolo26s.onnx')
)
foreach ($case in $cases) {
    if (-not (Test-Path -LiteralPath (Join-Path $workspace $case[1]))) { throw ('Missing model: ' + $case[1] + '. See model-comparison/REPORT.md for official sources.') }
}
dotnet build $PSScriptRoot --no-restore -c Release
if ($LASTEXITCODE -ne 0) { throw 'Diagnostic build failed.' }
# Sequential fresh processes keep competing model workloads out of timing measurements.
foreach ($case in $cases) {
    & $executable --compare $case[0] $manifest (Join-Path $workspace $case[1]) (Join-Path $destination ($case[0] + '.json'))
    if ($LASTEXITCODE -ne 0) { throw ('Comparison failed: ' + $case[0]) }
}
python (Join-Path $destination 'make_report.py')
if ($LASTEXITCODE -ne 0) { throw 'Report generation failed.' }
