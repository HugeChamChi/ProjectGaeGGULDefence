using HSD.UI.Setting;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 인게임 설정의 "로비로 이동" 확인 팝업(Confirm_Popup)을 복제해 공용 확인·보상 팝업 프리팹을 만들고,
/// 로딩 오버레이 프리팹을 만든다. 원본 팝업 디자인이 바뀌면 다시 실행한다.
/// </summary>
public static class AppPopupPrefabBuilder
{
    private const string Source = "Assets/WorkSpace/HSD/Prefab/UI/InGame/InGame_Setting_Popup.prefab";
    private const string Folder = "Assets/WorkSpace/USW/Resources/UI";
    private const string SlotBg = "Assets/Imports/GGD_ArtWork/KHJ_Artwork/LOBBY_UI/NEW/SPR_UI3040_RewardSlotBg.png";
    private const string SlotFrame = "Assets/Imports/GGD_ArtWork/KHJ_Artwork/Battle Outcome/SPR_UI2600_RewardSlotBg.png";
    private const string Stamina = "Assets/Imports/Layer Lab/GUI Pro-FantasyHero/ResourcesData/Sptites/Components/Icon_ItemIcons/256/ItemIcon_Energy_Blue.png";

    [MenuItem("GaeGGUL/UI/공용 팝업 프리팹 다시 만들기")]
    public static void Build()
    {
        if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets/WorkSpace/USW/Resources", "UI");
        var contents = PrefabUtility.LoadPrefabContents(Source);
        try
        {
            var source = contents.GetComponentInChildren<UI_Popup_Confirm>(true);
            BuildConfirm(source);
            BuildReward(source);
        }
        finally { PrefabUtility.UnloadPrefabContents(contents); }
        BuildLoading();
        AssetDatabase.SaveAssets();
        Debug.Log("[AppPopupPrefabBuilder] 공용 팝업 프리팹 생성 완료");
    }

    private static void BuildConfirm(UI_Popup_Confirm source)
    {
        var copy = Object.Instantiate(source.gameObject);
        copy.name = "AppConfirmPopup";
        Label(copy.transform, "Window/Yes_Button/Label", "예");
        Label(copy.transform, "Window/No_Button/Label", "아니요");
        Save(copy, "AppConfirmPopup");
    }

    private static void BuildReward(UI_Popup_Confirm source)
    {
        var copy = Object.Instantiate(source.gameObject);
        copy.name = "AppRewardPopup";
        var old = new SerializedObject(copy.GetComponent<UI_Popup_Confirm>());
        var background = old.FindProperty("btn_BackgroundClose").objectReferenceValue;
        var anim = old.FindProperty("targetAnim").objectReferenceValue;
        var title = old.FindProperty("txt_Title").objectReferenceValue as TMP_Text;
        var yes = old.FindProperty("btn_Yes").objectReferenceValue as Button;
        var description = old.FindProperty("txt_Description").objectReferenceValue as TMP_Text;
        Object.DestroyImmediate(copy.GetComponent<UI_Popup_Confirm>());

        var window = copy.transform.Find("Window");
        Object.DestroyImmediate(window.Find("No_Button").gameObject);
        var textBox = window.Find("TextBox");
        textBox.name = "SlotBox";
        Object.DestroyImmediate(description.gameObject);
        ((RectTransform)yes.transform).anchoredPosition = new Vector2(0, -173);
        Label(window, "Yes_Button/Label", "확인");
        var tag = (RectTransform)window.Find("TitleTag");
        tag.sizeDelta = new Vector2(300, tag.sizeDelta.y);

        var slots = new GameObject("Slots", typeof(RectTransform), typeof(HorizontalLayoutGroup)).GetComponent<RectTransform>();
        slots.SetParent(textBox, false);
        slots.anchorMin = slots.anchorMax = new Vector2(0.5f, 0.5f);
        slots.sizeDelta = new Vector2(720, 190);
        var layout = slots.GetComponent<HorizontalLayoutGroup>();
        layout.childAlignment = TextAnchor.MiddleCenter;
        layout.spacing = 24;
        layout.childControlWidth = layout.childControlHeight = false;
        layout.childForceExpandWidth = layout.childForceExpandHeight = false;

        var slot = Rect("Slot", slots, new Vector2(160, 160));
        var bg = slot.gameObject.AddComponent<Image>();
        bg.sprite = Sprite(SlotBg);
        bg.raycastTarget = false;
        var frame = Rect("Frame", slot, Vector2.zero, stretch: true).gameObject.AddComponent<Image>();
        frame.sprite = Sprite(SlotFrame);
        frame.raycastTarget = false;
        var icon = Rect("Icon", slot, new Vector2(96, 96));
        icon.anchoredPosition = new Vector2(0, 18);
        var iconImage = icon.gameObject.AddComponent<Image>();
        iconImage.preserveAspect = true;
        iconImage.raycastTarget = false;
        var amount = Rect("Amount", slot, new Vector2(150, 50));
        amount.anchorMin = amount.anchorMax = new Vector2(0.5f, 0f);
        amount.anchoredPosition = new Vector2(0, 22);
        var amountText = amount.gameObject.AddComponent<TextMeshProUGUI>();
        amountText.font = title.font;
        amountText.fontSharedMaterial = title.fontSharedMaterial;
        amountText.fontSize = 32;
        amountText.alignment = TextAlignmentOptions.Center;
        amountText.color = title.color;
        amountText.raycastTarget = false;
        slot.gameObject.SetActive(false);

        var reward = copy.AddComponent<UI_Popup_Reward>();
        var so = new SerializedObject(reward);
        so.FindProperty("btn_BackgroundClose").objectReferenceValue = background;
        so.FindProperty("targetAnim").objectReferenceValue = anim;
        so.FindProperty("txt_Title").objectReferenceValue = title;
        so.FindProperty("btn_Confirm").objectReferenceValue = yes;
        so.FindProperty("slotRoot").objectReferenceValue = slots;
        so.FindProperty("slotTemplate").objectReferenceValue = slot;
        so.FindProperty("staminaIcon").objectReferenceValue = Sprite(Stamina);
        so.ApplyModifiedPropertiesWithoutUndo();
        title.text = "보상 획득";
        Save(copy, "AppRewardPopup");
    }

