namespace LotusOddEven.App.Config;

/// <summary>
/// CSS selectors for lobby / game automation (sho-005.com 등).
/// F12로 확인한 값만 이 파일에 모아 두고 수정한다.
/// </summary>
public static class SiteSelectors
{
    /// <summary>상단 "로그인" — 모달 오픈</summary>
    public const string OpenLoginModal = "a.login-modal";

    /// <summary>모달 아이디</summary>
    public const string LoginIdInput = "#userid";

    /// <summary>모달 비밀번호</summary>
    public const string LoginPasswordInput = "#passwd";

    /// <summary>모달 안 로그인 제출</summary>
    public const string LoginSubmitButton = "#login-btn";

    /// <summary>
    /// 로그인 완료 마커 (로그아웃 링크).
    /// nth-child는 깨지기 쉬워 텍스트 판별(ContainsTextAsync)과 병행한다.
    /// </summary>
    public const string LoggedInMarker = "ul.user-info01 li:nth-child(6) a";

    /// <summary>로그인 완료 판별용 텍스트</summary>
    public const string LoggedInText = "로그아웃";

    /// <summary>베팅카트 보유금 (로터스홀짝 페이지)</summary>
    public const string BalanceAmount = "#temp_cart strong.mb_point";

    /// <summary>헤더 보유금 폴백</summary>
    public const string BalanceAmountFallback = "span.mb_point";

    /// <summary>
    /// 실제 게임 iframe (lotus.livevd.com/oe). mainFrame document 안에 있음.
    /// display:none으로 다른 영역(베팅 UI)을 제거하지 않는다.
    /// </summary>
    public const string GameCropRoot = "iframe[src*='lotus.livevd.com'], iframe[src*='/oe']";

    /// <summary>바깥 셸 (sco-top #game_iframe) — viewport fixed</summary>
    public const string GameCropShell = "#game_iframe";

    /// <summary>바깥 셸 폴백</summary>
    public const string GameCropShellFallback = "#mini_screen";

    /// <summary>중간 iframe (mainframe_body.html)</summary>
    public const string MainFrameIframe = "iframe[name='mainFrame'], #mini_screen > iframe";

    /// <summary>mainFrame 안 스케일 래퍼</summary>
    public const string GameIframeWrap = ".iframewrap";

    /// <summary>
    /// 크롭 시 숨길 사이트 크롬 (베팅 UI 제외).
    /// display:none — 클릭 대상이 아니므로 OK.
    /// </summary>
    public const string HideOnCrop =
        ".header-arr, #leftmenu, #rightmenu, .footer, .footer.only_pc, .hader_top_arr, .top-up-arrow";

    // --- 인게임 (iframe 내부, 추후 파싱) ---
    public const string MiniGameMenuText = "미니게임";
    public const string LotusOddEvenText = "로투스홀짝";
    public const string LotusOddEvenTextAlt = "로터스홀짝";
    public const string RoundNumber = ".timer-item.round";
    public const string Countdown = ".timer-countdown";
}
