using UnityEngine;

namespace HSD.UI.Setting
{
    /// <summary>
    /// 기기별 프레임 설정. 계정이 아니라 기기 성능에 따르므로 서버가 아닌 PlayerPrefs에 둔다.
    /// 처음 설치하면 60, 이후엔 마지막 선택을 앱 시작 때 다시 적용한다.
    /// </summary>
    public static class FrameRatePreference
    {
        public const string Key = "Settings.FrameRate.v1";
        public const int Default = 60;

        public static int Saved => PlayerPrefs.GetInt(Key, Default);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        public static void ApplySaved()
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = Saved;
        }

        public static void Set(int frameRate)
        {
            Application.targetFrameRate = frameRate;
            PlayerPrefs.SetInt(Key, frameRate);
            PlayerPrefs.Save();
        }
    }
}
