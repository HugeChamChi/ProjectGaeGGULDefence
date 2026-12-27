using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>토템 보상: 후보를 뽑고, 고른 토템을 인벤토리나 식량으로 지급하고, 전투를 멈췄다가 다시 시작한다. 띠·상세 화면은 TotemRewardUI가 맡는다.</summary>
public sealed class TotemRewardPresenter
{
    private const int ChoiceCount = 3;

    private readonly ExpManager _exp;
    private readonly GameManager _game;
    private readonly EndlessRunService _runPenalties;
    private readonly TimeScaleService _timeScale;
    private readonly FieldPauseVisuals _fieldPause;
    private readonly CurrencyManager _currency;
    private readonly TotemInventory _inventory;
    private readonly WaveManager _wave;

    private readonly HashSet<int> _chosenTotems = new HashSet<int>();
    private readonly Queue<Action> _pending = new Queue<Action>();
    private TotemRewardUI _view;
    private Action _onChoiceMade;
    private bool _rewardGranted;

    public TotemRewardPresenter(ExpManager exp, GameManager game, EndlessRunService runPenalties, TimeScaleService timeScale,
        FieldPauseVisuals fieldPause, CurrencyManager currency, TotemInventory inventory, WaveManager wave)
    {
        _exp = exp; _game = game; _runPenalties = runPenalties; _timeScale = timeScale;
        _fieldPause = fieldPause; _currency = currency; _inventory = inventory; _wave = wave;
    }

    /// <summary>보상 선택이 진행 중인지.</summary>
    public bool IsOpen { get; private set; }
    /// <summary>전투가 끝나 더 지급할 수 없는지.</summary>
    public bool RunFinished => _game == null || _game.IsFinished;

    public void Bind(TotemRewardUI view)
    {
        _view = view;
        _wave.OnRunStopped += Cancel;
    }

    public void Unbind()
    {
        _wave.OnRunStopped -= Cancel;
        Cancel();
    }

    /// <summary>보상 선택을 연다. 이미 열려 있으면 닫힌 뒤 이어서 연다. 선택이 끝나면 onChoiceMade를 부른다.</summary>
    public void Show(Action onChoiceMade)
    {
        if (!_view.isActiveAndEnabled || RunFinished) return;
        if (IsOpen) { _pending.Enqueue(onChoiceMade); return; }
        if (_view.Settings == null)
        {
            Debug.LogError("[TotemRewardUI] TotemRewardSettings 미연결");
            onChoiceMade?.Invoke();
            return;
        }

        var choices = _view.FixedChoices ?? TotemChoiceRoller.Roll(_view.AuthoredPool, _chosenTotems,
            _runPenalties?.GetChoiceCount(ChoiceCount) ?? ChoiceCount);
        if (choices.Count == 0)
        {
            Debug.LogWarning("[TotemRewardUI] 뽑을 토템이 없음");
            onChoiceMade?.Invoke();
            return;
        }

        IsOpen = true;
        _onChoiceMade = onChoiceMade;
        _rewardGranted = false;
        var token = _view.BeginSelection(choices);
        PauseGame(token);
        _view.LoadChoices();
    }

    /// <summary>화면이 실패했거나 잠시 꺼졌다 켜졌을 때 같은 후보로 이어 간다. 이미 지급했으면 닫기만 한다.</summary>
    public void Retry()
    {
        if (_view.IsBusy || !IsOpen || !_view.isActiveAndEnabled) return;
        if (RunFinished) { Cancel(); return; }
        if (!_view.HasSelection) PauseGame(_view.ResumeSelection());
        if (_rewardGranted) _view.PlayClose();
        else _view.LoadChoices();
    }

    /// <summary>고른 토템을 인벤토리에 넣는다. 가득 차면 식량으로 바꿔 준다.</summary>
    public void Grant(TotemData data)
    {
        _rewardGranted = true;
        _chosenTotems.Add(data.totemId);
        if (_inventory != null && _inventory.TryAdd(data)) return;
        float food = GGD.BackendCharts.RunBalance.Number(GGD.BackendCharts.RunBalance.TotemFullInventoryFood, _view.FallbackFood);
        Debug.Log($"[TotemRewardUI] 토템 인벤토리 가득 참 — 식량 {food} 지급");
        _currency?.AddCurrency(food);
    }

    /// <summary>닫는 연출이 끝났다. 전투를 다시 시작하고 밀린 보상을 이어서 연다.</summary>
    public void Complete()
    {
        IsOpen = false;
        _view.EndSelection();
        ResumeGame();

        var callback = _onChoiceMade;
        _onChoiceMade = null;
        callback?.Invoke();

        if (!IsOpen && _pending.Count > 0) Show(_pending.Dequeue());
    }

    /// <summary>Cancel pending choices without granting rewards, resuming combat, or completing old callbacks.</summary>
    public void Cancel()
    {
        _onChoiceMade = null;
        _pending.Clear();
        IsOpen = false;
        _rewardGranted = false;
        _view.ResetSelection();
        _timeScale?.Release(this);
        _fieldPause?.Exit(this, resumeCombat: false);
    }

    // 새 공격(유닛·드론·보스 패턴)과 타이머는 즉시 멈추고, 이미 날아가던 투사체가 도착할 유예 뒤에 게임을 정지한다.
    private void PauseGame(CancellationToken token)
    {
        bool freezeImmediately = _fieldPause?.MustFreezeImmediately == true;
        _fieldPause?.HoldAttacks(this);
        if (freezeImmediately)
        {
            _timeScale?.Pause(this);
            _fieldPause?.Enter(this);
            return;
        }
        FreezeAfterGraceAsync(token).Forget();
    }

    private async UniTaskVoid FreezeAfterGraceAsync(CancellationToken token)
    {
        float grace = _view.Settings.ProjectileGraceSeconds;
        if (grace > 0f && await UniTask.Delay(TimeSpan.FromSeconds(grace), DelayType.UnscaledDeltaTime, cancellationToken: token)
                .SuppressCancellationThrow()) return;
        _timeScale?.Pause(this);
        _fieldPause?.Enter(this); // 전투는 멈추고 화면(대기 모션·보스 대기·이펙트)은 살아 있게
    }

    private void ResumeGame()
    {
        // 토템 선택은 GameState.Playing을 유지한다. EXP 보류를 다음 선택으로 넘긴 뒤 기존 owner를 닫는다.
        _exp?.FlushPendingLevelUp();
        _timeScale?.Release(this);
        _fieldPause?.Exit(this);
    }
}
