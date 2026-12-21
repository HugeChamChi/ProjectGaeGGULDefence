using HSD.UI.Setting;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 인게임 설정의 "로비로 이동" 확인 팝업(Confirm_Popup)을 복제해 공용 확인 팝업 프리팹을 만들고,
/// 보상 획득 띠 팝업과 로딩 오버레이 프리팹을 만든다. 원본 팝업 디자인이 바뀌면 다시 실행한다.
/// </summary>
public static class AppPopupPrefabBuilder
{
    private const string Source = "Assets/WorkSpace/HSD/Prefab/UI/InGame/InGame_Setting_Popup.prefab";
    private const string Folder = "Assets/WorkSpace/USW/Resources/UI";
    private const string SlotSprite_ = "Assets/WorkSpace/USW/Art/UI/SPR_RewardSlot.png";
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
        var confirm = new SerializedObject(copy.GetComponent<UI_Popup_Confirm>());
        confirm.FindProperty("_yesKey").stringValue = "ui_btn_yes";
        confirm.ApplyModifiedPropertiesWithoutUndo();
        Label(copy.transform, "Window/Yes_Button/Label", "예");
        // 긴 문구는 제목은 줄이고 설명은 줄을 바꾼다
        var title = copy.transform.Find("Window/Title").GetComponent<TMP_Text>();
        title.rectTransform.sizeDelta = new Vector2(700, 96);
        title.enableAutoSizing = true; title.fontSizeMin = 40; title.fontSizeMax = 60;
        var description = copy.transform.Find("Window/TextBox/Description").GetComponent<TMP_Text>();
        description.textWrappingMode = TextWrappingModes.Normal;
        description.enableAutoSizing = true; description.fontSizeMin = 28; description.fontSizeMax = 40;
        HSD.Editor.LocalizationCsv.Attach(copy.transform.Find("Window/No_Button/Label").GetComponent<TMP_Text>(), "ui_btn_no");
        Save(copy, "AppConfirmPopup");
    }

    // 가로로 긴 띠 + 둥근 사각형 슬롯(테두리·노랑→주황 배경·아래 흰 칸에 흰 글씨 수량). 글꼴은 확인 팝업 제목과 같다.
    private static void BuildReward(UI_Popup_Confirm source)
    {
        var font = (new SerializedObject(source).FindProperty("txt_Title").objectReferenceValue as TMP_Text);
        var root = new GameObject("AppRewardPopup", typeof(RectTransform));
        var rootRect = (RectTransform)root.transform;
        rootRect.anchorMin = Vector2.zero;
        rootRect.anchorMax = Vector2.one;
        rootRect.sizeDelta = Vector2.zero;

        var dimRect = Rect("Dim", rootRect, Vector2.zero, stretch: true);
        dimRect.gameObject.AddComponent<Image>().color = new Color(0, 0, 0, 0.7f);
        var dim = dimRect.gameObject.AddComponent<CanvasGroup>();
        var close = dimRect.gameObject.AddComponent<Button>();
        close.transition = Selectable.Transition.None;

        var band = Rect("Band", rootRect, Vector2.zero);
        band.anchorMin = new Vector2(0, 0.5f);
        band.anchorMax = new Vector2(1, 0.5f);
        band.sizeDelta = new Vector2(0, 380);
        band.anchoredPosition = new Vector2(0, 40);
        var bandImage = band.gameObject.AddComponent<Image>();
        bandImage.color = new Color(0.09f, 0.07f, 0.16f, 0.95f);
        bandImage.raycastTarget = false;
        foreach (float edge in new[] { 0f, 1f })
        {
            var line = Rect(edge == 0 ? "LineBottom" : "LineTop", band, Vector2.zero);
            line.anchorMin = new Vector2(0, edge);
            line.anchorMax = new Vector2(1, edge);
            line.sizeDelta = new Vector2(0, 8);
            var lineImage = line.gameObject.AddComponent<Image>();
            lineImage.color = new Color(1f, 0.78f, 0.25f);
            lineImage.raycastTarget = false;
        }

        var title = Text("Title", band, font, "보상 획득", 72, Color.white);
        title.rectTransform.anchorMin = title.rectTransform.anchorMax = new Vector2(0.5f, 1f);
        title.rectTransform.sizeDelta = new Vector2(800, 100);
        title.rectTransform.anchoredPosition = new Vector2(0, -62);

        var slots = Rect("Slots", band, new Vector2(1040, 220));
        slots.anchoredPosition = new Vector2(0, -50);
        var layout = slots.gameObject.AddComponent<HorizontalLayoutGroup>();
        layout.childAlignment = TextAnchor.MiddleCenter;
        layout.spacing = 26;
        layout.childControlWidth = layout.childControlHeight = false;
        layout.childForceExpandWidth = layout.childForceExpandHeight = false;

        var slot = Rect("Slot", slots, new Vector2(170, 190));
        var slotImage = slot.gameObject.AddComponent<Image>();
        slotImage.sprite = SlotSprite();
        slotImage.raycastTarget = false;
        var icon = Rect("Icon", slot, new Vector2(110, 110));
        icon.anchoredPosition = new Vector2(0, 24);
        var iconImage = icon.gameObject.AddComponent<Image>();
        iconImage.preserveAspect = true;
        iconImage.raycastTarget = false;
        // 흰 칸은 슬롯 아래 26% (SPR_RewardSlot.png).
        var amount = Text("Amount", slot, font, "0", 36, Color.white); // 제목과 같은 검은 외곽선 재질
        amount.rectTransform.anchorMin = amount.rectTransform.anchorMax = new Vector2(0.5f, 0f);
        amount.rectTransform.sizeDelta = new Vector2(150, 46);
        amount.rectTransform.anchoredPosition = new Vector2(0, 26);
        slot.gameObject.SetActive(false);

        var hint = Text("Hint", rootRect, font, "", 36, new Color(1, 1, 1, 0.85f));
        HSD.Editor.LocalizationCsv.Attach(hint, "ui_touch_to_close");
        hint.rectTransform.sizeDelta = new Vector2(900, 60);
        hint.rectTransform.anchoredPosition = new Vector2(0, -220);

        var reward = root.AddComponent<UI_Popup_Reward>();
        var so = new SerializedObject(reward);
        so.FindProperty("btn_BackgroundClose").objectReferenceValue = close;
        so.FindProperty("dim").objectReferenceValue = dim;
        so.FindProperty("band").objectReferenceValue = band;
        so.FindProperty("txt_Title").objectReferenceValue = title;
        so.FindProperty("slotRoot").objectReferenceValue = slots;
        so.FindProperty("slotTemplate").objectReferenceValue = slot;
        so.FindProperty("txt_Hint").objectReferenceValue = hint;
        so.FindProperty("staminaIcon").objectReferenceValue = Sprite(Stamina);
        so.ApplyModifiedPropertiesWithoutUndo();
        root.SetActive(false);
        Save(root, "AppRewardPopup");
    }

    private static TextMeshProUGUI Text(string name, Transform parent, TMP_Text style, string text, float size, Color color)
    {
        var label = Rect(name, parent, new Vector2(400, 80)).gameObject.AddComponent<TextMeshProUGUI>();
        label.font = style.font;
        label.fontSharedMaterial = style.fontSharedMaterial;
        label.fontSize = size;
        label.alignment = TextAlignmentOptions.Center;
        label.color = color;
        label.raycastTarget = false;
        label.text = text;
        return label;
    }

    private static Sprite SlotSprite()
    {
        var importer = (TextureImporter)AssetImporter.GetAtPath(SlotSprite_);
        if (importer.textureType != TextureImporterType.Sprite || importer.spriteImportMode != SpriteImportMode.Single)
        {
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.mipmapEnabled = false;
            importer.alphaIsTransparency = true;
            importer.SaveAndReimport();
        }
        return Sprite(SlotSprite_);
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
