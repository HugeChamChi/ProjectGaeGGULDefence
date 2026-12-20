using UnityEngine;
using UnityEngine.UI;

public class InGame_UI_Controller : MonoBehaviour
{
    [Header("Setting")]
    [SerializeField] private UI_Base ui_Setting;
    [SerializeField] private Button btn_Setting;

    private void Start()
    {
        btn_Setting.onClick.AddListener(() => ui_Setting.Open());
    }

    private void OnDestroy()
    {
        btn_Setting.onClick.RemoveAllListeners();
    }
}
