using System;
using System.Collections.Generic;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using LitJson;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>Account mailbox, serialized claims and durable response recovery.</summary>
public class MailManager : Global.IClearable
{
    private readonly List<Post> _posts = new();
    private CancellationTokenSource _lifetime = new();
    private string _owner;
    private int _generation;
    private bool _busy;
    private MailRewardConfig _config;
    private readonly string PendingPrefix;
    private readonly MailGateway _gateway;
    private readonly HashSet<PostType> _failedTypes = new();
    private static readonly PostType[] MailTypes = { PostType.Admin, PostType.Rank, PostType.Coupon };
    [Serializable]
    private sealed class PendingClaims
    {
        public int Version;
        public List<MailClaimJournal> Claims;
    }
    /// <summary>Only failed list requests require a background reload.</summary>
    public bool NeedsReload => _failedTypes.Count > 0;
    /// <summary>Whether a captured successful response can be retried without submitting a claim again.</summary>
    public bool HasRecoverableClaim
    {
        get
        {
            if (string.IsNullOrEmpty(_owner) || _owner != _gateway.Owner) return false;
            try { return ReadPending(PendingPrefix + _owner).Exists(claim => !string.IsNullOrEmpty(claim.Response)); }
            catch (Exception) { return false; }
        }
    }
    /// <summary>Uses the production gateway unless an isolated backend is supplied.</summary>
    public MailManager(MailGateway gateway = null, string journalPrefix = "Mail.Pending.v1.")
    { _gateway = gateway ?? new MailGateway(); PendingPrefix = journalPrefix; }
    /// <summary>Current operation status shown by the mailbox.</summary>
    public string Status { get; private set; } = "";
    /// <summary>Prevents concurrent list/claim/batch requests.</summary>
    public bool IsBusy => _busy;
    /// <summary>Current owner's unresolved claim identity; empty after confirmed balance saving.</summary>
    public string PendingReceiptId
    {
        get
        {
            if (string.IsNullOrEmpty(_owner) || _owner != _gateway.Owner) return "";
            string key = PendingPrefix + _owner;
            try { return ReadPending(key).Find(claim => true)?.Id ?? ""; }
            catch (Exception) { return ""; }
        }
    }
    /// <summary>Notifies views after state changes.</summary>
    public event Action OnChanged;
    /// <inheritdoc />
    public bool IsDirty { get; set; }
    /// <inheritdoc />
    public async UniTask SaveAsync() { await RecoverPendingAsync(); }
    /// <summary>Recovers captured server responses after player balances have loaded.</summary>
    public async UniTask InitalizeAsync() { EnsureOwner(); await RecoverPendingAsync(); }
    /// <summary>Cancels old waits. Captured responses remain associated with the original account.</summary>
    public void Clear()
    {
        _generation++; _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime = null;
        _owner = null; _posts.Clear(); _failedTypes.Clear(); _busy = false; IsDirty = false; Status = ""; OnChanged?.Invoke();
    }
    private bool EnsureOwner()
    {
        if (!_gateway.Balances.IsReady || string.IsNullOrEmpty(_gateway.Owner)) return false;
        if (_owner != _gateway.Owner)
        {
            Clear(); _owner = _gateway.Owner; _lifetime = new CancellationTokenSource();
            _config = _gateway.RewardConfig;
        }
        return true;
    }
    private bool Current(string owner, int generation) => owner == _gateway.Owner && owner == _owner && generation == _generation;
    private void Publish(string status) { Status = status; OnChanged?.Invoke(); }
    /// <summary>Legacy callback boundary used by mailbox openers.</summary>
    public void GetPostList(PostType type, Action onComplete = null) => LoadCallbackAsync(type, onComplete).Forget();
    private async UniTaskVoid LoadCallbackAsync(PostType type, Action done) { await LoadAsync(type); done?.Invoke(); }
    /// <summary>Updates one source while preserving other sources already in the unified mailbox.</summary>
    public UniTask LoadAsync(PostType type) => LoadTypesAsync(new[] { type });
    /// <summary>Loads all supported sources under one account/request lock.</summary>
    public UniTask LoadAllAsync() => LoadTypesAsync(MailTypes);
    private async UniTask LoadTypesAsync(PostType[] types)
    {
        if (_busy) return;
        if (!EnsureOwner()) { Publish(L10n.Get("mail_need_login")); return; }
        string owner = _owner; int generation = _generation;
        _busy = true; Publish("");
        try
        {
            if (EconomyGateway.Enabled)
            {
                string feedback = "";
                foreach (var type in types)
                {
                    if (type != PostType.Admin && type != PostType.Coupon) continue;
                    string status = await LoadProtectedMailAsync(type, owner, generation);
                    if (!Current(owner, generation)) return;
                    if (status == "ready") continue;
                    if (status is "mail_disabled" or "coupon_disabled")
                    {
                        if (types.Length == 1) feedback = L10n.Get("mail_preparing");
                    }
                    else feedback = L10n.Get("mail_partial_retry");
                }
                Publish(feedback);
                return;
            }
            bool recovered = await RecoverCoreAsync(owner, generation);
            if (!Current(owner, generation)) return;
            foreach (var type in types)
            {
                _failedTypes.Add(type);
                try
                {
                    var completion = new UniTaskCompletionSource<MailResponse>();
                    _gateway.GetList(type, result => completion.TrySetResult(result));
                    var response = await WaitAsync(completion, _lifetime.Token);
                    if (!Current(owner, generation)) return;
                    if (!response.IsSuccess()) continue;
                    var json = response.GetReturnValuetoJSON();
                    if (!json.ContainsKey("postList") || !json["postList"].IsArray) throw new FormatException();
                    var loaded = new List<Post>();
                    foreach (JsonData entry in json["postList"])
                    {
                        var post = MailParser.Parse(entry, type, _config);
                        post.IsRead = Player.LobbyProgress.IsReady && Player.LobbyProgress.Data.ReadMail.Contains(post.Key);
                        if (_gateway.Balances.Data.CouponHistory?.Exists(receipt => receipt.Id == post.Key) == true) continue;
                        if (!loaded.Exists(item => item.Key == post.Key)) loaded.Add(post);
                    }
                    _posts.RemoveAll(post => post.Type == type); _posts.AddRange(loaded); _failedTypes.Remove(type);
                }
                catch (Exception error)
                {
                    if (!Current(owner, generation)) return;
                    Debug.LogWarning("[Mail] List " + error.GetType().Name);
                }
            }
            if (!Current(owner, generation)) return;
            if (NeedsReload) Publish(L10n.Get("mail_partial_retry"));
            else if (recovered && !IsDirty) Publish("");
        }
        catch (OperationCanceledException) { if (Current(owner, generation)) Publish(L10n.Get("mail_waiting_connection")); }
        catch (Exception error) { if (Current(owner, generation)) { Debug.LogWarning("[Mail] " + error.GetType().Name); Publish(L10n.Get("mail_load_failed")); } }
        finally { if (Current(owner, generation)) { _busy = false; OnChanged?.Invoke(); } }
    }

