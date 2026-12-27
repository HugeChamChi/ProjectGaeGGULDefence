using System.Collections.Generic;
using System.Linq;

/// <summary>레벨업 선택: 어떤 카드를 낼지, 고른 카드를 어떻게 적용할지, 전투를 언제 멈추고 다시 시작할지 정한다. 카드와 연출은 LevelUpUI가 맡는다.</summary>
public sealed class LevelUpPresenter
{
    private const int ChoiceCount = 3;

    private readonly LevelUpManager _levelUp;
    private readonly GridManager _grid;
    private readonly GameManager _game;
    private readonly TimeScaleService _timeScale;
    private readonly FieldPauseVisuals _fieldPause;
    private LevelUpUI _view;
    private bool _isRerolling;
    private bool _ownsPause;

    public LevelUpPresenter(LevelUpManager levelUp, GridManager grid, GameManager game, TimeScaleService timeScale, FieldPauseVisuals fieldPause)
    {
        _levelUp = levelUp; _grid = grid; _game = game; _timeScale = timeScale; _fieldPause = fieldPause;
    }

    public void Bind(LevelUpUI view) => _view = view;

    /// <summary>새 카드를 뽑아 선택 화면을 연다.</summary>
    public void Show()
    {
        if (_game?.IsFinished == true) return;
        _view.BeginOpening();

        var choices = PickChoices();
        if (choices.Count == 0)
        {
            // 풀 소진/설정 누락 시 빈 패널에서 게임이 정지하지 않도록 선택 단계를 마친다.
            Finish();
            return;
        }
        var descriptions = new DescriptionSnapshot[choices.Count];
        for (int i = 0; i < descriptions.Length; i++) descriptions[i] = new ChoiceDescriptionAdapter(choices[i], _levelUp).Capture();
        // 튜토리얼은 고정 카드라 추천 배지를 붙이지 않는다.
        var recommended = _view.TutorialSettings == null ? _levelUp.GetRecommendations(choices) : System.Array.Empty<bool>();

        bool fromGauge = !_isRerolling; // 리롤은 게이지 버스트 없이 카드만 다시 등장한다.
        _isRerolling = false;
        _view.ShowCards(choices, descriptions, recommended, fromGauge);

        bool freezeImmediately = _ownsPause || _fieldPause?.MustFreezeImmediately == true;
        _ownsPause = true;
        _fieldPause?.HoldAttacks(this);

        // 게이지 레벨업이면 유예 → 슬로우모션으로 서서히 멈춘 뒤 화면만 살린다(대기 모션·이펙트).
        var time = _view.TimeDirector;
        if (time != null && fromGauge && !freezeImmediately)
            time.SlowDownTime(PauseField);
        else
        {
            if (time != null) time.PauseNow();
            else _timeScale.Pause(this);
            PauseField();
        }

        _view.PlayOpening(fromGauge);
    }

    /// <summary>완전히 멈춘 뒤: 화면(대기 모션·드론·보스 대기·이펙트)은 실제 시간으로 유지.</summary>
    private void PauseField() => _fieldPause?.Enter(this);

    private List<LevelUpData> PickChoices()
    {
        var tutorial = _view.TutorialSettings;
        if (tutorial != null) return new List<LevelUpData>(tutorial.LevelUpChoices);
        var choices = _levelUp.GetRandomChoices(ChoiceCount);
        if (!_view.RequireUnitPreview || choices.Count == 0) return choices;

        var targets = new List<UnitBase>();
        bool HasUnits(LevelUpData data) => LevelUpFeedbackTargets.Resolve(data, _grid, targets) == LevelUpFeedbackDestination.Units;
        if (choices.Any(HasUnits)) return choices;
        var preview = _levelUp.LevelUpPool.FirstOrDefault(c => c != null && c.IsOffered &&
            !_levelUp.ChosenIds.Contains(c.chooseId) && HasUnits(c));
        if (preview != null) choices[0] = preview;
        return choices;
    }

    /// <summary>다시 뽑기 카드인지. 이 카드는 패널을 닫지 않는다.</summary>
    public bool RequestsReroll(LevelUpData data) => _levelUp.RequestsReroll(data);

    /// <summary>고른 카드를 적용하고 닫거나 다시 뽑는다.</summary>
    public void Confirm(LevelUpData data)
    {
        var result = _levelUp.TryApplyChoice(data);
        if (result == SelectionApplyResult.Rejected || result == SelectionApplyResult.Queued) return;

        if (result == SelectionApplyResult.Reroll)
        {
            _isRerolling = true;
            Show();
            return;
        }
        Finish();
    }

    /// <summary>선택 단계를 마치고, 이어지는 레벨업이 없으면 전투를 다시 시작한다.</summary>
    public void Finish()
    {
        _view.CloseCards();

        // 연쇄 레벨업 여부를 먼저 확인 — FlushPendingLevelUp이 새 Show()를 열 수 있음
        _game.OnLevelUpChoiceMade();

        // 새 레벨업 패널이 열리지 않았을 때만 루프 재개
        if (_game.CurrentState == GameManager.GameState.LevelUp) return;
        _view.EndFieldSession();
        _ownsPause = false;
        _fieldPause?.Exit(this);
        if (_view.TimeDirector != null) _view.TimeDirector.SpeedUpTime();
        else _timeScale.Release(this);
    }

    /// <summary>화면이 강제로 꺼졌을 때 잡고 있던 정지를 풀고 선택 상태를 끝낸다.</summary>
    public void ReleasePause()
    {
        if (!_ownsPause) return;
        _ownsPause = false;
        _view.TimeDirector?.CancelAndRelease();
        _timeScale?.Release(this);
        _fieldPause?.Exit(this, _game?.IsFinished != true);
        if (_game != null && _game.CurrentState == GameManager.GameState.LevelUp)
            _game.OnLevelUpChoiceMade();
    }
}
