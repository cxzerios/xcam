namespace XCam.Models;

// Immutable: the input thread publishes the latest view; the video worker
// applies it before decoding/presenting, without blocking the UI on the GPU.
internal sealed record VideoView(double Zoom = 1, double CenterX = 0.5, double CenterY = 0.5);