    private async UniTask<string> LoadProtectedMailAsync(PostType type, string owner, int generation)
    {
        _failedTypes.Add(type);
        var result = type == PostType.Admin
            ? await EconomyGateway.LoadAdminMailAsync(_gateway.Balances)
            : await EconomyGateway.LoadCouponMailAsync(_gateway.Balances);
        if (!Current(owner, generation)) return "retry";
        if (result.Status is "mail_disabled" or "coupon_disabled")
        {
            _posts.RemoveAll(post => post.Type == type);
            _failedTypes.Remove(type);
            return result.Status;
        }
        if (result.Status != "ready") return result.Status;

        var loaded = new List<Post>();
        foreach (var entry in result.Posts)
        {
            string id = (string)entry["id"];
            long sentAt = (long?)entry["sentAt"] ?? 0;
            long expiry = (long?)entry["expiresAt"] ?? 0;
            if (string.IsNullOrEmpty(id) || sentAt <= 0 || (type == PostType.Admin && expiry <= sentAt)) continue;
            var post = new Post
            {
                Type = type, inDate = id, title = (string)entry["title"], content = (string)entry["content"],
                SentAt = sentAt, ExpiresAt = expiry, IsProtectedMail = true
            };
            if (entry["rewards"] is JObject rewards)
            {
                AddReward(post, rewards, "gold", L10n.Get("mail_reward_gold"));
                AddReward(post, rewards, "diamond", L10n.Get("mail_reward_diamond"));
                AddReward(post, rewards, "stamina", L10n.Get("currency_stamina"));
                if (rewards["units"] is JArray units)
                    foreach (var unit in units) post.postReward[L10n.GetFormatted("mail_reward_unit", ((string)unit).Substring(5))] = 1;
            }
            post.isCanReceive = post.postReward.Count > 0 && !post.IsExpired;
            if (post.postReward.Count == 0) post.ValidationError = L10n.Get("mail_reward_check");
            post.IsRead = Player.LobbyProgress.IsReady && Player.LobbyProgress.Data.ReadMail.Contains(post.Key);
            loaded.Add(post);
        }
        _posts.RemoveAll(post => post.Type == type);
        _posts.AddRange(loaded);
        if (!result.CleanupPending) _failedTypes.Remove(type);
        return "ready";
    }

