using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>토템 보관함의 내용과 배치·회수 가능 여부를 정하고 게임에 전달한다. 서랍과 손가락 입력은 TotemInventoryUI가 맡는다.</summary>
public sealed class TotemInventoryPresenter
{
    private readonly TotemInventory _inventory;
    private readonly TotemSpawner _spawner;
    private readonly TimerController _timer;
    private readonly GridManager _grid;
    private readonly WorldInteractionSettings _interaction;
    private TotemInventoryUI _view;

    public TotemInventoryPresenter(TotemInventory inventory, TotemSpawner spawner, TimerController timer, GridManager grid,
        WorldInteractionSettings interaction)
    {
        _inventory = inventory; _spawner = spawner; _timer = timer; _grid = grid; _interaction = interaction;
    }

    public int Count => _inventory.Items.Count;
    /// <summary>시간 금고가 열린 동안에는 서랍을 열 수 없다.</summary>
    public bool CanOpen => !_timer.TimeVaultActive;

    /// <summary>화면을 연결하고 첫 내용을 그린다. 서랍 위 가방 창도 함께 붙인다.</summary>
    public void Bind(TotemInventoryUI view, RectTransform bagStrip)
    {
        _view = view;
        _timer.OnTimeVaultChanged += OnTimeVaultChanged;
        _inventory.OnChanged += Refresh;
        // Sephiria-style bag above the drawer (user decision 2026-11-17, outputs/totem-bag-ingame-20261117/RESULT.md).
        TotemBagController.Attach(view, _inventory, _grid, bagStrip);
        Refresh();
    }

    public void Unbind()
    {
        _timer.OnTimeVaultChanged -= OnTimeVaultChanged;
        _inventory.OnChanged -= Refresh;
    }

    private void OnTimeVaultChanged(bool active)
    {
        if (active) _view.CloseImmediately();
    }

    private void Refresh()
    {
        for (int i = 0; i < _view.SlotCount; i++)
        {
            if (i < Count) _view.ShowSlot(i, _inventory.Items[i], SlotSprite(i));
            else _view.HideSlot(i);
        }
        _view.SetCount(Count, _inventory.Capacity);
    }

    private Sprite SlotSprite(int index)
    {
        var data = _inventory.Items[index];
        int rotation = _inventory.GetRotationStep(index);
        var sprites = data.rotationSprites;
        return sprites != null && rotation < sprites.Length && sprites[rotation] != null ? sprites[rotation] : data.DisplaySprite;
    }

    // ── 배치 ───────────────────────────────────────────────────

    public bool CanPlaceAt(int index, GridCell cell) => _inventory.CanPlaceAt(index, cell);

    public UniTask<bool> PlaceAsync(int index, GridCell cell, CancellationToken token) => _inventory.TryPlaceAsync(index, cell, token);

    /// <summary>끌고 있는 토템의 범위 계산용 본체. host는 꺼진 상태로 넘긴다.</summary>
    public TotemBase CreatePlacementPreview(int index, GameObject host)
    {
        var data = _inventory.Items[index];
        return data.prefab != null
            ? UnityEngine.Object.Instantiate(data.prefab, host.transform).GetComponent<TotemBase>()
            : host.AddComponent<GenericBuffTotem>();
    }

    public SpriteRenderer CreatePlacementSilhouette(int index, Sprite sprite) => _spawner.CreatePlacementSilhouette(_inventory.Items[index], sprite);

    /// <summary>놓을 칸의 효과 범위를 그린다. 놓을 수 없으면 지운다.</summary>
    public void ShowRange(int index, GridCell cell, TotemBase preview)
    {
        if (cell != null && preview != null) preview.PreviewPlacement(_inventory.Items[index], cell, _grid, _inventory.GetRotationStep(index));
        else ClearRange();
    }

    public void ClearRange()
    {
        if (_grid != null) _grid.ClearTotemRangePreview();
    }

    /// <summary>칸을 살짝 벗어나 놓아도 가까운 칸을 찾아 준다.</summary>
    public GridCell FindNearbyCell(Vector3 world, Camera camera) => _grid != null && _interaction != null
        ? _grid.FindInteractionCell(world, _interaction.DropToleranceWorld(camera)) : null;

    // ── 회수 ───────────────────────────────────────────────────

    /// <summary>필드에 놓인 토템을 보관함으로 끌어올 수 있는지. 튜토리얼이 배치를 제한하는 동안에는 막는다.</summary>
    public bool CanRecall(TotemBase totem) => CanOpen && _inventory.CanPlace == null && totem != null && totem.IsPlaced;

    public bool TryRecall(TotemBase totem) => _inventory.TryRecall(totem);
}
