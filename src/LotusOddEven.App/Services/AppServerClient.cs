using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using LotusOddEven.App.Config;

namespace LotusOddEven.App.Services;

public interface IAppKeepAliveSource
{
    bool IsAutoRunning { get; }
    bool IsRealMode { get; }
    long StartMoney { get; }
    long CurrentMoney { get; }
    long VirtualStartMoney { get; }
    long VirtualCurrentMoney { get; }
    string BettingDomain { get; }
    string BettingUserId { get; }
}

/// <summary>
/// Plain-HTTP port of Biking CHttpAppClient (no RSA/AES — APP_SERVER is http://).
/// </summary>
public sealed class AppServerClient : IDisposable
{
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private CancellationTokenSource? _kaCts;
    private Task? _kaTask;

    public string? Session { get; private set; }
    public int RemainedTime { get; private set; }
    public int VipLevel { get; private set; }
    public string UserId { get; private set; } = "";
    public string Password { get; private set; } = "";
    public string LastAppVersion { get; private set; } = "";

    public event Action<AppServerResult>? KeepAliveFailed;

    public AppServerClient()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LotusOddEven/1.0");
    }

    public static string GetLocalVersion()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileVersion))
                    return info.FileVersion!;
            }
        }
        catch { /* fall through */ }

        var ver = typeof(AppServerClient).Assembly.GetName().Version;
        return ver is null ? "1.0.0.0" : $"{ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}";
    }

    public static string GetMacAddress()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var gateways = nic.GetIPProperties().GatewayAddresses;
                if (gateways.Count == 0 || gateways.All(g => g.Address.Equals(IPAddress.Any) || g.Address.Equals(IPAddress.IPv6Any)))
                    continue;

                var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                if (bytes.Length < 6 || bytes.All(b => b == 0))
                    continue;

                return string.Join("-", bytes.Take(6).Select(b => b.ToString("X2")));
            }

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                if (bytes.Length >= 6 && bytes.Any(b => b != 0))
                    return string.Join("-", bytes.Take(6).Select(b => b.ToString("X2")));
            }
        }
        catch { /* ignore */ }

        return "00-00-00-00-00-00";
    }

    public async Task<AppServerResult> LoginAsync(string userId, string password, bool forceLogin = false, CancellationToken ct = default)
    {
        UserId = userId;
        Password = password;

        var qs = BuildQuery(new Dictionary<string, string>
        {
            ["username"] = userId,
            ["password"] = password,
            ["force"] = forceLogin ? "1" : "0",
            ["machine"] = GetMacAddress(),
        });

        try
        {
            using var resp = await _http.GetAsync(AppServerConfig.LoginUrl + "?" + qs, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var result = ParseResult(body);
            if (result == AppServerResult.Success)
                ApplySuccessBody(body, resp);
            return result;
        }
        catch
        {
            return AppServerResult.CannotConnect;
        }
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        try
        {
            using var _ = await _http.GetAsync(AppServerConfig.LogoutUrl, ct).ConfigureAwait(false);
        }
        catch { /* ignore */ }
    }

    public async Task<(bool Ok, string Version, Dictionary<string, string> Files)> GetVersionAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync(AppServerConfig.VersionUrl, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (ParseResult(body) != AppServerResult.Success)
                return (false, "", new Dictionary<string, string>());

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("version", out var verEl))
                return (false, "", new Dictionary<string, string>());

            var version = verEl.GetString() ?? "";
            LastAppVersion = version;
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesEl.EnumerateArray())
                {
                    var path = item.TryGetProperty("path", out var p) ? p.GetString() : null;
                    var md5 = item.TryGetProperty("value", out var v) ? v.GetString() : null;
                    if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(md5))
                        files[path] = md5;
                }
            }

            return (true, version, files);
        }
        catch
        {
            return (false, "", new Dictionary<string, string>());
        }
    }

    public async Task<AppServerResult> SendKeepAliveAsync(IAppKeepAliveSource src, CancellationToken ct = default)
    {
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["running"] = src.IsAutoRunning ? "1" : "0",
                ["betting_domain"] = src.BettingDomain ?? "",
                ["betting_user"] = src.BettingUserId ?? "",
                ["betting"] = src.IsRealMode ? "1" : "0",
                ["money_begin"] = src.StartMoney.ToString(),
                ["money_current"] = src.CurrentMoney.ToString(),
                ["virtual_begin"] = src.VirtualStartMoney.ToString(),
                ["virtual_current"] = src.VirtualCurrentMoney.ToString(),
                ["app_title"] = AppServerConfig.AppName,
                ["app_version"] = GetLocalVersion(),
            });

            using var resp = await _http.PostAsync(AppServerConfig.KeepAliveUrl, content, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var result = ParseResult(body);
            if (result == AppServerResult.Success)
                ApplySuccessBody(body, resp);
            return result;
        }
        catch
        {
            return AppServerResult.CannotConnect;
        }
    }

    public void StartKeepAlive(IAppKeepAliveSource source)
    {
        StopKeepAlive();
        _kaCts = new CancellationTokenSource();
        var ct = _kaCts.Token;
        _kaTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(AppServerConfig.KeepAliveInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                AppServerResult result;
                try
                {
                    result = await SendKeepAliveAsync(source, ct).ConfigureAwait(false);
                }
                catch
                {
                    result = AppServerResult.CannotConnect;
                }

                if (result is AppServerResult.Success)
                    continue;

                if (result is AppServerResult.CannotConnect or AppServerResult.SessionOut)
                {
                    var relogin = await LoginAsync(UserId, Password, forceLogin: true, ct).ConfigureAwait(false);
                    if (relogin != AppServerResult.Success)
                        KeepAliveFailed?.Invoke(relogin);
                    continue;
                }

                KeepAliveFailed?.Invoke(result);
            }
        }, ct);
    }

    public void StopKeepAlive()
    {
        try { _kaCts?.Cancel(); } catch { /* ignore */ }
        _kaCts = null;
        _kaTask = null;
    }

    private void ApplySuccessBody(string body, HttpResponseMessage resp)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("remained", out var rem) &&
                int.TryParse(rem.GetString() ?? rem.ToString(), out var remained))
                RemainedTime = remained;
            if (root.TryGetProperty("vip", out var vip) &&
                int.TryParse(vip.GetString() ?? vip.ToString(), out var vipLvl))
                VipLevel = vipLvl;
            if (root.TryGetProperty("version", out var ver))
                LastAppVersion = ver.GetString() ?? LastAppVersion;
        }
        catch { /* ignore parse extras */ }

        try
        {
            var uri = new Uri(AppServerConfig.ApiBase);
            var cookies = _cookies.GetCookies(uri);
            var session = cookies["ci_session"];
            if (session is not null)
                Session = session.Value;
        }
        catch { /* ignore */ }

        _ = resp;
    }

    private static AppServerResult ParseResult(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return AppServerResult.InvalidServer;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var el))
                return AppServerResult.InvalidServer;

            var s = el.ValueKind == JsonValueKind.Number
                ? el.GetRawText()
                : el.GetString() ?? "";
            if (!int.TryParse(s, out var code))
                return AppServerResult.InvalidServer;
            return (AppServerResult)code;
        }
        catch
        {
            return AppServerResult.InvalidServer;
        }
    }

    private static string BuildQuery(Dictionary<string, string> pairs)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in pairs)
        {
            if (sb.Length > 0) sb.Append('&');
            sb.Append(Uri.EscapeDataString(k));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(v));
        }
        return sb.ToString();
    }

    public static string Describe(AppServerResult result) => result switch
    {
        AppServerResult.Success => "성공",
        AppServerResult.InvalidId or AppServerResult.InvalidPassword => "아이디나 비번이 옳바르지 않습니다.",
        AppServerResult.UsageExpired => "사용기간이 만료되었습니다.",
        AppServerResult.UserBlocked => "차단된 계정입니다.",
        AppServerResult.MultiUse => "이미 로그인되어있습니다.",
        AppServerResult.CannotConnect => "서버에 접속할 수 없습니다.",
        AppServerResult.SessionOut => "세션이 만료되었습니다.",
        AppServerResult.InvalidServer => "앱서버 응답이 올바르지 않습니다.",
        AppServerResult.InvalidUrl => "앱서버 URL이 올바르지 않습니다.",
        AppServerResult.InvalidParam => "앱서버 요청 파라미터가 올바르지 않습니다.",
        _ => $"알수 없는 오류로 인해 접속할수 없습니다. (code={(int)result})",
    };

    public void Dispose()
    {
        StopKeepAlive();
        _http.Dispose();
    }
}
