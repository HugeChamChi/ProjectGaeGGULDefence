using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using VContainer;

/// <summary>Coupon browser lifecycle and prefab-authored transient feedback.</summary>
public sealed class LobbyWebCouponController : MonoBehaviour
{
    [Inject] private WebCouponService _webCoupons;
    [SerializeField] private GameObject _feedbackPanel;
    [SerializeField] private TMP_Text _feedbackText;
    private float _feedbackUntil;
    private const float FeedbackSeconds = 5;
    private void Awake() => _feedbackPanel.SetActive(false);
    /// <summary>Opens the UID-bound web page without granting rewards.</summary>
    public void Launch()
    {
        if (_webCoupons == null) { ShowFeedback(L10n.Get("webcoupon_account_failed")); return; }
        LaunchAsync().Forget();
    }
    private async UniTaskVoid LaunchAsync()
    {
        string message = await _webCoupons.OpenAsync(this.GetCancellationTokenOnDestroy());
        if (this != null && message != null) ShowFeedback(message);
    }
    private void OnApplicationFocus(bool focused) { if (focused) CheckReturnAsync().Forget(); }
    private void OnApplicationPause(bool paused) { if (!paused) CheckReturnAsync().Forget(); }
    private async UniTaskVoid CheckReturnAsync()
    {
        if (_webCoupons == null) return;
        string message = await _webCoupons.ReturnAsync(this.GetCancellationTokenOnDestroy());
        if (this != null && message != null) ShowFeedback(message);
    }
    private void ShowFeedback(string message)
    { _feedbackText.text = message; _feedbackPanel.SetActive(true); _feedbackUntil = Time.unscaledTime + FeedbackSeconds; }
    private void Update() { if (_feedbackPanel.activeSelf && Time.unscaledTime >= _feedbackUntil) _feedbackPanel.SetActive(false); }
}
