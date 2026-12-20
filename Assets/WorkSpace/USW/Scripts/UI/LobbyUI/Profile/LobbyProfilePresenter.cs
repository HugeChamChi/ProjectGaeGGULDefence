using System;
using System.Collections.Generic;
using System.Linq;
using BackEnd;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>Account profile, record, cosmetic selection and nickname flow for the lobby popup. LobbyProfilePopup only draws it.</summary>
public sealed class LobbyProfilePresenter : IDisposable
{
    private readonly LobbyProfilePopup _view;
    private readonly ProfilePopupConfig _config;
    private readonly ProfileNicknameService _names;
    private readonly PlayerDataController _data;
    private readonly RoundRecordManager _records;
    private string _owner;
    private bool _frames;
    private int _iconId;
    private int _frameId;
    private bool _changing;
    private bool _applying;

    /// <summary>Subscribes to the existing account and record entry points.</summary>
    public LobbyProfilePresenter(LobbyProfilePopup view, ProfilePopupConfig config, ProfileNicknameService names)
    {
        _view = view; _config = config; _names = names; _data = Player.PlayerData; _records = Player.RoundRecords;
        _data.OnUpdateUI += OnData; _records.OnChanged += Refresh;
        Player.Profile.OnChanged += Refresh;
    }

    /// <summary>닉네임 변경이나 외형 저장이 진행 중이면 창을 닫지 못한다.</summary>
    public bool IsBusy => _changing || _applying;

    /// <summary>창을 연 계정을 기억하고 지금 값을 보여 준다.</summary>
    public void Open()
    {
        _owner = Backend.UserInDate;
        Refresh();
    }

    /// <summary>카탈로그와 서버 닉네임을 받아 다시 그린다.</summary>
    public async UniTaskVoid LoadAsync()
    {
        if (!Table.Profile.IsReady) await Table.Profile.InitializeAsync();
        if (!Player.Profile.IsReady) await Player.Profile.InitalizeAsync();
        await _names.RefreshAsync(_view.GetCancellationTokenOnDestroy());
        if (_view != null) Refresh();
    }

    /// <summary>Publishes real account values, keeping unqueried records unknown.</summary>
    public void Refresh()
    {
        _view.Render(_data.IsReady ? _data.Data : null, Backend.UID, _records.GetBest("NORMAL"),
            Artwork(Table.Profile.GetIcon(Player.Profile.Data.CurrentIconId)), Artwork(Table.Profile.GetFrame(Player.Profile.Data.CurrentFrameId)));
        if (_view.IsAppearanceOpen) RefreshCatalog();
    }
    private void OnData(PlayerData data) => Refresh();

    public void CopyName()
    {
        if (!_data.IsReady) return;
        GUIUtility.systemCopyBuffer = _view.ShownNickname; _view.ShowMessage(L10n.Get("profile_name_copied"));
    }
    public void CopyUid()
    {
        if (string.IsNullOrEmpty(Backend.UID)) return;
        GUIUtility.systemCopyBuffer = Backend.UID; _view.ShowMessage(L10n.Get("account_code_copied"));
    }

    // ── 외형 ───────────────────────────────────────────────────

    public void OpenAppearance()
    {
        _iconId = Player.Profile.Data.CurrentIconId; _frameId = Player.Profile.Data.CurrentFrameId;
        _view.ShowAppearance();
        ShowTab(false);
    }
    public void ShowIcons() => ShowTab(false);
    public void ShowFrames() => ShowTab(true);
    private void ShowTab(bool frames) { _frames = frames; _view.ResetScroll(); RefreshCatalog(); }

    /// <summary>카탈로그 한 칸을 골랐다. 저장은 적용 버튼이 한다.</summary>
    public void Select(IProfileItem item)
    {
        if (item == null || _applying) return;
        if (!IsOwned(item))
        {
            _view.ShowSelectionName(_frames ? L10n.Get("profile_unowned_frame") : L10n.Get("profile_unowned_icon"));
            _view.ShowAppearanceMessage(L10n.Get("profile_unowned_notice"));
            return;
        }
        if (_frames) _frameId = item.Id; else _iconId = item.Id;
        _view.ShowAppearanceMessage(""); RefreshCatalog();
    }

