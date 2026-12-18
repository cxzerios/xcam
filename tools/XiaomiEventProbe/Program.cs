// Separate, read-only cloud experiment. No streams, camera commands or session writes.
// Xiaomi signing follows the existing MIT-licensed bridge; camera routes are
// documented by the hass-xiaomi-miot project's camera.py (see README.md).
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XCam.Services;

return await Probe.Run(args);

internal static class Probe
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<int> Run(string[] args)
    {
        if (args.Contains("--self-test")) { SelfTest(); return 0; }
        if (args.Contains("--help"))
        {
            Console.WriteLine("Read-only Xiaomi event probe: [--session-file PATH] [--output DIR] [--days 7] [--limit 5] [--max-cameras 4] [--events-only]");
            return 0;
        }
        string output = Path.GetFullPath(Option(args, "--output") ?? Path.Combine("artifacts", "xiaomi-event-probe"));
        var report = new Report { StartedUtc = DateTimeOffset.UtcNow };
        string phase = "load_session";
        try
        {
            int days = Number(args, "--days", 7, 1, 7), limit = Number(args, "--limit", 5, 1, 20);
            int maxCameras = Number(args, "--max-cameras", 4, 1, 20);
            string normalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local", "XCam", "session.bin");
            string localPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XCam", "session.bin");
            string sessionFile = Option(args, "--session-file") ?? (File.Exists(normalPath) ? normalPath : localPath);
            var session = new SessionStore(sessionFile).Load();
            if (session == null) throw new ProbeError("no_saved_session");
            if (string.IsNullOrEmpty(session.UserId) || string.IsNullOrEmpty(session.Token)) throw new ProbeError("incomplete_saved_session");
            report.Region = string.IsNullOrEmpty(session.Region) ? "cn" : session.Region;
            report.DaysRequested = days;
            using var cloud = new CloudClient(session.Region);
            phase = "restore_session";
            await cloud.Restore(session.UserId, session.Token);
            report.Authentication = "success";
            phase = "list_cameras";
            var devices = await cloud.Api("POST", cloud.IotHost, "/app/v2/home/device_list_page", new { });
            var list = devices.GetProperty("result").GetProperty("list").EnumerateArray()
                .Where(d => Text(d, "model").Contains(".camera.") || Text(d, "model").Contains(".cateye."))
                .OrderBy(d => Text(d, "model"), StringComparer.Ordinal).ThenBy(d => Text(d, "did"), StringComparer.Ordinal)
                .ToArray();
            report.CamerasDiscovered = list.Length;
            long ended = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), begin = ended - (long)TimeSpan.FromDays(days).TotalMilliseconds;
            foreach (var device in list.Take(maxCameras))
            {
                var camera = new CameraResult { Alias = $"camera-{report.Cameras.Count + 1}", Model = Text(device, "model") };
                report.Cameras.Add(camera);
                string did = Text(device, "did");
                Console.WriteLine($"Checking {camera.Alias} ({camera.Model})...");
                var imageCandidates = new List<JsonElement>();
                foreach (string route in new[] { "/common/app/get/eventlist", "/miot/camera/app/v1/alarm/playlist/limit" })
                {
                    var endpoint = new EndpointResult { Path = route };
                    camera.Endpoints.Add(endpoint);
                    try
                    {
                        object data = route.Contains("eventlist")
                            ? new { did, model = camera.Model, doorBell = camera.Model.Contains(".cateye."), eventType = "Default", needMerge = true, sortType = "DESC", region = report.Region.ToUpperInvariant(), language = "en_US", beginTime = begin, endTime = ended, limit }
                            : (object)new { did, region = report.Region.ToUpperInvariant(), language = "en_US", beginTime = begin, endTime = ended, limit };
                        var response = await cloud.Api("GET", cloud.CameraHost("business"), route, data);
                        endpoint.ResponseKeys = Keys(response);
                        if (!response.TryGetProperty("data", out var container)) container = response;
                        string field = route.Contains("eventlist") ? "thirdPartPlayUnits" : "playUnits";
                        if (!container.TryGetProperty(field, out var events) || events.ValueKind != JsonValueKind.Array)
                        {
                            endpoint.Status = "unexpected_response_schema";
                            endpoint.DataKeys = Keys(container);
                            continue;
                        }
                        endpoint.Status = "success";
                        endpoint.EventsReturned = events.GetArrayLength();
                        endpoint.EventTypes = events.EnumerateArray().Select(e => Text(e, "eventType")).Where(t => t.Length > 0).Distinct().ToArray();
                        endpoint.Channels = events.EnumerateArray().Select(e => Text(e, "channel")).Where(t => t.Length > 0).Distinct().ToArray();
                        endpoint.ImagesHidden = events.EnumerateArray().Count(e => Text(e, "isShowImg").Equals("False", StringComparison.OrdinalIgnoreCase));
                        endpoint.Samples = events.EnumerateArray().OrderByDescending(e => Text(e, "eventType").Contains("PeopleMotion", StringComparison.OrdinalIgnoreCase)).Take(2).Select(Summarize).ToList();
                        foreach (var item in events.EnumerateArray())
                            if (HasText(item, "fileId") && HasText(item, "imgStoreId") && !Text(item, "isShowImg").Equals("False", StringComparison.OrdinalIgnoreCase)) imageCandidates.Add(item.Clone());
                        if (imageCandidates.Count > 0) break;
                    }
                    catch (Exception ex) { endpoint.Status = SafeError(ex); }
                }
                if (args.Contains("--events-only")) camera.Thumbnail = "not_requested";
                foreach (var evt in imageCandidates.OrderByDescending(e => Text(e, "eventType").Contains("PeopleMotion", StringComparison.OrdinalIgnoreCase)).Take(args.Contains("--events-only") ? 0 : 3))
                {
                    var attempt = new ImageAttempt { EventType = Text(evt, "eventType"), Channel = Text(evt, "channel"), ShowImage = Text(evt, "isShowImg") };
                    camera.ThumbnailAttempts.Add(attempt);
                    try
                    {
                        byte[] image = await cloud.Thumbnail(did, Text(evt, "fileId"), Text(evt, "imgStoreId"));
                        string? extension = ImageExtension(image);
                        if (extension == null) camera.Thumbnail = "unrecognized_image_data";
                        else
                        {
                            Directory.CreateDirectory(output);
                            string filename = camera.Alias + "-event." + extension;
                            await File.WriteAllBytesAsync(Path.Combine(output, filename), image);
                            camera.Thumbnail = "verified_" + extension;
                            camera.ThumbnailFile = filename;
                            camera.ThumbnailBytes = image.Length;
                        }
                        attempt.Status = camera.Thumbnail;
                        if (extension != null) break;
                    }
                    catch (Exception ex) { camera.Thumbnail = attempt.Status = SafeError(ex); }
                }
                if (imageCandidates.Count == 0) camera.Thumbnail = camera.Endpoints.Any(e => e.ImagesHidden > 0) ? "events_marked_no_viewable_image" : "no_event_with_image_ids";
                Save(output, report);
                Console.WriteLine($"{camera.Alias}: {string.Join(", ", camera.Endpoints.Select(e => e.Status + " (" + e.EventsReturned + " events)"))}; thumbnail: {camera.Thumbnail}");
            }
            report.Status = report.Cameras.Count > 0 && report.Cameras.All(c => c.Thumbnail.StartsWith("verified_")) ? "events_and_thumbnails_verified"
                : report.Cameras.Any(c => c.Thumbnail.StartsWith("verified_")) ? "event_access_verified_thumbnails_partial"
                : report.Cameras.Any(c => c.Endpoints.Any(e => e.EventsReturned > 0)) ? "events_verified_thumbnail_unconfirmed"
                : report.Cameras.Any(c => c.Endpoints.Any(e => e.Status == "success")) ? "api_accessible_no_events_returned" : "event_access_unconfirmed";
            Save(output, report);
            Console.WriteLine($"Result: {report.Status}. Report: {Path.Combine(output, "report.json")}");
            return 0;
        }
        catch (Exception ex)
        {
            report.Status = phase + ":" + SafeError(ex);
            Save(output, report);
            Console.WriteLine("Probe stopped: " + report.Status);
            return 1;
        }
    }

    private static Dictionary<string, object?> Summarize(JsonElement item)
    {
        var result = new Dictionary<string, object?> { ["fields"] = Keys(item), ["hasFileId"] = HasText(item, "fileId"), ["hasImageStoreId"] = HasText(item, "imgStoreId") };
        foreach (string field in new[] { "createTime", "startTime", "endTime", "expireTime", "duration", "eventType", "tags", "channel", "channelId", "lens", "lensId", "isAlarm", "isShowImg", "isCloud" })
            if (item.TryGetProperty(field, out var value) && value.GetRawText().Length <= 200) result[field] = value.Clone();
        return result;
    }

    internal static string Text(JsonElement item, string key) => item.TryGetProperty(key, out var value) ? value.ToString() : "";
    private static bool HasText(JsonElement item, string key) => !string.IsNullOrWhiteSpace(Text(item, key));
    private static string[] Keys(JsonElement item) => item.ValueKind == JsonValueKind.Object ? item.EnumerateObject().Select(p => p.Name).ToArray() : [];
    private static string? Option(string[] args, string flag) { int index = Array.IndexOf(args, flag); return index >= 0 && index + 1 < args.Length ? args[index + 1] : null; }
    private static int Number(string[] args, string flag, int fallback, int minimum, int maximum) => Option(args, flag) is { } value ? Math.Clamp(int.Parse(value), minimum, maximum) : fallback;
    private static string SafeError(Exception ex) => ex switch { ProbeError p => p.Message, HttpRequestException h => h.StatusCode is { } code ? "http_" + (int)code : "network_unavailable", TaskCanceledException => "request_timeout", CryptographicException => "cryptography_failed", JsonException => "invalid_json", _ => ex.GetType().Name };
    private static void Save(string output, Report report) { Directory.CreateDirectory(output); File.WriteAllText(Path.Combine(output, "report.json"), JsonSerializer.Serialize(report, JsonOptions)); }
    internal static string? ImageExtension(byte[] b) => b.Length >= 3 && b[0] == 0xff && b[1] == 0xd8 && b[2] == 0xff ? "jpg" : b.Length >= 8 && b.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "png" : null;

    private static void SelfTest()
    {
        if (Convert.ToHexString(CloudClient.Rc4(Encoding.ASCII.GetBytes("Key"), Encoding.ASCII.GetBytes("Plaintext"), 0)) != "BBF316E8D940AF0AD3") throw new Exception("RC4 known vector failed");
        byte[] key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        byte[] plaintext = Encoding.UTF8.GetBytes("Xiaomi read-only probe");
        if (!CloudClient.Rc4(key, CloudClient.Rc4(key, plaintext)).SequenceEqual(plaintext)) throw new Exception("RC4 drop-1024 round trip failed");
        using var doc = JsonDocument.Parse("{\"fileId\":\"private\",\"imgStoreId\":\"private\",\"url\":\"private-token\",\"eventType\":\"Person\",\"createTime\":123}");
        string sanitized = JsonSerializer.Serialize(Summarize(doc.RootElement));
        if (sanitized.Contains("private")) throw new Exception("Report redaction failed");
        if (ImageExtension([255, 216, 255, 0]) != "jpg" || ImageExtension([0, 1, 2]) != null) throw new Exception("Image header check failed");
        if (CloudClient.Sign("GET", "/app/test", new() { ["data"] = "{}" }, "nonce") != CloudClient.Sign("GET", "/test", new() { ["data"] = "{}" }, "nonce")) throw new Exception("API signature path failed");
        Console.WriteLine("PASS: RC4 known vector, RC4 drop-1024, report redaction, image headers, signature path. No account or network accessed.");
    }

    private sealed class Report
    {
        public DateTimeOffset StartedUtc { get; set; }
        public string Status { get; set; } = "in_progress";
        public string Authentication { get; set; } = "not_attempted";
        public string Region { get; set; } = "";
        public int DaysRequested { get; set; }
        public int CamerasDiscovered { get; set; }
        public List<CameraResult> Cameras { get; set; } = [];
    }
    private sealed class CameraResult
    {
        public string Alias { get; set; } = "";
        public string Model { get; set; } = "";
        public List<EndpointResult> Endpoints { get; set; } = [];
        public string Thumbnail { get; set; } = "not_attempted";
        public string? ThumbnailFile { get; set; }
        public int ThumbnailBytes { get; set; }
        public List<ImageAttempt> ThumbnailAttempts { get; set; } = [];
    }
    private sealed class ImageAttempt
    {
        public string EventType { get; set; } = "";
        public string Channel { get; set; } = "";
        public string ShowImage { get; set; } = "";
        public string Status { get; set; } = "";
    }
    private sealed class EndpointResult
    {
        public string Path { get; set; } = "";
        public string Status { get; set; } = "not_attempted";
        public int EventsReturned { get; set; }
        public int ImagesHidden { get; set; }
        public string[] EventTypes { get; set; } = [];
        public string[] Channels { get; set; } = [];
        public string[] ResponseKeys { get; set; } = [];
        public string[] DataKeys { get; set; } = [];
        public List<Dictionary<string, object?>> Samples { get; set; } = [];
    }
}

