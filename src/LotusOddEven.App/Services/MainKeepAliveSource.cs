using LotusOddEven.App.ViewModels;

namespace LotusOddEven.App.Services;

/// <summary>Adapts MainViewModel fields for ActiveKeep (Biking CAppCallbacks).</summary>
public sealed class MainKeepAliveSource : IAppKeepAliveSource
{
    private readonly MainViewModel _vm;

    public MainKeepAliveSource(MainViewModel vm) => _vm = vm;

    public bool IsAutoRunning => _vm.IsBotRunning;
    public bool IsRealMode => !_vm.IsVirtualBetting;
    public long StartMoney => (long)(_vm.GetRealBaseline() ?? 0);
    public long CurrentMoney => (long)(_vm.RealBalance ?? 0);
    public long VirtualStartMoney => _vm.IsVirtualBetting ? (long)(_vm.GetBalanceBaseline() ?? 0) : 0;
    public long VirtualCurrentMoney => _vm.IsVirtualBetting ? (long)(_vm.Balance ?? 0) : 0;
    public string BettingDomain => _vm.SiteDomain ?? "";
    public string BettingUserId => _vm.SiteUserId ?? "";
}