    private void RefreshCatalog()
    {
        var equipped = Player.Profile.Data;
        int selected = _frames ? _frameId : _iconId;
        // Stable catalog ordering; the view adds empty, unselectable slots after these items.
        var items = Table.Profile.GetItemByType(_frames ? ProfileItemType.Frame : ProfileItemType.Icon).OrderBy(x => x.Id).ToArray();
        _view.RenderCatalog(_frames, items, selected, _frames ? equipped.CurrentFrameId : equipped.CurrentIconId);
        _view.ShowPreview(Artwork(Table.Profile.GetIcon(_iconId)), Artwork(Table.Profile.GetFrame(_frameId)));
        var current = _frames ? (IProfileItem)Table.Profile.GetFrame(selected) : Table.Profile.GetIcon(selected);
        _view.ShowSelectionName(current?.Name ?? "");
        _view.SetApplyEnabled(!_applying && (_iconId != equipped.CurrentIconId || _frameId != equipped.CurrentFrameId || _data.IsDirty));
    }

    public void Apply() => ApplyAsync().Forget();
    private async UniTaskVoid ApplyAsync()
    {
        if (_applying || _owner != Backend.UserInDate) return;
        if (!IsOwned(Table.Profile.GetIcon(_iconId)) || !IsOwned(Table.Profile.GetFrame(_frameId))) return;
        _applying = true;
        try
        {
            if (!Player.Profile.IsReady) await Player.Profile.InitalizeAsync();
            if (_view == null || _owner != Backend.UserInDate) return;
            if (!Player.Profile.TrySelect(_iconId, _frameId)) { _view.ShowAppearanceMessage(L10n.Get("profile_reload")); return; }
            RefreshCatalog();
            bool saved = await Player.Profile.TrySaveAsync(_view.GetCancellationTokenOnDestroy());
            if (_view == null || _owner != Backend.UserInDate) return;
            _view.ShowAppearanceMessage(saved ? L10n.Get("profile_changed") : L10n.Get("profile_change_failed"));
            Refresh();
        }
        catch (OperationCanceledException) { }
        finally { _applying = false; if (_view != null) RefreshCatalog(); }
    }

    /// <summary>Uses account ownership or the authored default grant; never changes a shared SO.</summary>
    public bool IsOwned(IProfileItem item)
    {
        if (item == null) return false;
        var map = item.Type == ProfileItemType.Icon ? Player.Profile.Data.iconStatusMap : Player.Profile.Data.frameStatusMap;
        return item.IsUnlocked || (map.TryGetValue(item.Id.ToString(), out bool owned) && owned);
    }
    /// <summary>Only approved catalog artwork is used; current placeholder policy leaves it blank.</summary>
    public Sprite Artwork(IProfileItem item) =>
        item?.Type == ProfileItemType.Icon && item.Id == 0 && _config.DefaultPortrait != null ? _config.DefaultPortrait :
        _config.ShowCatalogArtwork ? item?.Sprite : null;

    // ── 닉네임 ─────────────────────────────────────────────────

    public void OpenNickname()
    {
        if (!_data.IsReady) { _view.ShowMessage(L10n.Get("nickname_need_account")); return; }
        _view.ShowNicknameEditor(_data.Data.PlayerName ?? "", _names.Guide);
    }
    public void CancelNickname() { if (!_changing) _view.CloseNicknameEditor(); }
    public void ChangeNickname(string nickname) => ChangeNicknameAsync(nickname).Forget();
    private async UniTaskVoid ChangeNicknameAsync(string nickname)
    {
        if (_changing || _owner != Backend.UserInDate) return;
        _changing = true; _view.SetNicknameInputEnabled(false);
        _view.ShowNicknameMessage(L10n.Get("nickname_changing"));
        try
        {
            string result = await _names.ChangeAsync(nickname, _view.GetCancellationTokenOnDestroy());
            if (_view == null || _owner != Backend.UserInDate) return;
            _view.ShowNicknameMessage(result); Refresh();
            if (result == L10n.Get("nickname_changed") || result == L10n.Get("nickname_changed_save_pending"))
            { _view.CloseNicknameEditor(); _view.ShowMessage(result); }
        }
        finally
        {
            _changing = false;
            if (_view != null) _view.SetNicknameInputEnabled(true);
        }
    }

    /// <summary>Unsubscribes when the scene-owned popup is destroyed.</summary>
    public void Dispose() { _data.OnUpdateUI -= OnData; _records.OnChanged -= Refresh; Player.Profile.OnChanged -= Refresh; }
}
