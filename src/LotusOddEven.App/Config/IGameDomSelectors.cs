namespace LotusOddEven.App.Config;

/// <summary>
/// CSS/DOM selectors for the live game page.
/// </summary>
public interface IGameDomSelectors
{
    string TimerSelector { get; }
    string OpenCardSelector { get; }
    string HiddenCardSelector { get; }
    string ShuffleIndicatorSelector { get; }
    string RoundIdSelector { get; }

    string BetUnderButtonSelector { get; }
    string BetOverButtonSelector { get; }
    string BetRedButtonSelector { get; }
    string BetBlackButtonSelector { get; }
    string ChipAmountInputSelector { get; }
    string BeadPlateCellSelector { get; }
}

public sealed class DefaultGameDomSelectors : IGameDomSelectors
{
    public string TimerSelector { get; set; } = SiteSelectors.Countdown;
    public string OpenCardSelector { get; set; } = SiteSelectors.OpenCardSvg;
    public string HiddenCardSelector { get; set; } = ".hiddencard-col .cardface";
    public string ShuffleIndicatorSelector { get; set; } = ".shuffle, .shoe-reset, [data-shuffle='true']";
    public string RoundIdSelector { get; set; } = SiteSelectors.RoundNumber;

    public string BetUnderButtonSelector { get; set; } = ".btn_zone02 a.float_left.betting";
    public string BetOverButtonSelector { get; set; } = ".btn_zone02 a.float_right.betting";
    public string BetRedButtonSelector { get; set; } = ".btn_zone01 a.float_left.betting";
    public string BetBlackButtonSelector { get; set; } = ".btn_zone01 a.float_right.betting";
    public string ChipAmountInputSelector { get; set; } = SiteSelectors.BetAmountInput;

    public string BeadPlateCellSelector { get; set; } =
        ".road-container .road-h.odd, .road-container .road-h.even, .bead-plate .cell";
}
