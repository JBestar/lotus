using System.IO;
using System.Text.Json;

namespace LotusOddEven.App.Services;

public sealed class SessionSettings
{
    public decimal TargetProfit { get; set; } = 100_000;
    public decimal StopLoss { get; set; } = 100_000;
    public bool VirtualBetting { get; set; }
    /// <summary>유저가 입력한 가상 보유금액. 정산으로 변한 잔액은 넣지 않습니다.</summary>
    public decimal? EnteredVirtualBalance { get; set; }
    /// <summary>이전 session-settings.json 의 virtualBalance. 입력값이 없을 때만 읽습니다.</summary>
    public decimal? VirtualBalance { get; set; }
    public string SiteDomain { get; set; } = "";
    public string SiteUserId { get; set; } = "";
    public string SitePassword { get; set; } = "";
    public string Algorithm { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public bool UnderOver { get; set; } = true;
    public bool RedBlack { get; set; } = true;
    public int TargetStreak { get; set; } = 5;
    public int StepFinishRound { get; set; } = 8;
}

/// <summary>수익종료, 손실종료, 가상베팅 입력값을 프로젝트 appdata에 보관합니다.</summary>
public sealed class SessionSettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;

    public SessionSettingsStore()
    {
        _filePath = Path.Combine(AppStorage.DirectoryPath, "session-settings.json");
    }

    public SessionSettings Load()
    {
        if (!File.Exists(_filePath))
            return new SessionSettings();

        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<SessionSettings>(json, JsonOpts) ?? new SessionSettings();
        }
        catch
        {
            return new SessionSettings();
        }
    }

    public void Save(SessionSettings settings)
    {
        File.WriteAllText(_filePath, JsonSerializer.Serialize(settings, JsonOpts));
    }
}
