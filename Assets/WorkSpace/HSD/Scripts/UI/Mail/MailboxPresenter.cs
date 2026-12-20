using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>우편 목록을 받아 화면에 넣고 읽음·수령·재시도를 처리한다. 목록 그리기는 UI_MailboxPanel이 맡는다.</summary>
public sealed class MailboxPresenter
{
    private const float RetrySeconds = 30;

    private readonly UI_MailboxPanel _view;
    private CancellationTokenSource _openCts;
    private bool _visible;
    private float _nextRetry;
    private float _nextExpiry;
    private int _openVersion;

    public MailboxPresenter(UI_MailboxPanel view) => _view = view;

    /// <summary>여는 연출이 끝나면 저장된 목록을 먼저 보여 주고 새 목록을 받는다.</summary>
    public async UniTask OpenAsync()
    {
        StopListening();
        _visible = true; int version = ++_openVersion;
        _openCts = CancellationTokenSource.CreateLinkedTokenSource(_view.GetCancellationTokenOnDestroy());
        var token = _openCts.Token;
        Player.Mail.OnChanged += Refresh;
        _nextRetry = Time.unscaledTime + RetrySeconds;
        await _view.PlayOpenAsync(); Refresh();
        await LoadAsync(version, token);
    }

    public void Close() { _visible = false; StopListening(); }

    private async UniTask LoadAsync(int version, CancellationToken token)
    {
        try
        {
            await UniTask.WaitUntil(() => !Player.Mail.IsBusy, cancellationToken: token);
            if (!_visible || version != _openVersion) return;
            await Player.Mail.LoadAllAsync();
            if (_visible && version == _openVersion) Refresh();
        }
        catch (OperationCanceledException) { }
    }

    private void StopListening()
    {
        Player.Mail.OnChanged -= Refresh;
        _openCts?.Cancel(); _openCts?.Dispose(); _openCts = null;
    }

    /// <summary>앱으로 돌아왔을 때 목록을 다시 받는다.</summary>
    public void ReloadOnReturn()
    {
        if (!_visible || _openCts == null || Player.Mail.IsBusy) return;
        _nextRetry = Time.unscaledTime + RetrySeconds;
        LoadAsync(_openVersion, _openCts.Token).Forget();
    }

    /// <summary>열려 있는 동안 1초마다 만료를, 30초마다 실패한 조회·수령을 확인한다.</summary>
    public void Tick()
    {
        if (!_visible) return;
        if (Time.unscaledTime >= _nextExpiry)
        {
            _nextExpiry = Time.unscaledTime + 1;
            _view.RefreshAvailability(Player.Mail.IsBusy);
            UpdateReceiveAll(Player.Mail.GetCurrentPostList());
        }
        if (Time.unscaledTime < _nextRetry || Player.Mail.IsBusy || _openCts == null) return;
        _nextRetry = Time.unscaledTime + RetrySeconds;
        if (Player.Mail.NeedsReload) LoadAsync(_openVersion, _openCts.Token).Forget();
        else if (Player.Mail.IsDirty && Player.Mail.HasRecoverableClaim) Player.Mail.RecoverPendingAsync().Forget();
    }

    private void Refresh()
    {
        if (!_visible) return;
        var posts = Player.Mail.GetCurrentPostList();
        _view.ShowPosts(posts, Player.Mail.Status, Player.Mail.IsBusy);
        UpdateReceiveAll(posts);
    }

    private void UpdateReceiveAll(List<Post> posts) =>
        _view.SetReceiveAllEnabled(!Player.Mail.IsBusy && posts.Exists(post => post.isCanReceive && !post.IsExpired));

    public void MarkRead(Post post) => Player.Mail.MarkRead(post);
    public void Claim(Post post) => ClaimAsync(post).Forget();
    public void ClaimAll() => Player.Mail.ClaimAllAsync().Forget();

    private static async UniTaskVoid ClaimAsync(Post post)
    { Player.Mail.MarkRead(post); await Player.Mail.ClaimAsync(post); }
}
