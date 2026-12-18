using UnityEngine;
using UnityEngine.UI;

/// <summary>서버 응답을 기다리는 동안 화면을 덮는 반투명 배경과 버퍼링 스피너. 터치를 모두 막는다.</summary>
public sealed class UI_LoadingOverlay : MonoBehaviour
{
    [SerializeField] private CanvasGroup group;
    [SerializeField] private Image[] dots = new Image[0];
    [SerializeField] private float stepSeconds = 0.08f;
    [Tooltip("짧은 응답에서 깜빡이지 않도록 이 시간이 지난 뒤에 보인다. 터치는 즉시 막는다.")]
    [SerializeField] private float showDelay = 0.15f;

    private float _shownAt;

    public void Show()
    {
        if (gameObject.activeSelf) return;
        _shownAt = Time.unscaledTime;
        group.alpha = 0f;
        group.blocksRaycasts = true;
        gameObject.SetActive(true);
        transform.SetAsLastSibling();
    }

    public void Hide() => gameObject.SetActive(false);

    private void Update()
    {
        float elapsed = Time.unscaledTime - _shownAt;
        group.alpha = Mathf.Clamp01((elapsed - showDelay) / 0.15f);
        if (dots.Length == 0) return;
        // 한 칸씩 도는 꼬리: 머리 점이 가장 진하고 뒤로 갈수록 옅어진다.
        int head = (int)(elapsed / stepSeconds) % dots.Length;
        for (int i = 0; i < dots.Length; i++)
        {
            int behind = (head - i + dots.Length) % dots.Length;
            var color = dots[i].color;
            color.a = Mathf.Lerp(1f, 0.15f, behind / (float)(dots.Length - 1));
            dots[i].color = color;
        }
    }
}
