using System;
using System.Collections.Generic;
using System.Threading;
using GGD.BackendCharts;
using Cysharp.Threading.Tasks;
using LitJson;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

/// <summary>App-owned definitions and icon handles. One snapshot is shared by UI and saved progression until restart.</summary>
public sealed class ResearchChartService : IDisposable
{
#if UNITY_EDITOR || DEVELOPMENT_BUILD || INTERNAL_TEST_BUILD
    public const string ChartName = "DEV_ResearchBalance";
#else
    public const string ChartName = "LIVE_ResearchBalance";
#endif
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<AsyncOperationHandle<Sprite>> _icons = new();
    private Dictionary<string, ResearchTreeData> _trees;
    private UniTaskCompletionSource _loading;
    private bool _disposed;

    public async UniTask<ResearchTreeData> ResolveAsync(ResearchTreeData original, CancellationToken token)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ResearchChartService));
        if (original == null) throw new ArgumentNullException(nameof(original));
        await PrepareAsync(token);
        if (!_trees.TryGetValue(original.TreeKey, out var tree)) throw new InvalidOperationException("Missing research tree: " + original.TreeKey);
        if (tree.LegacySaveName != original.LegacySaveName) throw new InvalidOperationException("Legacy research save key changed");
        return tree;
    }

    /// <summary>PrepareAsync 완료 후의 차트 트리. 그 전에는 null.</summary>
    public IReadOnlyCollection<ResearchTreeData> Trees => _trees?.Values;

    public async UniTask PrepareAsync(CancellationToken token)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ResearchChartService));
        token.ThrowIfCancellationRequested();
        if (_trees == null)
        {
            var operation = _loading;
            if (operation == null) { operation = _loading = new UniTaskCompletionSource(); Load(operation).Forget(); }
            await operation.Task.AttachExternalCancellation(token);
        }
    }

    private async UniTaskVoid Load(UniTaskCompletionSource completion)
    {
        Dictionary<string, ResearchTreeData> pending = null;
        var handles = new List<AsyncOperationHandle<Sprite>>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(30), DelayType.Realtime);
        try
        {
            var config = Resources.Load<ResearchChartConfig>("ResearchChartConfig");
            if (config == null) throw new InvalidOperationException("ResearchChartConfig missing");
            JsonData rows;
            if (config.UseRemote) rows = await BackendChartReader.ReadAsync(ChartName, timeout.Token);
            else
            {
                if (config.BundledChart == null) throw new InvalidOperationException("Bundled research chart missing");
                rows = JsonMapper.ToObject(config.BundledChart.text);
            }
            pending = ResearchChartParser.Parse(rows);
            // 아이콘을 한꺼번에 요청한 뒤 기다린다. 하나씩 기다리면 아이콘마다 한 프레임 이상 걸린다.
            var sprites = new Dictionary<string, AsyncOperationHandle<Sprite>>(StringComparer.Ordinal);
            foreach (var tree in pending.Values)
                foreach (var node in tree.Nodes)
                    if (!sprites.ContainsKey(node.IconAddress))
                    {
                        var handle = Addressables.LoadAssetAsync<Sprite>(node.IconAddress);
                        handles.Add(handle);
                        sprites.Add(node.IconAddress, handle);
                    }
            foreach (var tree in pending.Values)
                foreach (var node in tree.Nodes)
                {
                    var sprite = await sprites[node.IconAddress].ToUniTask(cancellationToken: timeout.Token);
                    if (sprite == null) throw new InvalidOperationException("Missing research icon: " + node.IconAddress);
                    node.Icon = sprite;
                }
            timeout.Token.ThrowIfCancellationRequested();
            _icons.AddRange(handles); handles.Clear();
            _trees = pending; pending = null;
            completion.TrySetResult();
        }
        // 내부 30초 제한은 취소가 아닌 실패로 알린다. 호출부는 취소를 화면 종료로 보고 재시도를 띄우지 않는다.
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        { completion.TrySetException(new TimeoutException("Research chart load timed out")); }
        catch (Exception error) { completion.TrySetException(error); }
        finally
        {
            if (pending != null) ResearchChartParser.Destroy(pending);
            foreach (var handle in handles) if (handle.IsValid()) Addressables.Release(handle);
            _loading = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _lifetime.Cancel(); _lifetime.Dispose();
        if (_trees != null) ResearchChartParser.Destroy(_trees);
        foreach (var handle in _icons) if (handle.IsValid()) Addressables.Release(handle);
        _icons.Clear();
    }
}
