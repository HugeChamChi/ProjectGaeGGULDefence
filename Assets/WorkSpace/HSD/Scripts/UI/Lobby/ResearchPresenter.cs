using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>영구 강화의 진행을 불러오고 강화·추천·택1 변경·저장 재시도·로비 복귀를 처리한다. 트리와 패널은 ResearchScreen이 그린다.</summary>
public sealed class ResearchPresenter
{
    private readonly ResearchScreen _view;
    private readonly ResearchSaveService _saveService;
    private readonly ResearchAccountContext _account;
    private readonly SceneChangeManager _scenes;
    private readonly ResearchTreeData[] _trees;
    private readonly string _saveKeyPrefix;
    private ResearchSaveSession[] _sessions;
    private ResearchProgress[] _progresses;
    private CancellationTokenSource _loading;
    private int _request;
    private int _current;
    private bool _connected;
    private bool _returning;

    public ResearchPresenter(ResearchScreen view, ResearchSaveService saveService, ResearchAccountContext account, SceneChangeManager scenes,
        ResearchTreeData[] trees, string saveKeyPrefix)
    {
        _view = view; _saveService = saveService; _account = account; _scenes = scenes; _trees = trees; _saveKeyPrefix = saveKeyPrefix;
    }

    /// <summary>지금 보이는 구성의 진행 상황. 불러오기 전에는 null이다.</summary>
    public ResearchProgress Progress => _progresses?[_current];
    /// <summary>현재 선택된 노드.</summary>
    public ResearchNodeData Selected { get; private set; }

    public void Connect()
    {
        _connected = true;
        _account.OnAccountChanged += Reload;
        Player.PlayerData.OnSaveStatusChanged += UpdateSaveStatus;
        Player.PlayerData.OnUpdateUI += BalanceChanged;
        Reload();
    }

    public void Disconnect()
    {
        if (!_connected) return;
        _account.OnAccountChanged -= Reload;
        Player.PlayerData.OnSaveStatusChanged -= UpdateSaveStatus;
        Player.PlayerData.OnUpdateUI -= BalanceChanged;
        _loading?.Cancel();
        Release();
    }

    // ── 불러오기·저장 ──────────────────────────────────────────

    private void Reload() => ReloadAsync().Forget();

