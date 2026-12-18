using System.Globalization;
using System.Text.Json;

namespace XCam.Models;

internal enum CameraSettingKind { Boolean, Choice, Number, Text }
internal sealed record CameraSettingOption(int Value, string Name) { public override string ToString() => Name; }
internal sealed record CameraProperty(string Key, string Name, string Group, int Siid, int Piid,
    CameraSettingKind Kind, bool Writable = true, int Minimum = 0, int Maximum = 0, int Step = 1,
    CameraSettingOption[]? Options = null, string Help = "")
{
    internal object Validate(object value)
    {
        if (!Writable) throw new ArgumentException("This setting is read-only.");
        if (Kind == CameraSettingKind.Boolean && value is bool flag) return flag;
        if ((Kind == CameraSettingKind.Number || Kind == CameraSettingKind.Choice) &&
            int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
        {
            if (Kind == CameraSettingKind.Choice && Options?.Any(option => option.Value == number) == true) return number;
            if (Kind == CameraSettingKind.Number && number >= Minimum && number <= Maximum && (number - Minimum) % Step == 0) return number;
        }
        if (Kind == CameraSettingKind.Text && value is string text &&
            TimeOnly.TryParseExact(text, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return text;
        throw new ArgumentException(Kind == CameraSettingKind.Text ? "Use a time in HH:mm:ss format." : $"Choose a valid value for {Name}.");
    }

    internal bool Accepts(JsonElement value) => Kind switch {
        CameraSettingKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        CameraSettingKind.Number or CameraSettingKind.Choice => value.TryGetInt32Safe(out _),
        _ => value.ValueKind == JsonValueKind.String
    };
}
internal sealed record CameraAction(string Key, string Name, int Siid, int Aiid, string Help, bool Destructive = false);
internal sealed record CameraModelProfile(CameraProperty[] Properties, CameraAction[] Actions)
{
    // MIoT ids ported from upstream src/cloud/Miot.cpp. Models with overlapping
    // ids have separate mappings; an unknown model is never offered guessed writes.
    internal static CameraModelProfile? ForModel(string model)
    {
        bool cw300 = model is "mxiang.camera.moc001" or "mxiang.camera.moc006";
        bool cw700 = model == "isa.camera.700sa";
        bool dual = model.Contains("500dh") || model.Contains("cw500") || model.Contains(".hlmax");
        if (!cw300 && !cw700 && !dual && !model.Contains("hlc8")) return null;
        static CameraSettingOption[] Choices(params (int Value, string Name)[] values) => values.Select(value => new CameraSettingOption(value.Value, value.Name)).ToArray();
        static CameraProperty B(string key, string name, string group, int s, int p, bool write = true) => new(key, name, group, s, p, CameraSettingKind.Boolean, write);
        static CameraProperty E(string key, string name, string group, int s, int p, CameraSettingOption[] options, bool write = true) => new(key, name, group, s, p, CameraSettingKind.Choice, write, Options: options);
        static CameraProperty N(string key, string name, string group, int s, int p, int min = 0, int max = 0, int step = 1, bool write = false, string help = "") => new(key, name, group, s, p, CameraSettingKind.Number, write, min, max, step, Help: help);
        static CameraProperty T(string key, string name, string group, int s, int p, bool write = false) => new(key, name, group, s, p, CameraSettingKind.Text, write);
        var properties = new List<CameraProperty> {
            B("on", "Camera on", "Image", 2, 1),
            E("night-shot", "Night vision", "Image", 2, 3, Choices((0,"Off"),(1,"On"),(2,"Auto"))),
            B("hdr-mode", "HDR", "Image", 2, 9),
            E("image-rollover", "Flip image", "Image", 2, 2, Choices((0,"Normal"),(180,"Upside down"))),
            B("image-distortion-correction", "Distortion correction", "Image", 2, 12),
            B("time-watermark", "Timestamp overlay", "Image", 2, 4),
            B("motion-detection", "Motion detection", "Detection", 5, 1),
            E("detection-sensitivity", "Sensitivity", "Detection", 5, 3, Choices((1,"Low"),(2,"High"),(3,"Highest"))),
            N("alarm-interval", "Alarm interval (minutes)", "Detection", 5, 2, 1, 30, 1, true, "Minutes between repeated motion alerts."),
            T("motion-detection-start-time", "Active from", "Detection", 5, 4, true),
            T("motion-detection-end-time", "Active until", "Detection", 5, 5, true),
            B("human-detection", "Human detection", "Detection", 13, 4),
            B("move-detection", "Frame change detection", "Detection", 13, 5),
            B("motion-tracking", "Track movement", "Tracking", 2, 8),
            B("human-tracking", "Track people", "Tracking", 2, 10),
            B("ai-frame", "Highlight detections", "Tracking", 2, 11),
            B("indicator-light", "Status LED", "Lights and sound", 3, 1),
            B("hl-filllight-switch", "Fill light", "Lights and sound", 6, 16),
            N("hl-filllight-lum", "Fill light brightness", "Lights and sound", 6, 11, 0, 100, 5, true),
            B("hl-audible-alarm", "Siren", "Lights and sound", 6, 10),
            B("hl-nightvision-state", "Night vision active", "Lights and sound", 6, 17, false),
            E("recording-mode", "SD recording mode", "Recording and storage", 2, 7, Choices((0,"Continuous"),(1,"On motion"),(2,"Off"))),
            E("sd-status", "SD card", "Recording and storage", 4, 1, Choices((0,"Ready"),(1,"Not inserted"),(2,"Low space"),(3,"Device error"),(4,"Formatting"),(5,"Ejected"),(6,"Not initialised"),(7,"Too small"),(8,"Incompatible"),(9,"File error")), false),
            N("sd-total", "SD total (KB)", "Recording and storage", 4, 2),
            N("sd-free", "SD free (KB)", "Recording and storage", 4, 3),
            N("sd-used", "SD used (KB)", "Recording and storage", 4, 4),
            T("hl-get-location", "Current position", "Pan and tilt", 6, 12),
            N("active-fav-area", "Active preset", "Pan and tilt", 9, 2, 0, 64, 1, true, "Applying a saved preset moves the motorised lens."),
            T("fav-area", "Saved positions", "Pan and tilt", 9, 1)
        };
        if (dual) properties.AddRange([
            B("dome-switch", "Motorised lens on", "Dual lens", 6, 25),
            B("box-switch", "Fixed lens on", "Dual lens", 6, 26),
            E("box-dome-linkage", "Lens linkage", "Dual lens", 6, 27, Choices((-1,"Default"),(0,"Off"),(1,"On")))
        ]);
        var actions = new List<CameraAction> {
            new("ptz-calibrate", "Calibrate pan and tilt", 2, 1, "The motorised lens will sweep its full range."),
            new("restart-device", "Restart camera", 2, 2, "The camera will disconnect for about a minute.", true),
            new("sd-format", "Format SD card", cw300 ? 3 : 4, 1, "Permanently erases every recording on this camera's SD card.", true),
            new("sd-eject", "Eject SD card", cw300 ? 3 : 4, 2, "Stops access to the SD card so it can be removed safely.")
        };
        if (!cw300 && !cw700) actions.InsertRange(1, [new("ptz-calibrate-x", "Calibrate horizontal", 2, 3, "The motorised lens will sweep horizontally."), new("ptz-calibrate-y", "Calibrate vertical", 2, 4, "The motorised lens will sweep vertically.")]);
        if (cw300)
        {
            string[] absent = ["hdr-mode", "motion-tracking", "hl-filllight-lum", "hl-nightvision-state", "hl-get-location", "active-fav-area", "fav-area"];
            properties.RemoveAll(property => absent.Contains(property.Key));
            properties = properties.Select(property => property.Key switch {
                "image-rollover" => property with { Piid = 4, Name = "Rotate image", Options = Choices((0,"Normal"),(90,"90 degrees"),(180,"Upside down"),(270,"270 degrees")) },
                "time-watermark" => property with { Piid = 5 },
                "image-distortion-correction" => property with { Piid = 14 },
                "detection-sensitivity" => property with { Options = Choices((0,"Low"),(1,"Medium"),(2,"High")) },
                "human-detection" => property with { Siid = 8, Piid = model.EndsWith("006") ? 22 : 14 },
                "move-detection" => property with { Siid = 8, Piid = model.EndsWith("006") ? 23 : 15 },
                "human-tracking" => property with { Piid = 9 },
                "ai-frame" => property with { Piid = 10 },
                "indicator-light" => property with { Siid = 4 },
                "hl-filllight-switch" => property with { Siid = 16, Piid = 1 },
                "hl-audible-alarm" => property with { Siid = 2, Piid = 16, Name = "Siren and warning light" },
                "recording-mode" => property with { Piid = 11, Options = Choices((0,"Off"),(1,"On motion"),(2,"Continuous")) },
                "sd-status" or "sd-total" or "sd-free" or "sd-used" => property with { Siid = 3 },
                _ => property
            }).ToList();
            properties.Add(B("auto-sound-light-warning", "Automatic sound and light warning", "Lights and sound", 2, 15));
        }
        if (cw700)
        {
            properties.RemoveAll(property => property.Key == "hdr-mode");
            properties = properties.Select(property => property.Key switch {
                "night-shot" => property with { Options = Choices((0,"Off"),(1,"On"),(2,"Auto"),(3,"Auto full colour"),(4,"Full colour"),(5,"Smart full colour")) },
                "image-rollover" => property with { Name = "Rotate image", Options = Choices((0,"Normal"),(90,"90 degrees"),(180,"Upside down"),(270,"270 degrees")) },
                "detection-sensitivity" => property with { Options = Choices((1,"Low"),(2,"Medium"),(3,"High")) },
                "recording-mode" => property with { Options = Choices((0,"Off"),(1,"On motion"),(2,"Continuous")) },
                _ => property
            }).ToList();
        }
        return new(properties.ToArray(), actions.ToArray());
    }
}

internal static class CameraJson
{
    internal static bool TryGetInt32Safe(this JsonElement value, out int number)
    { number = 0; return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number); }
}