    private static void AddReward(Post post, JObject rewards, string key, string label)
    {
        int amount = (int?)rewards[key] ?? 0;
        if (amount > 0) post.postReward[label] = amount;
    }
    /// <summary>Records a detail view as read in account lobby progress.</summary>
    public void MarkRead(Post post)
    {
        if (!EnsureOwner() || post == null || !_posts.Contains(post)) return;
        if (!Player.LobbyProgress.IsReady) return;
        post.IsRead = true;
        if (!Player.LobbyProgress.Data.ReadMail.Contains(post.Key))
        { Player.LobbyProgress.Data.ReadMail.Add(post.Key); Player.LobbyProgress.Changed(); }
        OnChanged?.Invoke();
    }
    /// <summary>Compatibility index boundary with negative-index/type validation.</summary>
    public void ReceivePost(PostType type, int index)
    { var posts = GetCurrentPostList(); if (index >= 0 && index < posts.Count && posts[index].Type == type) ClaimAsync(posts[index]).Forget(); }
    /// <summary>Claims one stable identity and waits for reward persistence.</summary>
    public async UniTask<bool> ClaimAsync(Post post)
    {
        if (_busy || !EnsureOwner() || post == null || !_posts.Contains(post)) return false;
        string owner = _owner; int generation = _generation;
        _busy = true; OnChanged?.Invoke();
        try { return await ClaimCoreAsync(post, owner, generation); }
        catch (Exception error) { if (Current(owner, generation)) { Debug.LogWarning("[Mail] " + error.GetType().Name); Publish(L10n.Get("mail_result_checking")); } return false; }
        finally { if (Current(owner, generation)) { _busy = false; OnChanged?.Invoke(); } }
    }
    private async UniTask<bool> ClaimCoreAsync(Post post, string owner, int generation)
    {
        if (EconomyGateway.Enabled) return await ClaimProtectedMailAsync(post, owner, generation);
        if (!await RecoverCoreAsync(owner, generation) || !Current(owner, generation)) return false;
        if (_gateway.Balances.Data.CouponHistory?.Exists(receipt => receipt.Id == post.Key) == true)
        { _posts.RemoveAll(item => item.Key == post.Key); Publish(L10n.Get("mail_already_claimed")); return true; }
        string key = PendingPrefix + owner;
        if (ReadPending(key).Exists(item => item.Id == post.Key))
        { Publish(L10n.Get("mail_result_support")); return false; }
        if (!post.isCanReceive || post.IsExpired) { Publish(post.IsExpired ? L10n.Get("mail_expired") : post.ValidationError); return false; }
        if (!await _gateway.Balances.TrySaveAsync() || !Current(owner, generation)) { if (Current(owner, generation)) Publish(L10n.Get("mail_save_first")); return false; }
        var data = _gateway.Balances.Data;
        if (post.Reward == null || (long)data.Gold + post.Reward.Gold > int.MaxValue || (long)data.Diamond + post.Reward.Diamond > int.MaxValue || (long)data.Stamina + post.Reward.Stamina > int.MaxValue)
        { Publish(L10n.Get("mail_balance_limit")); return false; }
        var journal = new MailClaimJournal { Id = post.Key, Title = post.title };
        var pending = ReadPending(key);
        pending.Add(journal);
        Persist(key, pending); IsDirty = true; Publish(L10n.Get("mail_claiming"));
        var completion = new UniTaskCompletionSource<MailResponse>();
        _gateway.Claim(post.Type, post.inDate, response =>
        {
            // Capture late success even after a UI timeout/account change, under the original owner.
            var current = ReadPending(key);
            var entry = current.Find(item => item.Id == journal.Id);
            if (entry != null)
            {
                if (response.IsSuccess())
                {
                    entry.Response = response.Json;
                    Persist(key, current);
                }
                // Definitive rejection clears only this mail. Ambiguous results retain evidence.
                else if (response.StatusCode >= 400 && response.StatusCode < 500 && response.StatusCode != 408 && response.StatusCode != 429)
                {
                    current.Remove(entry);
                    Persist(key, current);
                }
            }
            completion.TrySetResult(response);
        });
        var result = await WaitAsync(completion, _lifetime.Token);
        if (!Current(owner, generation)) return false;
        if (!result.IsSuccess()) { _failedTypes.Add(post.Type); Publish(L10n.Get("mail_claim_retry")); return false; }
        return await RecoverCoreAsync(owner, generation) && Current(owner, generation)
            && !ReadPending(key).Exists(item => item.Id == post.Key);
    }

