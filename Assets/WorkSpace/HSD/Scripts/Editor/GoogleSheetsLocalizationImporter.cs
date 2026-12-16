using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace HSD.Editor
{
    public class GoogleSheetsLocalizationImporter : EditorWindow
    {
        private const string PrefKey_SheetId = "GSLI_SheetId";
        private const string PrefKey_CommonGid = "GSLI_CommonGid";
        private const string PrefKey_DataGid = "GSLI_DataGid";

        private string sheetId = "";
        private string commonGid = "";
        private string dataGid = "";

        [MenuItem("Tools/Localization/Google Sheets Importer")]
        public static void ShowWindow()
        {
            GetWindow<GoogleSheetsLocalizationImporter>("Google Sheets Importer");
        }

        private void OnEnable()
        {
            sheetId = EditorPrefs.GetString(PrefKey_SheetId, "");
            commonGid = EditorPrefs.GetString(PrefKey_CommonGid, "");
            dataGid = EditorPrefs.GetString(PrefKey_DataGid, "");
        }

        private void OnDisable()
        {
            EditorPrefs.SetString(PrefKey_SheetId, sheetId);
            EditorPrefs.SetString(PrefKey_CommonGid, commonGid);
            EditorPrefs.SetString(PrefKey_DataGid, dataGid);
        }

        private void OnGUI()
        {
            GUILayout.Label("Google Sheets Settings", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            
            sheetId = EditorGUILayout.TextField("Spreadsheet ID", sheetId);
            commonGid = EditorGUILayout.TextField("Common Table GID", commonGid);
            dataGid = EditorGUILayout.TextField("Data Table GID", dataGid);

            if (EditorGUI.EndChangeCheck())
            {
                EditorPrefs.SetString(PrefKey_SheetId, sheetId);
                EditorPrefs.SetString(PrefKey_CommonGid, commonGid);
                EditorPrefs.SetString(PrefKey_DataGid, dataGid);
            }

            GUILayout.Space(10);

            if (GUILayout.Button("Pull Data", GUILayout.Height(30)))
            {
                PullData();
            }
        }

        private async void PullData()
        {
            if (string.IsNullOrEmpty(sheetId))
            {
                Debug.LogError("[GoogleSheetsImporter] Spreadsheet ID is empty.");
                return;
            }

            try
            {
                EditorUtility.DisplayProgressBar("Google Sheets Importer", "Downloading Common Table...", 0.2f);
                if (!string.IsNullOrEmpty(commonGid))
                {
                    await DownloadAndApplyTable("Common", commonGid);
                }

                EditorUtility.DisplayProgressBar("Google Sheets Importer", "Downloading Data Table...", 0.6f);
                if (!string.IsNullOrEmpty(dataGid))
                {
                    await DownloadAndApplyTable("Data", dataGid);
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
            
            AssetDatabase.SaveAssets();
            Debug.Log("[GoogleSheetsImporter] Done! Saved assets.");
        }

        private async Task DownloadAndApplyTable(string tableName, string gid)
        {
            string url = $"https://docs.google.com/spreadsheets/d/{sheetId}/export?format=csv&gid={gid}";
            
            using (UnityWebRequest www = UnityWebRequest.Get(url))
            {
                var operation = www.SendWebRequest();
                while (!operation.isDone)
                {
                    await Task.Yield();
                }

                if (www.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError($"[GoogleSheetsImporter] Failed to download {tableName} table. Error: {www.error}");
                    return;
                }

                string csvData = www.downloadHandler.text;
                if (string.IsNullOrEmpty(csvData))
                {
                    Debug.LogWarning($"[GoogleSheetsImporter] CSV data for {tableName} is empty.");
                    return;
                }

                LocalizationCsv.Replace(tableName, csvData);
            }
        }
    }
}
