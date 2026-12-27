using System.Collections.Generic;
using BackEnd;

public class Post
{
    public PostType Type;
    public string Author;
    public long ExpiresAt;
    public bool IsRead;
    public string ValidationError;
    internal bool IsProtectedMail;
    internal long SentAt;
    public CouponReceipt Reward;
    /// <summary>Namespaced receipt identity separate from coupon campaign UUIDs.</summary>
    public string Key => (IsProtectedMail ? "economy-mail:" : "mail:") + Type + ":" + inDate;
    /// <summary>Display/preflight only; the server enforces expiry.</summary>
    public bool IsExpired => ExpiresAt > 0 && System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= ExpiresAt;
    /// <summary>Player-facing reward summary.</summary>
    public string RewardSummary => postReward.Count == 0 ? (string.IsNullOrEmpty(ValidationError) ? L10n.Get("mail_no_reward") : L10n.Get("mail_reward_unknown")) : string.Join(", ", System.Linq.Enumerable.Select(postReward, pair => pair.Key + " +" + pair.Value));
    /// <summary>Player-facing expiry text.</summary>
    public string ExpiryLabel => IsExpired ? L10n.Get("mail_expiry_over") : ExpiresAt > 0 ? L10n.GetFormatted("mail_expiry_until", System.DateTimeOffset.FromUnixTimeSeconds(ExpiresAt).ToLocalTime()) : Type == PostType.Coupon ? L10n.Get("mail_expiry_none") : L10n.Get("mail_expiry_unknown");
    public bool   isCanReceive = false;
    public string title;
    public string content;
    public string inDate;
    public Dictionary<string, int> postReward = new Dictionary<string, int>();

    public override string ToString()
    {
        string result = string.Empty;
        result += $"title : {title}\n";
        result += $"content : {content}\n";
        result += $"inDate : {inDate}\n";

        if (isCanReceive)
        {
            result += "우편 아이템\n";
            foreach (string itemKey in postReward.Keys)
                result += $"| {itemKey} : {postReward[itemKey]}개\n";
        }
        else
        {
            result += "수령 가능한 아이템이 없습니다.";
        }
        return result;
    }
}
