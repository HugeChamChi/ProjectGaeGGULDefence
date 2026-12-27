using UnityEngine;
using BackEnd;
using UnityEngine.SceneManagement;
using Cysharp.Threading.Tasks;

public class BackendManager : MonoBehaviour
{
    [VContainer.Inject] private BackendGameData _backendData;

    private void Start()
    {
#if UNITY_EDITOR
        AutoLoginForEditorTesting();
#endif
    }

#if UNITY_EDITOR
    // LobbyScene을 타이틀 로그인 없이 바로 열어서 테스트할 때를 위한 에디터 전용 자동 로그인.
    // LoginSceneManager.EditorLogin()과 동일한 테스트 계정을 사용하며, 타이틀 씬을 정상적으로
    // 거쳐올 때는 활성 씬이 LobbyScene이 아니므로 개입하지 않는다.
    private void AutoLoginForEditorTesting()
    {
        if (SceneManager.GetActiveScene().name != SceneNames.Lobby) return;
        if (Backend.IsLogin) return;

        Backend.Initialize();

        // 계정은 LoginSceneManager.EditorLogin과 같은 환경 변수로 받는다. 공개 저장소에 아이디·비밀번호를 두지 않는다.
        string id = System.Environment.GetEnvironmentVariable("GGD_EDITOR_LOGIN_ID");
        string password = System.Environment.GetEnvironmentVariable("GGD_EDITOR_LOGIN_PASSWORD");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrEmpty(password))
        {
            Debug.LogError("[BackendManager] 에디터 테스트 계정은 GGD_EDITOR_LOGIN_ID와 GGD_EDITOR_LOGIN_PASSWORD로 설정해 주세요.");
            return;
        }

        var bro = Backend.BMember.CustomLogin(id, password);

        if (!bro.IsSuccess())
        {
            Debug.LogError("[BackendManager] 에디터 자동 로그인 실패: " + bro);
            return;
        }

        Debug.Log("[BackendManager] 에디터 자동 로그인 성공");

        // 로그인만으로는 Player.PlayerData가 비어있어 스태미나 등 UI가 갱신되지 않는다.
        // 타이틀 씬의 TitlePresenter가 하는 것과 동일하게 데이터 주입 + 초기화까지 진행한다.
        if (_backendData == null) { Debug.LogError("[BackendManager] Missing injected backend data."); return; }
        Player.Inject(_backendData);
        InitializeEditorDataAsync().Forget(e => Debug.LogException(e));
    }

    private async UniTask InitializeEditorDataAsync()
    {
        await Table.InitializeAsync();
        await Player.InitializeAsync();
    }
#endif

    public bool IsLoggedIn()
    {
        return Backend.IsLogin;
    }

    public string GetNickname()
    {
        return Backend.UserNickName;
    }

    public string GetUID()
    {
        return Backend.UID;
    }
}
