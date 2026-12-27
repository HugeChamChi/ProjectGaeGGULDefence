using System;
using System.Collections.Generic;
using UnityEngine;

namespace HSD.UI.Upgrade
{
    /// <summary>강화창에 보여 줄 대상과 아이콘. 목록 순서대로 카드가 놓인다.</summary>
    [CreateAssetMenu(fileName = "UpgradeDisplaySettings", menuName = "UI/UpgradeDisplaySettings")]
    public class UpgradeDisplaySettings : ScriptableObject
    {
        [Serializable]
        public struct Entry
        {
            public string targetKey;
            public Sprite icon;
        }

        [SerializeField] private List<Entry> displayConfigs;

        public IReadOnlyList<Entry> Entries => displayConfigs;
    }
}
