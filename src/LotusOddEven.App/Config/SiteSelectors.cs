namespace LotusOddEven.App.Config;

/// <summary>
/// CSS selectors for lobby / game automation (sho-005.com 등).
/// F12로 확인한 값만 이 파일에 모아 두고 수정한다.
/// </summary>
public static class SiteSelectors
{
    public const string OpenLoginModal = "a.login-modal";
    public const string LoginIdInput = "#userid";
    public const string LoginPasswordInput = "#passwd";
    public const string LoginSubmitButton = "#login-btn";
    public const string LoggedInMarker = "ul.user-info01 li:nth-child(6) a";
    public const string LoggedInText = "로그아웃";

    public const string BalanceAmount = "#temp_cart strong.mb_point";
    public const string BalanceAmountFallback = "span.mb_point";
    /// <summary>mn102.com cart — first .money-color under 보유머니 row.</summary>
    public const string BalanceAmountMn102 = ".money-info-item .money-color";

    public const string GameCropRoot =
        "iframe[src*='lotus.livevd.com'], iframe[src*='/oe'], iframe[src*='play.lotusgm.net'], iframe[name='stream_frm']";
    public const string GameCropShell = "#game_iframe";
    public const string GameCropShellFallback = "#mini_screen, .mini-game-frame-container, .scaled-iframe-wrapper";
    public const string MainFrameIframe =
        "iframe[name='mainFrame'], #mini_screen > iframe, iframe[name='stream_frm'], iframe[src*='play.lotusgm.net']";
    public const string GameIframeWrap = ".iframewrap, .scaled-iframe-wrapper";

    public const string HideOnCrop =
        ".header-arr, #leftmenu, #rightmenu, .footer, .footer.only_pc, .hader_top_arr, .top-up-arrow, " +
        "header.header, .navbar, .navbar-bottom, .footer_wrap, .under-navbar, .v-navigation-drawer";

    // --- Parent betting (mn102.com) ---
    public const string Mn102CloseTimer = ".close-timer";
    public const string Mn102TurnValue = ".turn-value";
    public const string Mn102BetAmountInput = "input.bet-amount";
    public const string Mn102BetSubmit = "button.cart_btn2";

    // --- Live game (lotus iframe) ---
    public const string RoundNumber = ".timer-item.round";
    public const string Countdown = ".timer-countdown .embossed";
    public const string OpenHand = ".oddeven-hands.open";
    public const string HiddenHand = ".oddeven-hands.hidden";
    public const string OpenCardSvg = ".oddeven-hands.open .card-box svg";
    public const string GameResultRow = "table.table-standings tbody tr";

    // --- Parent betting (UO / RB only) ---
    public const string BetZoneRedBlack = ".btn_zone01";
    public const string BetZoneUnderOver = ".btn_zone02";
    public const string BetAmountInput = "#price";
    public const string BetSubmit = "#btnBett";
    public const string BettingLock = ".betting_lock";

    public const string MiniGameMenuText = "미니게임";
    public const string LotusOddEvenText = "로투스홀짝";
    public const string LotusOddEvenTextAlt = "로터스홀짝";
}
