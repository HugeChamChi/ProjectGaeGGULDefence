using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Settings;
using UnityEngine.UI;
using VContainer;

namespace HSD.UI.Setting
{
    /// <summary>
    /// 공통 설정을 담는 Base 클래스
    /// </summary>
    public class UI_SettingPanel_Base : UI_Base, ISettingsView
    {
        [Header("Sound Slots")]
        [SerializeField] private List<UI_SoundSettingSlot> _soundSlots;

        [Header("Toggles & Buttons")]
        [SerializeField] protected Button btn_Language;
        [SerializeField] protected Button btn_PreviousLanguage;
        [SerializeField] protected HSD.UI.Utils.UI_SlidingToggle toggle_DamageFloater;
        [SerializeField] protected HSD.UI.Utils.UI_SlidingToggle toggle_Vibration;

        [Header("Sub Popups")]
        [SerializeField] protected UI_Popup_Confirm confirmPopup;

        protected UI_SettingPresenter _presenter
        {
            get
            {
                if (_presenterValue == null)
                    _presenterValue = new UI_SettingPresenter(this, _settingsAudioManager);

                return _presenterValue;
            }

            set => _presenterValue = value;
        }
        private UI_SettingPresenter _presenterValue;
        private AudioManager _settingsAudioManager;
        private GamePresentationSettings _presentationSettings;
        private GGD.UI.Authoring.AuthoringAssets _authoredAssets;
        private GGD.UI.Authoring.AuthoredUiView _authoredView;
        private SettingsGameBindings _authoredBindings;
        private bool _viewInitialized;
        private Locale _openedLocale;
#if UNITY_EDITOR
        private string _editorComparisonMode;
        /// <summary>Last editor comparison XML interpretation time; zero for baked and legacy views.</summary>
        public double EditorResolveMilliseconds { get; private set; }
        /// <summary>Last editor comparison graph construction or prefab clone/binding time.</summary>
        public double EditorCreateMilliseconds { get; private set; }
        /// <summary>Managed bytes allocated by XML interpretation on the editor's main thread.</summary>
        public long EditorResolveBytes { get; private set; }
        /// <summary>Managed bytes allocated by graph construction or clone/binding on the editor's main thread.</summary>
        public long EditorCreateBytes { get; private set; }
        /// <summary>Selects an editor-only comparison path before the inactive fixture is initialized. Production always uses the baked prefab.</summary>
        public void SetEditorComparisonMode(string mode)
        {
            if (_viewInitialized) throw new System.InvalidOperationException("Configure an inactive fixture before Awake");
            if (mode != "xml" && mode != "prefab" && mode != "legacy") throw new System.ArgumentException("Unknown UI comparison mode");
            _editorComparisonMode = mode;
        }
#endif

        /// <summary>Whether this host uses the installed source-authored screen.</summary>
        public bool UsesAuthoredUi => _authoredAssets != null;
        /// <summary>Current authored graph for targeted integration checks.</summary>
        public GGD.UI.Authoring.AuthoredUiView AuthoredView => _authoredView;
        /// <summary>Actual service adapter for targeted integration checks.</summary>
        public SettingsGameBindings AuthoredBindings => _authoredBindings;

        [VContainer.Inject]
        public void Construct(AudioManager audioManager, GamePresentationSettings settings, SceneChangeManager scenes, VContainer.IObjectResolver resolver = null)
        {
            _settingsAudioManager = audioManager;
            _presentationSettings = settings;
            BattleResultPresenter battle = null;
            resolver?.TryResolve(out battle); // 로비에는 없다.
            _presenter.Configure(audioManager, settings, scenes, battle);
        }

        protected override void Awake()
        {
            InitializeView();
        }

        private void InitializeView()
        {
            if (_viewInitialized) return;
            _viewInitialized = true;
            base.Awake();
            _authoredAssets = Resources.Load<GGD.UI.Authoring.AuthoringAssets>("UiAuthoring/Settings");
            if (_authoredAssets != null && _authoredAssets.NativeSourceInstalled) _authoredAssets = null;
#if UNITY_EDITOR
            if (_editorComparisonMode == "legacy") _authoredAssets = null;
#endif
            if (_authoredAssets == null) InitializeBase();
            else
            {
                btn_Close?.onClick.RemoveAllListeners(); btn_BackgroundClose?.onClick.RemoveAllListeners();
                btn_Close = null; btn_BackgroundClose = null;
                foreach (Transform child in transform)
                    if (confirmPopup == null || child != confirmPopup.transform) child.gameObject.SetActive(false);
            }
        }

        public void ShowConfirm(string title, string description, System.Action onYes, System.Action onNo = null)
        {
            if (confirmPopup != null)
            {
                confirmPopup.Show(title, description, onYes, onNo);
            }
            else
            {
                Debug.LogWarning("[UI_SettingPanel] ConfirmPopup reference is missing!");
            }
        }

