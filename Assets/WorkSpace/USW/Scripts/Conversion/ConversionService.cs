using GGD.BackendCharts;
using UnityEngine;

/// <summary>
/// Converts a placed unit into a random different kind, preserving its permanent in-run level.
/// Removal and placement use the same paths as selling and merging (OnRemoved, RemoveUnit, PlaceUnitWithEffect).
/// </summary>
public sealed class ConversionService
{
    private readonly ConversionStoneWallet _wallet;
    private readonly UnitFactory _factory;
    private readonly UnitSpawner _spawner;
    private readonly MergeManager _merge;
    private readonly GameManager _game;
    /// <summary>Only the director's designated practice unit can convert during a tutorial.</summary>
    public UnitBase TutorialTarget { get; set; }

    public ConversionService(ConversionStoneWallet wallet, UnitFactory factory, UnitSpawner spawner, MergeManager merge, GameManager game)
    { _wallet = wallet; _factory = factory; _spawner = spawner; _merge = merge; _game = game; }

    /// <summary>Whether the unit can show the conversion button at all (placed combat unit outside the tutorial).</summary>
    public bool Offers(UnitBase unit) =>
        unit != null && !unit.IsWildcardMergeUnit && unit.currentCell != null && unit.currentCell.OccupyingUnit == unit &&
        (!BalanceChart.TutorialRunning || unit == TutorialTarget) && Cost(unit) > 0;

    /// <summary>Level units pay their base level in stones; temporary totem levels are excluded.</summary>
    public int Cost(UnitBase unit) => unit == null ? -1 : unit.UsesTotemLevels ? unit.BaseLevel
        : ConversionRules.Cost(_game != null ? _game.Config : null, unit.OriginalTier);

    /// <summary>Checks every condition; <paramref name="reason"/> is a short player-facing message when false.</summary>
    public bool CanConvert(UnitBase unit, out string reason)
    {
        reason = "";
        if (!Offers(unit)) { reason = L10n.Get("conversion_err_unit"); return false; }
        if (_game == null || _game.CurrentState != GameManager.GameState.Playing || _game.IsTimeVaultActive)
        { reason = L10n.Get("conversion_err_now"); return false; }
        if (unit.IsStunned) { reason = L10n.Get("conversion_err_stunned"); return false; }
        if (unit.currentCell.Model.IsSealed) { reason = L10n.Get("conversion_err_sealed"); return false; }
        if (!_factory.HasOtherKind(unit.OriginalData)) { reason = L10n.Get("conversion_err_no_other"); return false; }
        if (_wallet.Stones < Cost(unit)) { reason = L10n.Get("conversion_err_stones"); return false; }
        return true;
    }

    /// <summary>Spends the stones and replaces the unit in its cell. Nothing is spent when creation fails.</summary>
    public bool TryConvert(UnitBase unit, out string reason)
    {
        if (!CanConvert(unit, out reason)) return false;
        var cell = unit.currentCell;
        var created = _factory.CreateRandomUnitOfTierExcluding(unit.OriginalTier, unit.OriginalData);
        if (created == null) { reason = L10n.Get("conversion_err_no_other"); return false; }
        if (unit.UsesTotemLevels && created.UsesTotemLevels)
            created.SetBaseLevel(unit.BaseLevel);
        if (!_wallet.TrySpend(Cost(unit)))
        {
            Object.Destroy(created.gameObject);
            reason = L10n.Get("conversion_err_stones");
            return false;
        }

        _merge.ClearSelection();
        unit.RestoreOriginalTier();
        unit.OnRemoved();
        cell.RemoveUnit();
        Object.Destroy(unit.gameObject);
        _spawner.PlaceUnitWithEffect(created, cell, cell.transform.position);
        return true;
    }
}