    private async UniTask ReloadAsync()
    {
        _loading?.Cancel();
        var loading = CancellationTokenSource.CreateLinkedTokenSource(_view.GetCancellationTokenOnDestroy());
        _loading = loading;
        int request = ++_request;
        long generation = _account.Generation;
        string accountKey = _account.AccountKey;
        Release();
        _view.ShowStatus(L10n.Get("research_loading"), false);
        try
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var sessions = new ResearchSaveSession[_trees.Length];
            for (int i = 0; i < _trees.Length; i++)
            {
                if (_trees[i] == null || !keys.Add(_trees[i].TreeKey)) throw new InvalidOperationException("누락/중복 트리입니다.");
                _trees[i] = await _saveService.ResolveTreeAsync(_trees[i], loading.Token);
                if (request != _request || generation != _account.Generation) return;
                sessions[i] = _saveService.GetSession(accountKey, _trees[i], _saveKeyPrefix);
                await sessions[i].LoadAsync(loading.Token);
                if (request != _request || generation != _account.Generation) return;
            }
            loading.Token.ThrowIfCancellationRequested();
            _sessions = sessions;
            _progresses = Array.ConvertAll(sessions, session => session.Progress);
            foreach (var progress in _progresses) progress.OnChanged += ProgressChanged;
            _view.BuildScreen(_progresses);
            ShowTree(0);
            foreach (var session in _sessions) session.OnSaveStateChanged += UpdateSaveStatus;
            UpdateSaveStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request == _request && generation == _account.Generation && _view != null)
            {
                _view.ShowStatus(L10n.Get("research_load_failed"), true);
                Debug.LogWarning("[ResearchScreen] 원본 진행을 보존하고 입력을 대기합니다: " + error.Message);
            }
        }
        finally
        {
            if (_loading == loading) _loading = null;
            loading.Dispose();
        }
    }

    private void Release()
    {
        _view.ClearScreen();
        if (_sessions != null) foreach (var session in _sessions) session.OnSaveStateChanged -= UpdateSaveStatus;
        if (_progresses != null) foreach (var progress in _progresses) progress.OnChanged -= ProgressChanged;
        _sessions = null;
        _progresses = null;
        Selected = null;
        _current = 0;
    }

    /// <summary>다시 시도 버튼. 불러오지 못했으면 다시 불러오고, 아니면 밀린 저장을 보낸다.</summary>
    public void Retry()
    {
        if (_progresses == null) { Reload(); return; }
        RetrySaveAsync().Forget();
        UpdateSaveStatus();
    }

    private async UniTaskVoid RetrySaveAsync()
    {
        foreach (var session in _sessions) await session.FlushAsync(_view.GetCancellationTokenOnDestroy());
        if (_account.AccountKey != ResearchSaveAddress.LocalAccount) await Player.PlayerData.TrySaveAsync();
        UpdateSaveStatus();
    }

    private void UpdateSaveStatus()
    {
        if (_view == null) return;
        bool failed = false;
        if (_sessions != null) foreach (var session in _sessions) failed |= session.SaveError != null;
        var saveStatus = Player.PlayerData.SaveStatusKey == "save_waiting" ? string.Empty : Player.PlayerData.SaveStatus;
        _view.ShowStatus(failed ? L10n.Get("research_save_failed") : saveStatus,
            failed || (Player.PlayerData.IsDirty && !string.IsNullOrEmpty(saveStatus)));
    }

    /// <summary>저장을 확인한 뒤 로비로 돌아간다. 실패하면 원본 화면에서 재시도한다.</summary>
    public void ReturnToLobby() => ReturnToLobbyAsync().Forget();

    private async UniTask ReturnToLobbyAsync()
    {
        if (_returning) return;
        _returning = true;
        try
        {
            if (_sessions != null) foreach (var session in _sessions)
            {
                await session.FlushAsync(_view.GetCancellationTokenOnDestroy());
                if (session.IsDirty || session.SaveError != null) { UpdateSaveStatus(); return; }
            }
            if (_account.AccountKey != ResearchSaveAddress.LocalAccount && !await Player.PlayerData.TrySaveAsync())
            { UpdateSaveStatus(); return; }
            await _scenes.TransitionToSceneAsync(SceneNames.Lobby);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Debug.LogWarning("[ResearchScreen] 로비 복귀 실패: " + error.Message); }
        finally { _returning = false; }
    }

    // ── 강화 ───────────────────────────────────────────────────

    /// <summary>노드를 선택하고 하단 패널에 보여준다.</summary>
    public void Select(ResearchNodeData node)
    {
        Selected = node;
        _view.ShowNode(node);
    }

    /// <summary>노드를 한 단계 올린다 ([강화] 버튼).</summary>
    public void Upgrade(ResearchNodeData node)
    {
        if (Progress == null || node == null) return;
        if (Player.PlayerData.IsReady && Progress.GetState(node) == ResearchNodeState.Available && !Progress.CanAfford(node))
        {
            _view.ShowToast(L10n.Get("research_no_gold"));
            return;
        }
        if (!Progress.CanUpgrade(node)) return;
        if (!Progress.TryUpgrade(node))
        {
            Refresh();
            return;
        }
        _view.PlayUpgraded(Progress.Tree, node, Progress.GetLevel(node), Progress.GetState(node) == ResearchNodeState.Maxed);
    }

    /// <summary>추천 노드로 이동·선택하고 한 단계 올린다.</summary>
    public void UpgradeRecommended()
    {
        var node = Progress?.GetRecommended();
        if (node == null) return;
        Select(node);
        _view.ScrollTo(node, true);
        Upgrade(node);
    }

    /// <summary>택1 갈림길에서 고른 쪽을 되돌리고 이 노드를 고를 수 있게 한다.</summary>
    public void ChangeChoice(ResearchNodeData node)
    {
        if (Progress != null && Progress.ResetChoice(node)) Select(node);
    }

    /// <summary>다음 구성으로 바꾼다 (테스트 버튼).</summary>
    public void NextLayout() => ShowTree((_current + 1) % _trees.Length);

    /// <summary>지금 구성의 강화를 모두 되돌린다 (테스트 버튼).</summary>
    public void ResetAll()
    {
        Progress.ResetAll();
        ShowTree(_current);
    }

    private void ShowTree(int index)
    {
        _current = index;
        _view.ShowTree(index, Progress);
        var start = Progress.GetRecommended() ?? (_trees[index].Nodes.Count > 0 ? _trees[index].Nodes[0] : null);
        Select(start);
        _view.ScrollTo(start);
    }

    private void ProgressChanged(ResearchNodeData node) => Refresh();
    private void BalanceChanged(PlayerData data) => Refresh();

    /// <summary>보유 골드와 노드 상태를 다시 그린다.</summary>
    public void Refresh()
    {
        if (Progress == null) return;
        _view.Refresh(Player.PlayerData.IsReady ? L10n.GetFormatted("research_gold", Player.PlayerData.Data.Gold) : L10n.Get("research_preview"));
    }
}
