using System.Text.Json;
using XCam.Models;

namespace XCam.Services;

internal sealed class CameraSettingsClient
{
    private readonly AccountSession account;
    private readonly Func<string, object, Task<JsonElement>> call;
    private readonly SemaphoreSlim gate = new(1, 1);
    internal CameraDevice Camera { get; }
    internal CameraModelProfile? Profile { get; }
    internal Dictionary<string, JsonElement> Values { get; private set; } = [];
    internal bool Loaded { get; private set; }
    internal int ReadRevision { get; private set; }
    internal bool Busy { get; private set; }
    internal string Error { get; private set; } = "";
    internal event Action? Changed;

    internal CameraSettingsClient(AccountSession owner, CameraDevice camera, Func<string, object, Task<JsonElement>>? transport = null)
    {
        account = owner; Camera = camera; Profile = CameraModelProfile.ForModel(camera.Model);
        call = transport ?? new XiaomiBridge().CallAsync;
    }

    internal bool Supports(string key) => Loaded && Values.ContainsKey(key);
    internal bool Boolean(string key) => Values.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.True;
    internal int? Number(string key) => Values.TryGetValue(key, out var value) && value.TryGetInt32Safe(out int number) ? number : null;

    internal async Task RefreshAsync() => await RunAsync(async () => {
        if (Profile == null) throw new BridgeException("Camera settings are not mapped for this model yet.");
        var response = await call("miot.get", new { user_id = account.UserId, did = Camera.Id, props = Profile.Properties.Select(property => new { siid = property.Siid, piid = property.Piid }).ToArray() });
        if (!response.TryGetProperty("result", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new BridgeException("The camera returned an unexpected settings response.");
        var values = new Dictionary<string, JsonElement>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (!Successful(entry) || !entry.TryGetProperty("siid", out var s) || !s.TryGetInt32Safe(out int siid) ||
                !entry.TryGetProperty("piid", out var p) || !p.TryGetInt32Safe(out int piid) || !entry.TryGetProperty("value", out var value)) continue;
            var property = Profile.Properties.FirstOrDefault(item => item.Siid == siid && item.Piid == piid);
            if (property != null && property.Accepts(value)) values[property.Key] = value.Clone();
        }
        Values = values; Loaded = true; ReadRevision++;
    });

    internal async Task WriteAsync(string key, object value) => await RunAsync(async () => {
        var property = Profile?.Properties.FirstOrDefault(item => item.Key == key);
        if (property == null || !Supports(key)) throw new BridgeException("This setting is not available on this camera.");
        object validated = property.Validate(value);
        var response = await call("miot.set", new { user_id = account.UserId, did = Camera.Id, props = new[] { new { siid = property.Siid, piid = property.Piid, value = validated } } });
        if (!response.TryGetProperty("result", out var entries) || entries.ValueKind != JsonValueKind.Array ||
            !entries.EnumerateArray().Any(entry => Successful(entry) && Id(entry, "siid") == property.Siid && Id(entry, "piid") == property.Piid))
            throw new BridgeException($"The camera did not accept {property.Name}. Refresh and try again.");
        Values[key] = JsonSerializer.SerializeToElement(validated);
    });

    internal bool CanInvoke(CameraAction action) => Profile?.Actions.Contains(action) == true && Loaded &&
        (action.Key.StartsWith("sd-") ? Supports("sd-status") : action.Key.StartsWith("ptz-") ?
            (Camera with { Channel = "" }).SupportsPtz : Supports("on"));

    internal async Task InvokeAsync(CameraAction action) => await RunAsync(async () => {
        if (!CanInvoke(action)) throw new BridgeException("This action is not available on this camera.");
        var response = await call("miot.action", new { user_id = account.UserId, did = Camera.Id, siid = action.Siid, aiid = action.Aiid, @in = Array.Empty<object>() });
        if (!response.TryGetProperty("result", out var result) || !Successful(result))
            throw new BridgeException($"The camera did not accept {action.Name}.");
    });

    private async Task RunAsync(Func<Task> operation)
    {
        await gate.WaitAsync(); Busy = true; Error = ""; Changed?.Invoke();
        try { await operation(); }
        catch (Exception ex) { Error = ex.Message; throw; }
        finally { Busy = false; gate.Release(); Changed?.Invoke(); }
    }

    private static int Id(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) && item.TryGetInt32Safe(out int number) ? number : -1;
    private static bool Successful(JsonElement value) => value.ValueKind == JsonValueKind.Object && Id(value, "code") == 0;
}
