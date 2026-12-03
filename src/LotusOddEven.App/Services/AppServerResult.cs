namespace LotusOddEven.App.Services;

/// <summary>Mirrors Biking BLR_* result codes from HttpAppClient.</summary>
public enum AppServerResult
{
    CannotConnect = -1,
    InvalidServer = -2,
    InvalidUrl = -3,
    InvalidId = 0,
    Success = 1,
    InvalidPassword = 2,
    UsageExpired = 3,
    UserBlocked = 4,
    MultiUse = 5,
    SessionOut = 10,
    InvalidParam = 0xFF,
}
