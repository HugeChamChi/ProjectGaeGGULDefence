using UnityEngine;
using UnityEngine.UI;
using TMPro;

/// <summary>로비 상단바(MVP의 V). 계정 값과 저장은 TopPanelPresenter가 맡는다.</summary>
public class TopPanelSystem : MonoBehaviour
{
    [Header("TopPanel UI Elements")]
    [SerializeField] private TextMeshProUGUI _playerNicknameText;
    [SerializeField] private TextMeshProUGUI _playerLevelText;
    [SerializeField] private TextMeshProUGUI _goldText;
    [SerializeField] private TextMeshProUGUI _diamondText;
    [SerializeField] private TextMeshProUGUI _staminaText;
    [SerializeField] private TextMeshProUGUI _staminaTimerText;
    [SerializeField] private Image           _expBar;

    [Header("Player Profile")]
    [SerializeField] private GameObject      _playerProfilePopup;
    [SerializeField] private PlayerProfilePopup _profilePopup;
    [SerializeField] private Button          _playerProfileButton;

    private TopPanelPresenter _presenter;

    private void Awake() => _presenter = new TopPanelPresenter(this);

    private void Start()
    {
        _presenter.Connect();

        if (_playerProfileButton != null)
            _playerProfileButton.onClick.AddListener(_presenter.OpenProfile);
    }

    private void OnDestroy()
    {
        _presenter.Disconnect();

        if (_playerProfileButton != null)
            _playerProfileButton.onClick.RemoveListener(_presenter.OpenProfile);
    }

    public void SetNickname(string nickname)
    {
        if (_playerNicknameText != null) _playerNicknameText.text = nickname;
    }

    public void UpdateTopPanelUI(PlayerData playerData)
    {
        if (_playerNicknameText != null)
            _playerNicknameText.text = playerData == null ? "—" : string.IsNullOrWhiteSpace(playerData.PlayerName) ? L10n.Get("profile_default_player") : playerData.PlayerName;
        if (playerData == null)
        {
            if (_playerLevelText != null) _playerLevelText.text = "—";
            if (_expBar != null) _expBar.fillAmount = 0f;
            if (_goldText != null) _goldText.text = "—";
            if (_diamondText != null) _diamondText.text = "—";
            if (_staminaText != null) _staminaText.text = "—";
            return;
        }

        if (_playerLevelText != null)
            _playerLevelText.text = playerData.PlayerLevel.ToString();

        if (_goldText != null)
            _goldText.text = playerData.Gold.ToString("N0");

        if (_diamondText != null)
            _diamondText.text = playerData.Diamond.ToString("N0");

        if (_staminaText != null)
            _staminaText.text = $"{FormatStaminaAmount(playerData.Stamina)}/{FormatStaminaAmount(playerData.MaxStamina)}";

        if (_expBar != null)
        {
            _expBar.fillAmount = playerData.MaxExp <= 0 ? 1f : Mathf.Clamp01((float)playerData.PlayerExp / playerData.MaxExp);
        }
    }

    public void UpdateStaminaTimer(int remainingSeconds)
    {
        if (_staminaTimerText == null) return;

        if (remainingSeconds <= 0)
        {
            _staminaTimerText.gameObject.SetActive(false);
            return;
        }

        _staminaTimerText.gameObject.SetActive(true);
        int minutes = remainingSeconds / 60;
        int seconds = remainingSeconds % 60;
        _staminaTimerText.text = $"{minutes:D2}:{seconds:D2}";
    }

    private static string FormatStaminaAmount(int amount)
    {
        if (amount >= 1000000000) return (amount / 1000000000d).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "B";
        if (amount >= 1000000) return (amount / 1000000d).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "M";
        return amount.ToString();
    }

    public void ShowProfile(PlayerData data)
    {
        if (_playerProfilePopup == null || _profilePopup == null) return;

        _profilePopup.Init(data);
        _profilePopup.EnableDataBind(true);
        _playerProfilePopup.SetActive(true);
    }
    private void OnApplicationPause(bool paused) => _presenter.SetPaused(paused);

    private void OnApplicationQuit() => _presenter.SaveBeforeQuit();
}
