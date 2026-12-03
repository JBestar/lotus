using System.IO;
using System.Text.Json;

namespace LotusOddEven.App.Services;

public sealed class AppAccountInfo
{
    public string Id { get; set; } = "";
    public string Pwd { get; set; } = "";
    public bool SaveAccount { get; set; }
    public bool AutoLogin { get; set; }
}

/// <summary>Persists app-server credentials in the project appdata folder.</summary>
public sealed class AppAccountStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;

    public AppAccountStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(AppStorage.DirectoryPath, "app-account.json");
    }

    public AppAccountInfo Load()
    {
        if (!File.Exists(_filePath))
            return new AppAccountInfo();

        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<AppAccountInfo>(json, JsonOpts) ?? new AppAccountInfo();
        }
        catch
        {
            return new AppAccountInfo();
        }
    }

    public void Save(AppAccountInfo info)
    {
        var toSave = new AppAccountInfo
        {
            SaveAccount = info.SaveAccount,
            AutoLogin = info.SaveAccount && info.AutoLogin,
            Id = info.SaveAccount ? info.Id : "",
            Pwd = info.SaveAccount ? info.Pwd : "",
        };
        File.WriteAllText(_filePath, JsonSerializer.Serialize(toSave, JsonOpts));
    }
}
