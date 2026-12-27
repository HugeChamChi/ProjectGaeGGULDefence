using System.Collections.Generic;

/// <summary>획득 선택지 보관함에 넣을 목록과 족장을 고르고, 열려 있는 동안 전투를 멈춘다. 창과 연출은 SelectionInventoryUI가 맡는다.</summary>
public sealed class SelectionInventoryPresenter
{
    private readonly LevelUpManager _levelUp;
    private readonly TimerController _timer;
    private readonly TimeScaleService _timeScale;
    private readonly ChieftainSelection _chieftain;
    private bool _paused;

    public SelectionInventoryPresenter(LevelUpManager levelUp, TimerController timer, TimeScaleService timeScale, ChieftainSelection chieftain)
    {
        _levelUp = levelUp; _timer = timer; _timeScale = timeScale; _chieftain = chieftain;
    }

    /// <summary>시간 금고가 열린 동안에는 열 수 없다.</summary>
    public bool CanOpen => !_timer.TimeVaultActive;
    /// <summary>이번 판의 족장.</summary>
    public ChieftainData SelectedChief => _chieftain != null ? _chieftain.SelectedChieftain : null;

    /// <summary>이번 판에 획득한 선택지를 획득 순서대로 모은다.</summary>
    public IReadOnlyList<SelectionInventoryItem> CollectAcquired()
    {
        var items = new List<SelectionInventoryItem>();
        var cards = new Dictionary<int, LevelUpData>();
        foreach (var card in _levelUp.LevelUpPool) if (card != null) cards[card.chooseId] = card;
        foreach (int id in _levelUp.ChosenIds)
            if (cards.TryGetValue(id, out var card))
                items.Add(new SelectionInventoryItem(card, _levelUp.GetChoiceDescriptionSnapshot(card)));
        return items;
    }

    public void PauseGame()
    {
        if (_paused) return;
        _timeScale.Pause(this);
        _paused = true;
    }

    public void ResumeGame()
    {
        if (!_paused) return;
        _paused = false;
        _timeScale.Release(this);
    }
}
