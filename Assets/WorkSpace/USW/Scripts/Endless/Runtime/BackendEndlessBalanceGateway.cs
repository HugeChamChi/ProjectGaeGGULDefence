using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using LitJson;
using GGD.BackendCharts;

/// <summary>Reads the chart snapshot taken at login. A balance change applies from the next boot, not the next battle (뒤끝 요금 규칙 R2).</summary>
public sealed class BackendEndlessBalanceGateway : IEndlessBalanceGateway
{
    /// <inheritdoc />
    public bool IsLoggedIn => Backend.IsLogin;
    /// <inheritdoc />
    public string Account => Backend.UID;

    /// <inheritdoc />
    public UniTask<JsonData> LoadAsync(CancellationToken token)
        => BackendChartReader.ReadAsync(EndlessBalanceService.ChartName, token);
}
