using System.Text.Json;
using XCam.Models;
using XCam.Services;

namespace XCam.UI;

internal static class CameraSettingsPreview
{
    internal static CameraSettingsClient Create(CameraDevice camera) => new(new("preview", "sg", ""), camera, (method, _) => {
        if (method != "miot.get") throw new InvalidOperationException("Camera writes are disabled in the offline preview.");
        var profile = CameraModelProfile.ForModel(camera.Model);
        var result = profile?.Properties.Select(property => new {
            siid = property.Siid, piid = property.Piid, code = 0, value = Value(property)
        }).ToArray();
        return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result }));
    });
    private static object Value(CameraProperty property) => property.Key switch {
        "sd-total" => 124806608, "sd-used" => 124192544, "sd-free" => 614063,
        "motion-detection-start-time" => "00:00:00", "motion-detection-end-time" => "23:59:59",
        "fav-area" => "[{\"id\":1,\"x\":590,\"y\":40}]", "hl-get-location" => "{\"x\":918,\"y\":70}",
        "hl-audible-alarm" or "hl-filllight-switch" => false,
        _ => property.Kind switch {
            CameraSettingKind.Boolean => true,
            CameraSettingKind.Choice => property.Options?.FirstOrDefault()?.Value ?? 0,
            CameraSettingKind.Number => property.Minimum,
            _ => ""
        }
    };
}
