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
    public static class AndroidBuildPipeline
    {
        private const string KeystorePasswordEnvVar = "GAEGGUL_KEYSTORE_PASS";
        private const string OutputDirectory = "Builds/Android";
        private static string InternalOutput => "Builds/InternalTest/GaeGGUL-ShopTest." + (_internalBundle ? "aab" : "apk");
        private const string InternalResult = "outputs/internal-release-prep/build-result.json";
        private static bool _internalQueued;
        private static bool _internalBundle;
        internal static bool IsInternalShopBuild { get; private set; }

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

        [MenuItem("GaeGGUL/Build/Android AAB + APK (Signed)")]
        public static void BuildBoth()
        {
            BuildAab();
            BuildApk();
        }

        private static void Build(bool buildAppBundle, string outputPath)
        {
            AndroidReleasePreflight.RequirePublicReleaseReady();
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
                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = stagedPath,
                    target = BuildTarget.Android,
                    targetGroup = BuildTargetGroup.Android,
                    options = BuildOptions.None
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
            }
            finally
            {
                EditorUserBuildSettings.buildAppBundle = previousBundle;
                PlayerSettings.Android.useCustomKeystore = previousCustomKeystore;
            }
        }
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
            bool android = report.summary.platform == BuildTarget.Android;
            foreach (string guid in AssetDatabase.FindAssets("t:ScriptableObject", new[] { "Assets/TheBackend/Resources" }))
            {
                var settings = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(guid));
                if (settings == null) continue;
                using var serialized = new SerializedObject(settings);
                var field = serialized.GetIterator();
                while (field.Next(true))
                    if (field.name == "functionAuthKey" && field.propertyType == SerializedPropertyType.String
                        && !string.IsNullOrWhiteSpace(field.stringValue))
                        throw new BuildFailedException("Clear the BACKND Function Auth Key before building a player.");
            }

            if (android && !AndroidBuildPipeline.IsInternalShopBuild && (report.summary.options & BuildOptions.Development) == 0)
                RequirePublicReleaseReady();
        }
    }
}
