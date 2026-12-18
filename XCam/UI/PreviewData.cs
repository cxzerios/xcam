using XCam.Models;

namespace XCam.UI;

internal static class PreviewData
{
    internal static IEnumerable<CameraDevice> Create(string dataset) => dataset switch
    {
        "Empty" => [],
        "One camera" => [Camera("01", "Courtyard", "isa.camera.500dh")],
        "Two lenses" => [Camera("01", "Courtyard", "isa.camera.500dh"), Camera("01", "Courtyard · fixed lens", "isa.camera.500dh") with { Channel = "1" }],
        "Worst case" => [
            Camera("01", "Northwest courtyard · apartment building entrance & delivery access", "isa.camera.500dh"),
            Camera("02", "ระเบียงชั้นบน · กล้องสวน / 客厅摄像头", "mxiang.camera.moc006"),
            Camera("03", "A", "isa.camera.hlc8a"),
            Camera("04", "Grandparents' apartment — kitchen / patio / side entrance", "vendor.camera.future-model-with-a-long-identifier"),
            Camera("01", "Courtyard · fixed lens 🌿", "isa.camera.500dh") with { Channel = "1" },
            Camera("06", "WestWingReceptionAndParcelDeliveryEntrance", "isa.camera.hlc8a")],
        "1,000 cameras" => Enumerable.Range(1, 1000).Select(index => Camera(index.ToString(), $"Building {1 + (index - 1) / 20:00} · Camera {index:0000}", "isa.camera.hlc8a")),
        _ => [Camera("01", "Courtyard", "isa.camera.500dh"), Camera("01", "Courtyard · fixed lens", "isa.camera.500dh") with { Channel = "1" }, Camera("02", "Front entrance", "isa.camera.hlc8a"), Camera("03", "Living room", "mxiang.camera.moc006")]
    };
    private static CameraDevice Camera(string id, string name, string model) => new("preview-" + id, name, model, "", "");
}