    private async UniTask<bool> ClaimProtectedMailAsync(Post post, string owner, int generation)
    {
        if (!post.IsProtectedMail || (post.Type != PostType.Admin && post.Type != PostType.Coupon)) return false;
        if (!post.isCanReceive || post.IsExpired)
        {
            Publish(post.IsExpired ? L10n.Get("mail_expired") : post.ValidationError);
            return false;
        }
        Publish(L10n.Get("mail_claiming"));
        var result = post.Type == PostType.Admin
            ? await EconomyGateway.ClaimAdminMailAsync(_gateway.Balances, post.inDate)
            : await EconomyGateway.ClaimCouponMailAsync(_gateway.Balances, post.inDate);
        if (!Current(owner, generation)) return false;
        if (result.Status is "committed" or "mail_not_found" or "mail_expired") _posts.Remove(post);
        if (result.CleanupPending || result.Status is "retry" or "catalog_unavailable" or "mail_disabled" or "coupon_disabled")
            _failedTypes.Add(post.Type);
        Publish(result.Status switch
        {
            "committed" => L10n.Get("mail_claimed"),
            "mail_expired" => L10n.Get("mail_expired"),
            "mail_not_found" => L10n.Get("mail_not_found"),
            "invalid_reward" => L10n.Get("mail_bad_reward"),
            "economy_limit" or "inventory_limit" => L10n.Get("mail_inventory_limit"),
            "mail_disabled" or "coupon_disabled" => L10n.Get("mail_preparing"),
            _ => L10n.Get("mail_result_unknown")
        });
        return result.Status == "committed";
    }
    /// <summary>Sequential claims stop on the first failure, preserving individual confirmations.</summary>
    public void ReceiveAllPost(PostType type) => ClaimAllAsync(type).Forget();
    /// <summary>Claims the currently loaded eligible mails of one type, never an unseen mailbox.</summary>
    public UniTask ClaimAllAsync(PostType type) => ClaimBatchAsync(type);
    /// <summary>Claims eligible currently loaded mail from every supported source.</summary>
    public UniTask ClaimAllAsync() => ClaimBatchAsync(null);
    private async UniTask ClaimBatchAsync(PostType? type)
    {
        if (_busy || !EnsureOwner()) return;
        string owner = _owner; int generation = _generation; int count = 0;
        _busy = true; OnChanged?.Invoke();
        try
        {
            foreach (var post in new List<Post>(_posts))
            {
                if ((type.HasValue && post.Type != type.Value) || !post.isCanReceive || post.IsExpired
                    || (!EconomyGateway.Enabled && ReadPending(PendingPrefix + owner).Exists(item => item.Id == post.Key))) continue;
                if (!await ClaimCoreAsync(post, owner, generation)) return;
                count++;
            }
            if (Current(owner, generation)) Publish(count > 0 ? L10n.GetFormatted("mail_claimed_count", count) : L10n.Get("mail_nothing_to_claim"));
        }
        catch (Exception error) { if (Current(owner, generation)) { Debug.LogWarning("[Mail] " + error.GetType().Name); Publish(L10n.GetFormatted("mail_claimed_partial", count)); } }
        finally { if (Current(owner, generation)) { _busy = false; OnChanged?.Invoke(); } }
    }
    /// <summary>Retries captured reward saving without resubmitting an uncertain claim.</summary>
    public async UniTask RecoverPendingAsync()
    {
        if (EconomyGateway.Enabled) return;
        if (_busy || !EnsureOwner()) return;
        string owner = _owner; int generation = _generation; _busy = true; OnChanged?.Invoke();
        try { await RecoverCoreAsync(owner, generation); }
        catch (Exception error) { if (Current(owner, generation)) { Debug.LogWarning("[Mail] " + error.GetType().Name); Publish(L10n.Get("mail_history_support")); } }
        finally { if (Current(owner, generation)) { _busy = false; OnChanged?.Invoke(); } }
    }
    private async UniTask<bool> RecoverCoreAsync(string owner, int generation)
    {
        string key = PendingPrefix + owner;
        if (!Current(owner, generation)) return false;
        var pending = ReadPending(key);
        IsDirty = pending.Count > 0;
        foreach (var journal in pending)
        {
            if (string.IsNullOrEmpty(journal.Response)) continue;
            await RecoverClaimAsync(key, journal, owner, generation);
            if (!Current(owner, generation)) return false;
        }
        if (IsDirty) Publish(L10n.Get("mail_partial_support"));
        return true;
    }

