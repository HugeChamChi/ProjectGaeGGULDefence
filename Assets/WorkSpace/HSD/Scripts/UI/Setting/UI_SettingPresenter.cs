using GaeGGUL.Extension;
using VContainer;
using UnityEngine;
using Cysharp.Threading.Tasks;
using System;

namespace HSD.UI.Setting
{
    /// <summary>
    /// 세팅 패널의 비즈니스 로직 Presenter
    /// </summary>
    public class UI_SettingPresenter
    {
        private AudioManager _audioManager;
        private GamePresentationSettings _settings;
        private SceneChangeManager _scenes;
        private BattleResultPresenter _battle;
        private bool _navigationStarted;

        private readonly ISettingsView _view;

        public UI_SettingPresenter(ISettingsView view, AudioManager audioManager)
        {
            _view = view;
            _audioManager = audioManager;
        }

        /// <summary>Awake에서 바인딩한 Presenter에 DI로 받은 서비스를 연결한다. battle은 전투 씬에만 있다.</summary>
        public void Configure(AudioManager audioManager, GamePresentationSettings settings, SceneChangeManager scenes, BattleResultPresenter battle)
        {
            _audioManager = audioManager;
            _settings = settings;
            _scenes = scenes;
            _battle = battle;
        }

        public void RefreshUI()
        {
            // AudioManager에서 현재 값 가져오기
            foreach (AudioGroup group in System.Enum.GetValues(typeof(AudioGroup)))
            {
                if (_audioManager == null) break;
                int vol = _audioManager.GetVolume(group);
                bool mute = _audioManager.IsMuted(group);
                _view.UpdateSoundSlot(group, vol, mute);
            }
            
            _view.UpdatePresentationToggles(_settings?.ShowDamageNumbers ?? true, _settings?.VibrationEnabled ?? true);
        }

        public void OnVolumeChanged(AudioGroup group, int value)
        {
            _audioManager.SetVolume(group, value);
        }

        public void OnMuteChanged(AudioGroup group, bool isMute)
        {
            _audioManager.SetMute(group, isMute);
        }

        public void OnLanguageClicked(int direction) => DeviceSettingsService.StepLanguage(direction);

        /// <summary>바꾼 언어의 번역표를 받은 뒤 로비를 다시 연다. 코드가 쓴 글자는 화면을 새로 그려야 바뀐다.</summary>
        public void ReloadLobby() => NavigateAsync("LobbyScene", L10n.InitializeAsync).Forget();

        public void OnDamageFloaterChanged(bool isOn)
        {
            _settings?.SetDamageNumbers(isOn);
            RefreshUI();
        }

        public void OnVibrationChanged(bool isOn)
        {
            _settings?.SetVibration(isOn);
            RefreshUI();
        }

        public void OnRestartClicked()
        {
            // View를 통해 로컬 확인 팝업 호출
            _view.ShowConfirm(L10n.Get("ui_title_notice"), L10n.GetFormatted("settings_restart_confirm", L10n.Get("settings_restart_word").ToColor(Color.yellow)), () =>
            {
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if (scene == "IngameScene" || scene == "HardIngameScene")
                {
                    if (!_navigationStarted && _scenes?.IsTransitioning != true)
                        _battle?.RequestRestart();
                }
                else
                    NavigateAsync(scene).Forget();
            });
        }

        public void OnGoToLobbyClicked()
        {
            // View를 통해 로컬 확인 팝업 호출
            _view.ShowConfirm(L10n.Get("ui_title_notice"), L10n.GetFormatted("settings_lobby_confirm", L10n.Get("ui_title_lobby").ToColor(Color.yellow)), () =>
            {
                if (_battle?.IsNavigationBusy == true)
                    return;
                NavigateAsync("LobbyScene").Forget();
            });
        }

        private async UniTaskVoid NavigateAsync(string scene, Func<UniTask> beforeLoad = null)
        {
            if (_navigationStarted || _scenes?.IsTransitioning == true) return;
            if (_scenes == null)
            {
                Debug.LogWarning("[UI_SettingPresenter] SceneChangeManager 미주입 — 씬 이동 불가");
                return;
            }
            _navigationStarted = true;
            try { await _scenes.TransitionToSceneAsync(scene, beforeLoad); }
            catch (Exception error) { Debug.LogWarning("설정 창 씬 이동 실패: " + error.Message); }
            finally { _navigationStarted = false; }
        }
    }
}
