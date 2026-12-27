namespace LotusOddEven.App.Models;

/// <summary>Which crop path the bot uses after [시작].</summary>
public enum SiteCropKind
{
    /// <summary>Legacy nested #game_iframe → mainFrame → lotus iframe.</summary>
    Sho005Nested = 0,

    /// <summary>mn102 stream_frm 1200×674 letterbox.</summary>
    Mn102Letterbox = 1,

    /// <summary>sho-001 / sho-005 .mini-game-frame 1024×558 letterbox.</summary>
    Sho001Letterbox = 2
}
