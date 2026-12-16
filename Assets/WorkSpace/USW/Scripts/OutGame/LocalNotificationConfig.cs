using UnityEngine;

/// <summary>Authored Korean notification time, separate from the attendance reset.</summary>
[CreateAssetMenu(menuName = "Game/Local Notification Config", fileName = "LocalNotificationConfig")]
public sealed class LocalNotificationConfig : ScriptableObject
{
    /// <summary>User-selected KST hour; independent of the device timezone.</summary>
    [Range(0, 23)] public int AttendanceHourKst;
    /// <summary>Minute within the selected KST hour.</summary>
    [Range(0, 59)] public int AttendanceMinute;
}