    private static void BuildLoading()
    {
        var root = new GameObject("AppLoadingOverlay", typeof(RectTransform), typeof(CanvasGroup), typeof(Image));
        var rect = (RectTransform)root.transform;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.sizeDelta = Vector2.zero;
        root.GetComponent<Image>().color = new Color(0, 0, 0, 0.6f);
        var spinner = Rect("Spinner", rect, new Vector2(200, 200));
        var knob = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/Knob.psd");
        const int count = 12;
        var dots = new Image[count];
        for (int i = 0; i < count; i++)
        {
            float angle = Mathf.PI / 2 - i * Mathf.PI * 2 / count; // 12시부터 시계 방향
            var dot = Rect("Dot" + i, spinner, new Vector2(30, 30));
            dot.anchoredPosition = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * 80f;
            dots[i] = dot.gameObject.AddComponent<Image>();
            dots[i].sprite = knob;
            dots[i].raycastTarget = false;
        }
        var overlay = root.AddComponent<UI_LoadingOverlay>();
        var so = new SerializedObject(overlay);
        so.FindProperty("group").objectReferenceValue = root.GetComponent<CanvasGroup>();
        var list = so.FindProperty("dots");
        list.arraySize = count;
        for (int i = 0; i < count; i++) list.GetArrayElementAtIndex(i).objectReferenceValue = dots[i];
        so.ApplyModifiedPropertiesWithoutUndo();
        root.SetActive(false);
        Save(root, "AppLoadingOverlay");
    }

    private static RectTransform Rect(string name, Transform parent, Vector2 size, bool stretch = false)
    {
        var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
        rect.SetParent(parent, false);
        if (stretch) { rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.sizeDelta = Vector2.zero; }
        else { rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f); rect.sizeDelta = size; }
        return rect;
    }

    private static void Label(Transform root, string path, string text) => root.Find(path).GetComponent<TMP_Text>().text = text;

    private static Sprite Sprite(string path) =>
        AssetDatabase.LoadAssetAtPath<Sprite>(path) ?? throw new System.InvalidOperationException("스프라이트 없음: " + path);

    private static void Save(GameObject go, string name)
    {
        PrefabUtility.SaveAsPrefabAsset(go, $"{Folder}/{name}.prefab", out bool ok);
        Object.DestroyImmediate(go);
        if (!ok) throw new System.InvalidOperationException("프리팹 저장 실패: " + name);
    }
}