internal sealed class ProbeError(string reason) : Exception(reason);

internal sealed class CloudClient : IDisposable
{
    private readonly CookieContainer cookies = new();
    private readonly HttpClient http;
    private readonly string region;
    private byte[] security = [];
    private string userId = "", serviceToken = "";
    public string IotHost => string.IsNullOrEmpty(region) ? "api.io.mi.com" : region + ".api.io.mi.com";
    public string CameraHost(string service) => (string.IsNullOrEmpty(region) ? "" : region + ".") + service + ".smartcamera.api.io.mi.com";

    public CloudClient(string region)
    {
        if (!new[] { "", "cn", "sg", "de", "us", "ru", "i2" }.Contains(region)) throw new ProbeError("unsupported_region");
        this.region = region == "cn" ? "" : region;
        http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Android-7.1.1-1.0.0-ONEPLUS A3010-136-XCamEventProbe APP/xiaomi.smarthome APPV/62830");
    }

    public async Task Restore(string uid, string passToken)
    {
        userId = uid;
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://account.xiaomi.com/pass/serviceLogin?_json=true&sid=xiaomiio");
        request.Headers.Add("Cookie", $"userId={uid}; passToken={passToken}");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body.StartsWith("&&&START&&&") ? body[11..] : body);
        string location = Probe.Text(doc.RootElement, "location");
        if (string.IsNullOrEmpty(location)) throw new ProbeError("saved_session_expired_or_verification_required");
        security = Convert.FromBase64String(Probe.Text(doc.RootElement, "ssecurity"));
        var uri = new Uri(location);
        if (uri.Scheme != "https" || !(uri.Host.EndsWith(".mi.com") || uri.Host.EndsWith(".xiaomi.com"))) throw new ProbeError("unexpected_auth_redirect");
        using var finish = await http.GetAsync(uri);
        finish.EnsureSuccessStatusCode();
        foreach (Uri cookieUri in new[] { uri, finish.RequestMessage!.RequestUri!, new Uri("https://api.io.mi.com/"), new Uri("https://" + IotHost + "/") })
            foreach (Cookie cookie in cookies.GetCookies(cookieUri))
                if (cookie.Name == "serviceToken") serviceToken = cookie.Value;
        if (serviceToken.Length == 0) throw new ProbeError("missing_service_token");
    }

    public async Task<JsonElement> Api(string method, string host, string path, object data)
    {
        var (body, nonce) = await Request(method, host, path, data, false);
        string text = Encoding.UTF8.GetString(body).Trim();
        if (!text.StartsWith('{') && !text.StartsWith('[')) text = Encoding.UTF8.GetString(Rc4(nonce, Convert.FromBase64String(text)));
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("code", out var code) && code.ToString() != "0") throw new ProbeError("api_code_" + code.ToString());
        return doc.RootElement.Clone();
    }

    public async Task<byte[]> Thumbnail(string did, string fileId, string storeId)
    {
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        var (body, nonce) = await Request("GET", CameraHost("processor"), "/miot/camera/app/v1/img", new { did, fileId, stoId = storeId, segmentIv = Convert.ToBase64String(iv) }, true);
        if (Probe.ImageExtension(body) != null) return body;
        if (body.Length == 0 || body.Length % 16 != 0)
        {
            string error = Encoding.UTF8.GetString(body).Trim();
            if (!error.StartsWith('{'))
            {
                try { error = Encoding.UTF8.GetString(Rc4(nonce, Convert.FromBase64String(error))); }
                catch (FormatException) { throw new ProbeError("thumbnail_not_aes_image"); }
            }
            try
            {
                using var errorDoc = JsonDocument.Parse(error);
                string code = Probe.Text(errorDoc.RootElement, "code");
                throw new ProbeError("thumbnail_api_code_" + (code.Length > 0 && code.Length < 20 ? code : "unknown"));
            }
            catch (JsonException) { throw new ProbeError("thumbnail_not_aes_image"); }
        }
        using var aes = Aes.Create();
        aes.Key = security;
        return aes.DecryptCbc(body, iv, PaddingMode.PKCS7);
    }

    private async Task<(byte[] Body, byte[] SignedNonce)> Request(string method, string host, string path, object data, bool thumbnail)
    {
        // Keep the experiment restricted to these known read endpoints.
        bool valid = host == IotHost && method == "POST" && path == "/app/v2/home/device_list_page"
            || host == CameraHost("business") && method == "GET" && (path == "/common/app/get/eventlist" || path == "/miot/camera/app/v1/alarm/playlist/limit")
            || host == CameraHost("processor") && method == "GET" && path == "/miot/camera/app/v1/img";
        if (!valid) throw new ProbeError("route_not_allowlisted");
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60));
        byte[] signedNonce = SHA256.HashData(security.Concat(nonce).ToArray());
        string encodedNonce = Convert.ToBase64String(signedNonce);
        var parameters = new Dictionary<string, string> { ["data"] = JsonSerializer.Serialize(data) };
        parameters["rc4_hash__"] = Sign(method, path, parameters, encodedNonce);
        foreach (string key in parameters.Keys.ToArray()) parameters[key] = Convert.ToBase64String(Rc4(signedNonce, Encoding.UTF8.GetBytes(parameters[key])));
        parameters["signature"] = Sign(method, path, parameters, encodedNonce);
        parameters["ssecurity"] = Convert.ToBase64String(security);
        parameters["_nonce"] = Convert.ToBase64String(nonce);
        if (thumbnail) parameters["yetAnotherServiceToken"] = serviceToken;
        using var form = new FormUrlEncodedContent(parameters);
        string url = "https://" + host + path;
        if (method == "GET") url += "?" + await form.ReadAsStringAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = form;
        request.Headers.Add("Cookie", $"userId={userId}; serviceToken={serviceToken}; yetAnotherServiceToken={serviceToken}; locale=en_US; timezone=GMT%2B07%3A00; channel=MI_APP_STORE");
        request.Headers.Add("MIOT-ENCRYPT-ALGORITHM", "ENCRYPT-RC4");
        request.Headers.Add("X-XIAOMI-PROTOCAL-FLAG-CLI", "PROTOCAL-HTTP2");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        if (body.Length > 10 * 1024 * 1024) throw new ProbeError("response_too_large");
        return (body, signedNonce);
    }

    internal static string Sign(string method, string path, Dictionary<string, string> values, string nonce)
    {
        if (path.StartsWith("/app/")) path = path[4..];
        string input = method + "&" + path + "&" + string.Join("&", values.Select(kv => kv.Key + "=" + kv.Value)) + "&" + nonce;
        return Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(input)));
    }

    internal static byte[] Rc4(byte[] key, byte[] input, int discard = 1024)
    {
        byte[] state = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        int j = 0;
        for (int n = 0; n < 256; n++) { j = (j + state[n] + key[n % key.Length]) & 255; (state[n], state[j]) = (state[j], state[n]); }
        byte[] output = new byte[input.Length];
        int i = 0; j = 0;
        for (int n = -discard; n < input.Length; n++)
        {
            i = (i + 1) & 255; j = (j + state[i]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
            byte k = state[(state[i] + state[j]) & 255];
            if (n >= 0) output[n] = (byte)(input[n] ^ k);
        }
        return output;
    }

    public void Dispose() { http.Dispose(); CryptographicOperations.ZeroMemory(security); }
}

