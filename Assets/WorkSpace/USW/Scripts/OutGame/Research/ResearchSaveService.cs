using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;

/// <summary>계정/트리별 세션을 앱 수명으로 보관한다. A의 저장 완료는 B 세션에 접근하지 않는다.</summary>
public sealed class ResearchSaveService : IDisposable
{
    private readonly IResearchSaveStore _store;
    private readonly ResearchChartService _charts;
    private readonly ResearchAccountContext _account;
    private readonly Dictionary<string, ResearchSaveSession> _sessions = new(StringComparer.Ordinal);
    /// <summary>저장 구현을 생성자 주입한다.</summary>
    public ResearchSaveService(IResearchSaveStore store, ResearchChartService charts = null, ResearchAccountContext account = null)
    {
        _store = store; _charts = charts; _account = account;
        Player.OnAccountCleared += ClearSessions;
    }
    public async Cysharp.Threading.Tasks.UniTask<bool> FlushAllAsync()
    {
        var sessions = new System.Collections.Generic.List<ResearchSaveSession>(_sessions.Values);
        foreach (var session in sessions)
        {
            await session.FlushAsync(System.Threading.CancellationToken.None);
            if (session.IsDirty) return false;
        }
        return true;
    }
    public Cysharp.Threading.Tasks.UniTask<ResearchTreeData> ResolveTreeAsync(ResearchTreeData original, System.Threading.CancellationToken token) =>
        _charts != null ? _charts.ResolveAsync(original, token) : Cysharp.Threading.Tasks.UniTask.FromResult(original);
    /// <summary>로비가 열린 다음 프레임에 차트와 계정 진행을 미리 받는다. 강화 화면은 같은 세션을 쓴다.</summary>
    public async UniTask PreloadAsync(System.Threading.CancellationToken token)
    {
        if (_charts == null || _account == null) return;
        string accountKey = _account.AccountKey;
        var generation = _account.Generation;
        await UniTask.NextFrame(cancellationToken: token);
        if (generation != _account.Generation) return;
        await _charts.PrepareAsync(token);
        foreach (var tree in _charts.Trees)
        {
            if (generation != _account.Generation) return;
            await GetSession(accountKey, tree, null).LoadAsync(token);
        }
    }
    /// <summary>호출 시 고정된 계정으로 진행을 얻는다. dirty 상태는 화면/계정 전환 후에도 유지한다.</summary>
    public ResearchSaveSession GetSession(string accountKey, ResearchTreeData tree, string legacyPrefix)
    {
        if (tree == null) throw new ArgumentNullException(nameof(tree));
        // legacyPrefix is no longer read: the unversioned PlayerPrefs import was removed on 2026-11-11 (TODO G15).
        var address = new ResearchSaveAddress(accountKey, tree.TreeKey);
        if (!_sessions.TryGetValue(address.StorageKey, out var session))
            _sessions.Add(address.StorageKey, session = new ResearchSaveSession(_store, address, tree,
                _store is BackendResearchSaveStore && accountKey != ResearchSaveAddress.LocalAccount ? Player.PlayerData : null));
        else if (session.Progress != null && session.Progress.Tree != tree)
            throw new InvalidOperationException("서로 다른 트리에 같은 TreeKey가 지정되었습니다: " + tree.TreeKey);
        return session;
    }
    /// <summary>루트 컨테이너가 종료될 때 모든 계정의 작업을 취소한다.</summary>
    public void Dispose()
    {
        Player.OnAccountCleared -= ClearSessions;
        ClearSessions();
    }
    private void ClearSessions()
    {
        foreach (var session in _sessions.Values) session.Dispose();
        _sessions.Clear();
    }
}
