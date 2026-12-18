using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace GaeGGUL.Build.Editor
{
    public static partial class AndroidBuildPipeline
    {
        private const string KeystorePasswordEnvVar = "GAEGGUL_KEYSTORE_PASS";
        private const string OutputDirectory = "Builds/Android";
        private static string InternalOutput => "Builds/InternalTest/GaeGGUL-ShopTest." + (_internalBundle ? "aab" : "apk");
        private const string InternalResult = "outputs/internal-release-prep/build-result.json";
        private static bool _internalQueued;
        private static bool _internalBundle;
        internal static bool IsInternalShopBuild { get; private set; }
        // 서버 경제 LIVE 테스트 빌드: 출시 차단(RequirePublicReleaseReady)을 이 빌드에서만 건너뛴다.
        internal static bool IsServerEconomyBuild { get; private set; }
        private static readonly string[] ServerEconomyDefines = { "GGD_SERVER_IAP", "GGD_SERVER_ECONOMY" };

        private static string SigningPassword() => Environment.GetEnvironmentVariable(KeystorePasswordEnvVar)
            ?? Environment.GetEnvironmentVariable(KeystorePasswordEnvVar, EnvironmentVariableTarget.User);

        [MenuItem("GaeGGUL/Build/Android AAB (Internal Test)")]
        public static void BuildInternalAab() => QueueInternalAab();

        [MenuItem("GaeGGUL/Build/Android APK (Internal Test)")]
        public static void BuildInternalApk() => QueueInternalBuild(false);

        public static string QueueInternalAab() => QueueInternalBuild(true);

        public static string QueueInternalBuild(bool appBundle, string signingPassword = null)
        {
            if (_internalQueued || EditorApplication.isPlaying || EditorApplication.isCompiling || BuildPipeline.isBuildingPlayer)
                throw new InvalidOperationException("Stop Play and wait for compilation/build to finish.");
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
                throw new InvalidOperationException("Switch the active build target to Android first.");
            string password = signingPassword ?? SigningPassword();
            if (!string.IsNullOrEmpty(password))
            { PlayerSettings.Android.keystorePass = password; PlayerSettings.Android.keyaliasPass = password; }
            if (string.IsNullOrEmpty(PlayerSettings.Android.keystorePass) || string.IsNullOrEmpty(PlayerSettings.Android.keyaliasPass))
                throw new InvalidOperationException("Configure the upload key password locally or in Publishing Settings.");
            string keystore = PlayerSettings.Android.keystoreName;
            if (keystore.StartsWith("{inproject}:")) keystore = keystore.Substring("{inproject}:".Length).Trim();
            if (!File.Exists(keystore)) throw new FileNotFoundException("Upload keystore missing.", keystore);
            if (string.IsNullOrEmpty(PlayerSettings.Android.keyaliasName)) throw new InvalidOperationException("Configure the upload key alias in Publishing Settings.");
            _internalBundle = appBundle;
            Directory.CreateDirectory(Path.GetDirectoryName(InternalOutput));
            Directory.CreateDirectory(Path.GetDirectoryName(InternalResult));
            _internalQueued = true;
            EditorApplication.update += RunInternalAab;
            return "Queued signed shop test " + (appBundle ? "AAB" : "APK") + ": ShopTestTitle -> ShopTestLobby, non-debuggable, DEV charts.";
        }

        [Serializable]
        private sealed class InternalReport
        {
            public string result, output, environment;
            public ulong bytes;
            public int errors, warnings;
            public bool development;
            public string[] messages;
        }

        private static void RunInternalAab()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            EditorApplication.update -= RunInternalAab;
            _internalQueued = false;
            bool bundle = EditorUserBuildSettings.buildAppBundle, development = EditorUserBuildSettings.development,
                debugging = EditorUserBuildSettings.allowDebugging, customKey = PlayerSettings.Android.useCustomKeystore;
            try
            {
                EditorUserBuildSettings.buildAppBundle = _internalBundle;
                EditorUserBuildSettings.development = false;
                EditorUserBuildSettings.allowDebugging = false;
                PlayerSettings.Android.useCustomKeystore = true;
                PlayerSettings.Android.bundleVersionCode = Math.Max(2, PlayerSettings.Android.bundleVersionCode);
                AssetDatabase.SaveAssets();
                File.WriteAllText(InternalResult, "{\"result\":\"Building\"}");
                IsInternalShopBuild = true;
                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { "Assets/Scenes/ShopTestTitle.unity", "Assets/Scenes/ShopTestLobby.unity" },
                    locationPathName = InternalOutput,
                    target = BuildTarget.Android,
                    targetGroup = BuildTargetGroup.Android,
                    options = BuildOptions.DetailedBuildReport,
                    extraScriptingDefines = new[] { "INTERNAL_TEST_BUILD", "SHOP_TEST_BUILD" }
                });
                var summary = report.summary;
                File.WriteAllText(InternalResult, JsonUtility.ToJson(new InternalReport
                {
                    result = summary.result.ToString(), output = Path.GetFullPath(InternalOutput),
                    environment = "DEV via INTERNAL_TEST_BUILD", bytes = summary.totalSize,
                    errors = (int)summary.totalErrors, warnings = (int)summary.totalWarnings,
                    development = (summary.options & BuildOptions.Development) != 0,
                    messages = report.steps.SelectMany(s => s.messages)
                        .Where(m => m.type == LogType.Error || m.type == LogType.Exception).Select(m => m.content).ToArray()
                }, true));
                if (summary.result == BuildResult.Succeeded)
                    Debug.Log("[AndroidBuildPipeline] Internal build succeeded: " + Path.GetFullPath(InternalOutput));
                else
                    Debug.LogError("[AndroidBuildPipeline] Internal build failed. See " + InternalResult);
            }
            catch (Exception error)
            {
                File.WriteAllText(InternalResult, JsonUtility.ToJson(new InternalReport { result = "Failed", messages = new[] { error.Message } }, true));
                Debug.LogException(error);
            }
            finally
            {
                IsInternalShopBuild = false;
                EditorUserBuildSettings.buildAppBundle = bundle;
                EditorUserBuildSettings.development = development;
                EditorUserBuildSettings.allowDebugging = debugging;
                PlayerSettings.Android.useCustomKeystore = customKey;
                AssetDatabase.SaveAssets();
            }
        }

        [MenuItem("GaeGGUL/Build/Android AAB (Signed)")]
        public static void BuildAab() => Build(buildAppBundle: true, outputPath: $"{OutputDirectory}/GaeGGUL.aab");

        [MenuItem("GaeGGUL/Build/Android APK (Signed)")]
        public static void BuildApk() => Build(buildAppBundle: false, outputPath: $"{OutputDirectory}/GaeGGUL.apk");

        // BootScene 로그인(Google·게스트·중복 로그인) 기기 확인용. Development 빌드라 출시 차단에 걸리지 않고, 업로드 키로 서명해 Google 로그인 SHA-1이 맞는다.
        [MenuItem("GaeGGUL/Build/Android APK (Login Test, Development)")]
        public static void BuildLoginTestApk() => Build(buildAppBundle: false, outputPath: $"{OutputDirectory}/GaeGGUL-LoginTest.apk", development: true);

        // LIVE_ 차트·GgdGooglePurchaseLive·live_ 테이블로 결제→지급을 확인하는 출시 형태 APK. 업로드 키 서명, Play 라이선스 테스터용.
        [MenuItem("GaeGGUL/Build/Android APK (LIVE Server Economy Test)")]
        public static void BuildLiveServerEconomyApk() =>
            Build(buildAppBundle: false, outputPath: $"{OutputDirectory}/GaeGGUL-LiveServerEconomy.apk", defines: ServerEconomyDefines);

        // DEV_ 차트·GgdGooglePurchase·dev_ 테이블로 같은 결제→지급 경로를 확인하는 Development APK. 테스트 광고 단위를 쓴다.
        [MenuItem("GaeGGUL/Build/Android APK (DEV Server Economy Test, Development)")]
        public static void BuildDevServerEconomyApk() =>
            Build(buildAppBundle: false, outputPath: $"{OutputDirectory}/GaeGGUL-DevServerEconomy.apk", development: true, defines: ServerEconomyDefines);

        [MenuItem("GaeGGUL/Build/Android AAB + APK (Signed)")]
        public static void BuildBoth()
        {
            BuildAab();
            BuildApk();
        }

        private static void Build(bool buildAppBundle, string outputPath, bool development = false, string[] defines = null)
        {
            bool serverEconomy = defines == ServerEconomyDefines;
            if (!development && !serverEconomy) AndroidReleasePreflight.RequirePublicReleaseReady();
            // 서버 경제 빌드는 뒤끝펑션을 호출하므로 Function Auth Key가 필요하다. 키는 로컬 설정 에셋에만 넣는다(공개 저장소, skip-worktree).
            if (serverEconomy && string.IsNullOrEmpty(new SerializedObject(AssetDatabase.LoadMainAssetAtPath(BackendSettingsPath))
                    .FindProperty("functionAuthKey")?.stringValue))
            {
                Debug.LogError("[AndroidBuildPipeline] The Backend 설정에 Function Auth Key를 입력해 주세요. 없으면 앱이 서버 경제를 불러오지 못합니다.");
                return;
            }

            string outputDirectory = Path.GetDirectoryName(outputPath);
            string attemptDirectory = Path.Combine(outputDirectory, ".attempt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(attemptDirectory);
            string stagedPath = Path.Combine(attemptDirectory, Path.GetFileName(outputPath));
            if (File.Exists(outputPath))
                File.Move(outputPath, Path.Combine(attemptDirectory, Path.GetFileName(outputPath) + ".previous"));

            string password = SigningPassword();
            if (!string.IsNullOrEmpty(password))
            {
                PlayerSettings.Android.keystorePass = password;
                PlayerSettings.Android.keyaliasPass = password;
            }
            if (string.IsNullOrEmpty(PlayerSettings.Android.keystorePass) || string.IsNullOrEmpty(PlayerSettings.Android.keyaliasPass))
            {
                Debug.LogError($"[AndroidBuildPipeline] 환경변수 '{KeystorePasswordEnvVar}' 또는 Publishing Settings에서 서명 비밀번호를 설정해 주세요.");
                return;
            }

            var scenes = EditorBuildSettings.scenes
                .Where(s => s.enabled)
                .Select(s => s.path)
                .ToArray();

            bool previousBundle = EditorUserBuildSettings.buildAppBundle;
            bool previousCustomKeystore = PlayerSettings.Android.useCustomKeystore;
            try
            {
                EditorUserBuildSettings.buildAppBundle = buildAppBundle;
                PlayerSettings.Android.useCustomKeystore = true;
                IsServerEconomyBuild = serverEconomy;
                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = stagedPath,
                    target = BuildTarget.Android,
                    targetGroup = BuildTargetGroup.Android,
                    options = development ? BuildOptions.Development : BuildOptions.None,
                    extraScriptingDefines = defines
                });

                var summary = report.summary;
                if (summary.result != BuildResult.Succeeded || !File.Exists(stagedPath))
                {
                    Debug.LogError($"[AndroidBuildPipeline] 빌드 실패: {summary.result} (에러 {summary.totalErrors}개, 경고 {summary.totalWarnings}개)");
                    return;
                }

                using var sha = SHA256.Create();
                string hash;
                using (var artifact = File.OpenRead(stagedPath))
                    hash = BitConverter.ToString(sha.ComputeHash(artifact)).Replace("-", "").ToLowerInvariant();
                File.Move(stagedPath, outputPath);
                Debug.Log($"[AndroidBuildPipeline] 빌드 성공: {outputPath}, {PlayerSettings.bundleVersion} ({PlayerSettings.Android.bundleVersionCode}), SHA-256 {hash}");
                OnBuildSucceeded(outputPath);
            }
            finally
            {
                IsServerEconomyBuild = false;
                EditorUserBuildSettings.buildAppBundle = previousBundle;
                PlayerSettings.Android.useCustomKeystore = previousCustomKeystore;
            }
        }

        // 빌드 성공 후 로컬 전용 후처리. 구현은 저장소에 없는 개인 파일(AndroidBuildPipeline.Local.cs)에 두고, 없으면 호출되지 않는다.
        static partial void OnBuildSucceeded(string path);

        private const string BackendSettingsPath = "Assets/TheBackend/Resources/TheBackendSettings.asset";
    }

    internal sealed class AndroidReleasePreflight : IPreprocessBuildWithReport
    {
        public int callbackOrder => -100;

        internal static void RequirePublicReleaseReady()
        {
            throw new BuildFailedException("Android release is blocked pending the server economy cutover. See tools/backnd-mcp/ECONOMY-RELEASE.md.");
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            // Function Auth Key는 앱 호출에 필요해 빌드에 포함한다. 배포·삭제는 콘솔 로그인과 2단계 인증이 추가로 필요하다(ECONOMY-RELEASE.md).
            bool android = report.summary.platform == BuildTarget.Android;
            if (android && !AndroidBuildPipeline.IsInternalShopBuild && !AndroidBuildPipeline.IsServerEconomyBuild
                && (report.summary.options & BuildOptions.Development) == 0)
                RequirePublicReleaseReady();
        }
    }
}