    private async UniTask RecoverClaimAsync(string key, MailClaimJournal journal, string owner, int generation)
    {
        JsonData json;
        try { json = JsonMapper.ToObject(journal.Response); }
        catch (JsonException) { return; }
        if (json == null || !json.IsObject || !json.ContainsKey("postItems")
            || !MailParser.TryRewards(json["postItems"], journal.Id, _config, out var receipt, out _)) return;
        receipt.Title = journal.Title;
        // Existing balance+receipt snapshot is shared with coupons; mail IDs are explicitly namespaced.
        if (!_gateway.Balances.TryApplyCoupon(receipt)) return;
        if (!await _gateway.Balances.TrySaveAsync() || !Current(owner, generation)) return;
        var current = ReadPending(key);
        current.RemoveAll(item => item.Id == journal.Id);
        Persist(key, current); IsDirty = current.Count > 0;
        _posts.RemoveAll(post => post.Key == journal.Id); Publish(L10n.Get("mail_claimed"));
    }
    private static async UniTask<MailResponse> WaitAsync(UniTaskCompletionSource<MailResponse> completion, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(15), DelayType.Realtime);
        return await completion.Task.AttachExternalCancellation(timeout.Token);
    }
    private static List<MailClaimJournal> ReadPending(string key)
    {
        if (!SignedPrefs.HasKey(key)) return new List<MailClaimJournal>();
        string json = SignedPrefs.GetString(key);
        var envelope = JsonUtility.FromJson<PendingClaims>(json);
        var pending = envelope?.Version == 2
            ? envelope.Claims
            : new List<MailClaimJournal> { JsonUtility.FromJson<MailClaimJournal>(json) };
        if (pending == null || pending.Count == 0 || pending.Exists(item => item == null || string.IsNullOrEmpty(item.Id)))
            throw new FormatException("Invalid mail claim journal.");
        return pending;
    }

    private static void Persist(string key, List<MailClaimJournal> pending)
    {
        if (pending.Count == 0) SignedPrefs.DeleteKey(key);
        else SignedPrefs.SetString(key, JsonUtility.ToJson(new PendingClaims { Version = 2, Claims = pending }));
        PlayerPrefs.Save();
    }
    /// <summary>Returns a snapshot so UI sorting cannot change claim identity.</summary>
    public List<Post> GetCurrentPostList()
    {
        var snapshot = new List<Post>(_posts);
        snapshot.Sort((left, right) =>
        {
            int time = right.SentAt.CompareTo(left.SentAt);
            if (time != 0) return time;
            int order = string.CompareOrdinal(right.inDate, left.inDate);
            return order != 0 ? order : left.Type.CompareTo(right.Type);
        });
        return snapshot;
    }
}
