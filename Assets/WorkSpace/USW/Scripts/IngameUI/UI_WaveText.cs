using UnityEngine;
using TMPro;
using GaeGGUL.Animation;
using Cysharp.Threading.Tasks;

/// <summary>
/// 현재 웨이브 정보를 텍스트로 표시하는 간단한 UI 컴포넌트입니다.
/// </summary>
public class UI_WaveText : MonoBehaviour
{
    private TMP_Text _text;
    private Anim_InOutBase _anim;
    private int _wave = 1;

    private void Awake()
    {
        _text = GetComponent<TMP_Text>();
        _anim = GetComponent<Anim_InOutBase>();
    }

    private void OnEnable()
    {
        Refresh();
    }

    private void Start()
    {
        Refresh();
    }

    /// <summary>표시할 웨이브 번호. InGameInstaller가 시작할 때와 바뀔 때 넣는다.</summary>
    public void UpdateWaveText(int waveNum)
    {
        _wave = waveNum;
        Refresh();
    }

    private void Refresh()
    {
        if (_text == null) return;

        _text.text = L10n.GetFormatted("battle_wave", _wave);

        if (_anim != null)
        {
            _anim.PlayInOut().Forget();
        }
    }
}
