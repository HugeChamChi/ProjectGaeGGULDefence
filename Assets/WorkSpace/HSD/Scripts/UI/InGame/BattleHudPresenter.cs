using System;
using VContainer;
using VContainer.Unity;

/// <summary>전투 HUD에 보여 줄 값을 정하고 소환·시작 버튼을 게임에 전달한다. 그리기는 UIManager와 ExpBarUI가 맡는다.</summary>
public sealed class BattleHudPresenter : IPostStartable, IDisposable
{
    private readonly UIManager _view;
    private readonly ExpBarUI _expBar;
    private readonly UnitSpawner _spawner;
    private readonly GameManager _game;
    private readonly TimerController _timer;
    private readonly CurrencyManager _currency;
    private readonly ExpManager _exp;
    private readonly IObjectResolver _resolver;

    public BattleHudPresenter(UIManager view, ExpBarUI expBar, UnitSpawner spawner, GameManager game, TimerController timer,
        CurrencyManager currency, ExpManager exp, IObjectResolver resolver)
    {
        _view = view; _expBar = expBar; _spawner = spawner; _game = game; _timer = timer;
        _currency = currency; _exp = exp; _resolver = resolver;
    }

    /// <summary>화면의 Start가 끝난 뒤 첫 값을 넣고 변경을 받는다.</summary>
    public void PostStart()
    {
        // DroneManager → BossManager → UIManager 순환을 피하도록 컨테이너가 만들어진 뒤에 찾는다.
        if (_resolver.TryResolve(out DroneManager drones) && drones != null) _view.AttachHackingHud(drones.Hacking);

        _view.SummonPressed += _spawner.OnSpawnButtonPressed;
        _view.StartPressed += _game.OnStartButtonPressed;
        _timer.OnTimerTick += ShowTime;
        _view.SetCurrency(_currency.Currency, false);
        _currency.OnCurrencyChanged += ShowCurrency;
        _view.SetSpawnCost(_spawner.CurrentCost);
        _spawner.OnCostChanged += _view.SetSpawnCost;
        _exp.OnExpChanged += ShowExp;
        _exp.OnLevelUp += ShowLevelUp;
        _expBar.SetExp(ExpRatio);
    }

    public void Dispose()
    {
        _view.SummonPressed -= _spawner.OnSpawnButtonPressed;
        _view.StartPressed -= _game.OnStartButtonPressed;
        _timer.OnTimerTick -= ShowTime;
        _currency.OnCurrencyChanged -= ShowCurrency;
        _spawner.OnCostChanged -= _view.SetSpawnCost;
        _exp.OnExpChanged -= ShowExp;
        _exp.OnLevelUp -= ShowLevelUp;
    }

    private float ExpRatio => _exp.ExpToLevelUp > 0f ? _exp.CurrentExp / _exp.ExpToLevelUp : 0f;

    private void ShowTime(float remaining) => _view.UpdateTimerUI(remaining, false);
    private void ShowCurrency(float amount) => _view.SetCurrency(amount, true);
    private void ShowExp(float _) { _expBar.SetExp(ExpRatio); _expBar.PlayGain(); }
    private void ShowLevelUp() => _expBar.PlayLevelUp(ExpRatio);
}
