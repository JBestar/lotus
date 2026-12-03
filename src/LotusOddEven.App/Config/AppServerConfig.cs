namespace LotusOddEven.App.Config;

/// <summary>
/// App license/update server (same host pattern as Biking).
/// </summary>
public static class AppServerConfig
{
    public const string AppServer = "http://42.125.249.227:8800/";
    public const string AppName = "lotus";
    public const string AppServerUrl = AppName + "/";

    public static string ApiBase => AppServer + AppServerUrl;
    public static string UpdateBase => AppServer + "download/" + AppServerUrl;

    public static string LoginUrl => ApiBase + "Login";
    public static string LogoutUrl => ApiBase + "LogOut";
    public static string KeepAliveUrl => ApiBase + "ActiveKeep";
    public static string VersionUrl => ApiBase + "version";

    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(20);
}
