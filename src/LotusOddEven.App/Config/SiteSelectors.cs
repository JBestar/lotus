namespace LotusOddEven.App.Config;

/// <summary>
/// CSS selectors for lobby / game automation (sho-005.com / sho-001.com / mn102.com).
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
    /// <summary>sho-001 / sho-005 Vue header money. Slip <c>span.mb_point</c> is present but empty.</summary>
    public const string BalanceAmountSho001 = ".app-header-user-bar__money";
    public const string BalanceAmountSho001Fallback = ".default-layout__aside .slip-limits__value";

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

    // --- sho-001.com / sho-005.com Vue layout ---
    public const string Sho001GameFrame = "iframe.mini-game-frame__iframe";
    public const string Sho001GameShell = ".mini-game-frame";
    public const string Sho001GameWrap = ".mini-game-frame__wrapper";
    public const string Sho001GameMask = ".mini-game-frame__mask";
    public const string Sho001HideOnCrop =
        ".app-header, header.app-header, .left-sidebar, .mini-game-tabs, .route-refresh-bar, .app-header__notice";
    public const string Sho001RoundInfo = ".mini-round-info";
    public const string Sho001BetButton = "button.mini-betting-button";
    public const string Sho001BetAmountInput = ".default-layout__aside input.slip-summary__input, input.slip-summary__input";
    public const string Sho001BetSubmit = ".default-layout__aside button.slip-actions__bet, button.slip-actions__bet";
    public const string Sho001Odds = ".mini-betting-button__dividend";
    public const int Sho001DesignWidth = 1024;
    public const int Sho001DesignHeight = 558;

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

    public static bool DomainLooksLikeSho001(string? domainOrUrl) =>
        !string.IsNullOrWhiteSpace(domainOrUrl)
        && domainOrUrl.Contains("sho-001", StringComparison.OrdinalIgnoreCase);

    public static bool DomainLooksLikeSho005(string? domainOrUrl) =>
        !string.IsNullOrWhiteSpace(domainOrUrl)
        && domainOrUrl.Contains("sho-005", StringComparison.OrdinalIgnoreCase);

    /// <summary>sho-001 and sho-005 share the Vue mini-game layout.</summary>
    public static bool DomainLooksLikeVueSho(string? domainOrUrl) =>
        DomainLooksLikeSho001(domainOrUrl) || DomainLooksLikeSho005(domainOrUrl);

    public static bool DomainLooksLikeMn102(string? domainOrUrl) =>
        !string.IsNullOrWhiteSpace(domainOrUrl)
        && domainOrUrl.Contains("mn102", StringComparison.OrdinalIgnoreCase);
}
