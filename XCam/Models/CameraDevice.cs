using System.ComponentModel;

namespace XCam.Models;

internal sealed record AccountSession(string UserId, string Region, string Token);

internal sealed record CameraDevice(string Id, string Name, string Model, string Ip, string Mac, string Channel = "") : INotifyPropertyChanged
{
    private bool isChosen;
    public bool IsChosen
    {
        get => isChosen;
        set { if (isChosen == value) return; isChosen = value; PropertyChanged?.Invoke(this, new(nameof(IsChosen))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    public string LensKey => Id + ":" + (Channel == "" ? "0" : Channel);
    public string LensLabel => Channel != "" && Channel != "0" ? "Fixed lens" : "Main lens";
    public string Detail => $"{Model}  ·  {(string.IsNullOrWhiteSpace(Ip) ? "LAN discovery" : Ip)}";
    public string DisplayModel => (Model.Contains("500dh") || Model.Contains("cw500") || Model.Contains(".hlmax") ? "CW500" :
        Model.Contains("hlc8") ? "CW400" : Model.StartsWith("mxiang.camera.moc") ? "CW300" :
        Model == "isa.camera.700sa" ? "CW700S" : Model) +
        (Channel != "" && Channel != "0" ? " · Fixed lens" : " · Main lens");
    public bool SupportsPtz => (Channel == "" || Channel == "0") &&
        (Model.Contains("hlc8") || Model.Contains("500dh") || Model.Contains("cw500") ||
         Model.Contains(".hlmax") || Model is "mxiang.camera.moc001" or "mxiang.camera.moc006" or "isa.camera.700sa");
}

internal sealed record RegionOption(string Code, string Name)
{
    public override string ToString() => Name;
}
internal sealed record QualityOption(string Code, string Name)
{
    public override string ToString() => Name;
}
