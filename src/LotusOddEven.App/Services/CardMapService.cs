using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LotusOddEven.Core.Models;

namespace LotusOddEven.App.Services;

public sealed class CardMapEntry
{
    public int Rank { get; set; }
    public string Suit { get; set; } = "Spade";
}

/// <summary>
/// Persists SVG fingerprint → rank/suit mappings under %AppData%/LotusOddEven/card_map.json.
/// </summary>
public sealed class CardMapService
{
    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, CardMapEntry> _map = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public CardMapService()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LotusOddEven");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "card_map.json");
        Load();
    }

    public string FilePath => _path;
    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path))
            {
                _map = new Dictionary<string, CardMapEntry>(StringComparer.OrdinalIgnoreCase);
                return;
            }

            try
            {
                var json = File.ReadAllText(_path);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, CardMapEntry>>(json, JsonOpts);
                _map = parsed ?? new Dictionary<string, CardMapEntry>(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                _map = new Dictionary<string, CardMapEntry>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            var json = JsonSerializer.Serialize(_map, JsonOpts);
            File.WriteAllText(_path, json);
        }
    }

    public bool TryResolve(string fingerprint, out CardModel card)
    {
        card = null!;
        if (string.IsNullOrWhiteSpace(fingerprint))
            return false;

        lock (_gate)
        {
            if (!_map.TryGetValue(fingerprint, out var entry))
                return false;
            if (!Enum.TryParse<Suit>(entry.Suit, ignoreCase: true, out var suit))
                return false;
            if (entry.Rank is < 1 or > 10)
                return false;
            card = new CardModel(entry.Rank, suit);
            return true;
        }
    }

    public void Register(string fingerprint, int rank, Suit suit)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            throw new ArgumentException("Empty fingerprint.", nameof(fingerprint));
        if (rank is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(rank));

        lock (_gate)
        {
            _map[fingerprint] = new CardMapEntry { Rank = rank, Suit = suit.ToString() };
        }
        Save();
    }

    public static string HashFingerprintMaterial(string material)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(material ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