        private void InitializeBase()
        {
            foreach (var slot in _soundSlots)
            {
                slot.Bind(_presenter.OnVolumeChanged, _presenter.OnMuteChanged);
            }

            if (btn_Language != null) btn_Language.onClick.AddListener(() => _presenter.OnLanguageClicked(1));
            if (btn_PreviousLanguage != null) btn_PreviousLanguage.onClick.AddListener(() => _presenter.OnLanguageClicked(-1));

            // 슬라이딩 토글 초기화
            if (toggle_DamageFloater != null) toggle_DamageFloater.Init(true, _presenter.OnDamageFloaterChanged);
            if (toggle_Vibration != null) toggle_Vibration.Init(true, _presenter.OnVibrationChanged);

            BindCloseButton(btn_Close, btn_BackgroundClose);
        }

        public override async UniTask OpenAsync()
        {
            // Serialized popup roots start inactive. Their first OpenAsync can precede Unity's Awake.
            InitializeView();
            if (UsesAuthoredUi)
            {
                EnsureAuthoredView();
                _authoredBindings.OnOpen();
            }
            _presenter.RefreshUI();
            _openedLocale = LocalizationSettings.SelectedLocale;
            await base.OpenAsync();
        }

        /// <summary>로비에서 언어를 바꾸고 닫으면 로비를 새 언어로 다시 연다. 전투 화면은 다음에 갱신되는 글자부터 바뀐다.</summary>
        public override async UniTask CloseAsync()
        {
            await base.CloseAsync();
            bool changed = _openedLocale != null && _openedLocale != LocalizationSettings.SelectedLocale;
            _openedLocale = null;
            if (changed && InLobby) _presenter.ReloadLobby();
        }

        private bool InLobby => GetComponentInParent<LobbySettingsPopup>(true) != null;

        // 구운 화면은 게시할 때마다 새로 만들어져 키를 직접 붙일 수 없다. 같은 경로에 있는 원본 프리팹 글자의 키를 옮긴다.
        private void LocalizeBaked(Transform baked)
        {
            foreach (var source in GetComponentsInChildren<LocalizedText>(true))
            {
                string path = source.name;
                for (var parent = source.transform.parent; parent != transform && parent != null; parent = parent.parent) path = parent.name + "/" + path;
                var target = baked.Find(path);
                if (target != null) source.CopyTo(target.gameObject);
            }
        }

        private void EnsureAuthoredView()
        {
            if (_authoredView != null) return;
            var bindings = new SettingsGameBindings(_settingsAudioManager, _presentationSettings, _presenter, this, !InLobby);
            try
            {
                GGD.UI.Authoring.AuthoredUiView candidate;
#if UNITY_EDITOR
                long start = System.Diagnostics.Stopwatch.GetTimestamp(), bytes = System.GC.GetAllocatedBytesForCurrentThread();
                if (_editorComparisonMode == "xml")
                {
                    var resolved = _authoredAssets.Resolve("Screens/UI3030.xml");
                    EditorResolveMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000d / System.Diagnostics.Stopwatch.Frequency;
                    EditorResolveBytes = System.GC.GetAllocatedBytesForCurrentThread() - bytes;
                    start = System.Diagnostics.Stopwatch.GetTimestamp(); bytes = System.GC.GetAllocatedBytesForCurrentThread();
                    candidate = GGD.UI.Authoring.AuthoredUiView.Create(resolved, (RectTransform)transform, new GGD.UI.Authoring.AuthoringResources(_authoredAssets), bindings);
                }
                else
#endif
                candidate = GGD.UI.Authoring.AuthoredUiView.FromPrefab(_authoredAssets.BakedScreen, (RectTransform)transform, bindings);
#if UNITY_EDITOR
                EditorCreateMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000d / System.Diagnostics.Stopwatch.Frequency;
                EditorCreateBytes = System.GC.GetAllocatedBytesForCurrentThread() - bytes;
#endif
                LocalizeBaked(candidate.Root.transform.GetChild(0)); // 화면 루트 아래의 첫 오브젝트가 원본 프리팹의 루트다
                _authoredView = candidate; _authoredBindings = bindings;
                var window = candidate.AnimationRoot;
                if (targetAnim != null && window != null) targetAnim.Initialize(window);
                candidate.Root.SetActive(true);
                confirmPopup?.transform.SetAsLastSibling();
            }
            catch { bindings.Dispose(); throw; }
        }

        public void UpdateSoundSlot(AudioGroup group, int volume, bool isMuted)
        {
            if (UsesAuthoredUi) { _authoredView?.Refresh(); return; }
            var slot = _soundSlots.Find(s => s.Group == group);
            if (slot != null)
            {
                slot.SetState(volume, isMuted);
            }
        }

        /// <summary>콜백을 다시 실행하지 않고 저장된 토글 상태를 표시한다.</summary>
        public void UpdatePresentationToggles(bool damageNumbers, bool vibration)
        {
            if (UsesAuthoredUi) { _authoredView?.Refresh(); return; }
            toggle_DamageFloater?.SetState(damageNumbers, true);
            toggle_Vibration?.SetState(vibration, true);
        }

        private void OnDestroy() { _authoredView?.Dispose(); _authoredBindings?.Dispose(); }
    }
}
