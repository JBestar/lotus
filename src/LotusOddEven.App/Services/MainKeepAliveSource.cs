using LotusOddEven.App.ViewModels;

namespace LotusOddEven.App.Services;

/// <summary>Adapts MainViewModel fields for ActiveKeep (Biking CAppCallbacks).</summary>
public sealed class MainKeepAliveSource : IAppKeepAliveSource
{
    private readonly MainViewModel _vm;

    public MainKeepAliveSource(MainViewModel vm) => _vm = vm;

    public bool IsAutoRunning => _vm.IsBotRunning;
    public bool IsRealMode => true;
    public long StartMoney => (long)(_vm.GetBalanceBaseline() ?? 0);
    public long CurrentMoney => (long)(_vm.Balance ?? 0);
    public long VirtualStartMoney => 0;
    public long VirtualCurrentMoney => 0;
    public string BettingDomain => _vm.SiteDomain ?? "";
    public string BettingUserId => _vm.SiteUserId ?? "";
}
