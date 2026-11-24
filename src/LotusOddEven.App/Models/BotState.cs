namespace LotusOddEven.App.Models;

/// <summary>
/// Bot lifecycle: wait for manual login/game entry, then run after [자동 시작].
/// </summary>
public enum BotState
{
    /// <summary>App loaded; user manually logs in and enters Lotus Odd/Even. No bot intervention.</summary>
    Standby = 0,

    /// <summary>Crop game view + monitor/bet loop active.</summary>
    Running = 1
}
