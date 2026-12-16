using UnityEngine;

namespace GaeGGUL.Tutorial
{
    /// <summary>Authored economy, timings and deterministic content for TutorialScene.</summary>
    [CreateAssetMenu(menuName = "GaeGGUL/Tutorial/Ingame Settings")]
    public sealed class IngameTutorialSettings : ScriptableObject
    {
        [Header("Fixed summon order: attack / matching attack / two supporting units")]
        public UnitData[] SpawnUnits;
        public Vector2Int[] SpawnCells;
        [Header("Fixed tutorial rewards")]
        public UnitData MergeUnit;
        public string UpgradeTarget = "Deltan";
        public LevelUpData[] LevelUpChoices;
        /// <summary>
        /// 레벨업에서 고른 카드 뒤에 바로 지급하는 카드(사용자 10-13: 다 쏴 제껴버려 9102·긴급 교신 9105).
        /// ≡ 메뉴 수업의 선택지 보관함이 세 장으로 보이고, 족장 스킬 수업에서 기폭이 함께 터진다.
        /// </summary>
        public LevelUpData[] GrantedChoices;
        public TotemData[] TotemChoices;
        public TotemData RequiredTotem;
        /// <summary>Actual non-rotatable totem used only to illustrate its crossed rotation badge.</summary>
        public TotemData NonRotatableExample;
        public BossPatternData CounterPattern;
        [Header("Totem lessons")]
        /// <summary>Gap between the real rotation badge and its tutorial comparison, in canvas pixels.</summary>
        [Min(0f)] public float TotemBadgeComparisonGap = 16f;
        [Header("Economy")]
        [Min(0)] public float InitialCost = 20f;
        [Min(0)] public float CostIncrease = 20f;
        [Tooltip("Tutorial-only food income until the upgrade introduction finishes.")]
        [Min(0)] public float TrainingFoodPerSecond = 20f;
        [Min(0)] public float UpgradeFoodThreshold = 100f;
        [Header("Presentation")]
        /// <summary>Released pointing hand used between tutorial gestures.</summary>
        public Sprite HandIdleSprite;
        /// <summary>Pressed pointing hand used for taps, holds and drags.</summary>
        public Sprite HandPressedSprite;
        /// <summary>Hand size at the authored canvas reference width.</summary>
        public Vector2 HandSize = new Vector2(160f, 160f);
        /// <summary>Normalized fingertip position in the released artwork.</summary>
        public Vector2 HandIdleTip = new Vector2(0.23f, 0.86f);
        /// <summary>Normalized fingertip position in the pressed artwork.</summary>
        public Vector2 HandPressedTip = new Vector2(0.18f, 0.76f);
        /// <summary>End of the pressed phase for a repeating tap gesture.</summary>
        [Range(0f, 1f)] public float HandTapPressedFraction = 0.5f;
        /// <summary>Quiet pause after closing a term before the choice pointer returns.</summary>
        [Range(1f, 2f)] public float ChoiceReturnPointDelaySeconds = 1.5f;
        /// <summary>How long a notice without a confirm tap stays before the next step.</summary>
        [Min(0)] public float NoticeSeconds = 1.5f;
        /// <summary>Gap between the boss pattern appearing and its explanation.</summary>
        [Min(0)] public float PatternNoticeDelaySeconds = 0.3f;
        /// <summary>Radius and stroke of the filling hold cue in reference canvas pixels.</summary>
        public float HoldCueRadius = 44f;
        /// <summary>Stroke width of the hold cue.</summary>
        public float HoldCueThickness = 8f;
        /// <summary>Hold cue offset from the fingertip in reference canvas pixels.</summary>
        public Vector2 HoldCueOffset = new Vector2(-84f, 64f);
        /// <summary>Visible hold cue color.</summary>
        public Color HoldCueColor = new Color(1f, 0.8f, 0.25f, 1f);
        [Min(0)] public float ObserveCombatSeconds = 5f;
        [Range(.51f, 1f)] public float DeerPreparationHpFloor = .55f;
        [Min(1)] public int PracticeConversionStones = 1;
        [Min(0.1f)] public float ExperienceFillSeconds = 2f;
        [Min(0.1f)] public float RevealSeconds = 0.35f;
        [Min(0.1f)] public float FocusSeconds = 0.65f;
        [Range(5f, 7f)] public float ChiefDelaySeconds = 6f;
        [Min(0.1f)] public float CameraZoomSeconds = 0.6f;
        [Range(0.2f, 1f)] public float CameraZoomRatio = 0.7f;
        [Min(0)] public float CameraHoldSeconds = 0.5f;
        [Min(0.1f)] public float GestureSeconds = 1.6f;
        [Min(0)] public float HoldGestureSeconds = 0.65f;
        [Range(0f, 1f)] public float DimAlpha = 0.65f;
        [Min(0)] public float HighlightPaddingPixels = 0f;
        /// <summary>Rounded soft-edged dim holes. Without it the overlay falls back to hard rectangles.</summary>
        public Material SpotlightMaterial;
        /// <summary>Spotlight corner radius in reference canvas pixels (1080 wide).</summary>
        [Min(0)] public float SpotlightCornerRadius = 28f;
        /// <summary>Distance outside a hole over which the dim fades in, in reference canvas pixels.</summary>
        [Min(0)] public float SpotlightFeather = 28f;
    }
}
