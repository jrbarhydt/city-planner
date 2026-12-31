using Kiln;

namespace CityPlanner;

/// <summary>
/// Editing one planned or built item. The option controls and the Details pages all work on the settings for new items, so
/// while an item is edited its style stands in those settings, and the player's own are kept aside and put back after.
/// </summary>
internal sealed partial class PlannerMode
{
    /// <summary>The settings that new roads, canals, bridges and plots are placed with.</summary>
    private sealed class PlacingStyle(PlannerClientConfig s)
    {
        private readonly List<string> _boxes = [.. s.CurrentBoxes], _canalBoxes = [.. s.CurrentCanalBoxes], _bridgeBoxes = [.. s.CurrentBridgeBoxes];
        private string _road = s.ActivePreset, _canal = s.ActiveCanalPreset, _bridge = s.ActiveBridgePreset, _plot = s.ActivePlotPreset;
        private string _plotProfile = s.CurrentPlotProfile;
        private readonly bool _hug = s.HugTerrain, _seal = s.SealCanalEnds, _levelEnds = s.RoadLevelEnds, _flat = s.RoadFlat;
        private readonly int _roadHeight = s.RoadHeightCells, _canalHeight = s.CanalHeightCells;
        private readonly int _material = s.SelectedMaterial, _width = s.RoadWidthMetres;
        private readonly BridgeSpec _bridgeSpec = BridgeSpec.FromConfig(s);

        public void PutBack(PlannerClientConfig s)
        {
            Fill(s.CurrentBoxes, _boxes);
            Fill(s.CurrentCanalBoxes, _canalBoxes);
            Fill(s.CurrentBridgeBoxes, _bridgeBoxes);
            s.ActivePreset = _road;
            s.ActiveCanalPreset = _canal;
            s.ActiveBridgePreset = _bridge;
            s.ActivePlotPreset = _plot;
            s.CurrentPlotProfile = _plotProfile;
            s.HugTerrain = _hug;
            s.SealCanalEnds = _seal;
            s.RoadLevelEnds = _levelEnds;
            s.RoadFlat = _flat;
            s.RoadHeightCells = _roadHeight;
            s.CanalHeightCells = _canalHeight;
            s.SelectedMaterial = _material;
            s.RoadWidthMetres = _width;
            _bridgeSpec.SaveToConfig(s);
        }

        public void Rename(Func<PlannerTool, string, string> now)
        {
            _road = now(PlannerTool.Roads, _road);
            _canal = now(PlannerTool.Canals, _canal);
            _bridge = now(PlannerTool.Bridges, _bridge);
            _plot = now(PlannerTool.Plots, _plot);
            if (!PlotProfile.TryParseData(_plotProfile, 0, out var plot) || plot is null || now(PlannerTool.Interiors, plot.Interior) is not { } inside || inside == plot.Interior) return;
            plot.Interior = inside;
            _plotProfile = plot.FormatData();
        }

        private static void Fill(List<string> list, List<string> from)
        {
            list.Clear();
            list.AddRange(from);
        }
    }

    private object? _edited;        // the PlannedChain or PlannedPlot whose style stands in the settings now
    private PlacingStyle? _placing; // the player's own settings meanwhile

    private object? _justDrawn;     // selected since it was drawn: its style is still the player's own, also for the next one

    private bool IsEditing => _edited is not null;
    private bool IsJustDrawn => _edited is not null && ReferenceEquals(_edited, _justDrawn);

    /// <summary>Selects what was just drawn, until the player starts another one or stops editing.</summary>
    private void EditJustDrawn()
    {
        if (_tool == PlannerTool.Plots)
        {
            if (_plots.Count == 0) return;
            _justDrawn = _plots[^1];
            SelectPlanItem(SelectedPlanKind.Plot, _plots.Count - 1);
            return;
        }
        for (var i = _chains.Count - 1; i >= 0; i--)
        {
            if (!_line.Contains(_chains[i]) || ToolOf(_chains[i].Profile) != _tool || _chains[i].Chain.Points.Count < 2) continue;
            _justDrawn = _chains[i];
            SelectPlanItem(SelectedPlanKind.Chain, i);
            return;
        }
    }

    /// <summary>A line that crosses water is several roads with bridges between them. They get a new style together.</summary>
    private void RestyleLine(PlannerClientConfig s)
    {
        int? level = null;
        var moved = false;
        foreach (var piece in _line)
        {
            if (!_chains.Contains(piece)) continue;
            if (ToolOf(piece.Profile) == _tool)
            {
                var (was, onGround) = (piece.Level, piece.FollowsGround);
                if (s.RoadFlat && _tool == PlannerTool.Roads) piece.Level ??= level; // all of it as high as where it starts
                GiveStyle(s, piece);
                // As a new one would be.
                if (onGround && !piece.FollowsGround) piece.Level ??= _buildLevel;
                level ??= piece.Level;
                moved |= piece.Level != was;
            }
            else if (piece.Profile.IsBridge && _tool == PlannerTool.Roads && s.AutoBridgeMatchWidth)
                piece.Profile = piece.Profile.WithAutoWidth(ActiveProfile(s).RoadwayHalfCells());
        }
        if (!moved) return;
        foreach (var piece in _line)
            if (piece.Profile.IsBridge && _tool == PlannerTool.Roads) piece.Level = level;
    }

    private object? SelectedItem()
    {
        if (_activeChain is not null || _activePlotPoints.Count > 0) return null;
        return _selPlanKind switch
        {
            SelectedPlanKind.Chain when _selPlanIdx >= 0 && _selPlanIdx < _chains.Count => _chains[_selPlanIdx],
            SelectedPlanKind.Plot when _selPlanIdx >= 0 && _selPlanIdx < _plots.Count => _plots[_selPlanIdx],
            _ => null,
        };
    }

    private static long ReplacingId(object? item) => item switch
    {
        PlannedChain c => c.ReplacingEntryId,
        PlannedPlot p => p.ReplacingEntryId,
        _ => 0,
    };

    private static PlannerTool ToolOf(RoadProfile p) =>
        p.IsBridge ? PlannerTool.Bridges : p.LevelElevation || p.HasWater ? PlannerTool.Canals : PlannerTool.Roads;

    private static PlannerTool ToolOf(object item) => item is PlannedChain c ? ToolOf(c.Profile) : PlannerTool.Plots;

    /// <summary>Follows the selection: loads a newly selected item's style, puts the player's own settings back when the
    /// editing ends, and gives a style that was just changed to the item it is for.</summary>
    private void SyncEditing(PlannerClientConfig s)
    {
        var item = SelectedItem();
        if (item is null) TakeDrawToolBack();
        else HoldTool(ToolOf(item));
        if (!ReferenceEquals(item, _edited))
        {
            if (_pieceNaming is { InPanel: true }) TakePieceName();
            if (_placing is { } own)
            {
                own.PutBack(s);
                RefreshHeldStyles(s, before: null); // Creative may have been switched meanwhile
            }
            _placing = null;
            _edited = item;
            if (!ReferenceEquals(item, _justDrawn))
                _justDrawn = null;
            if (item is not null && _justDrawn is null)
            {
                _placing = new PlacingStyle(s);
                LoadStyle(s, item);
            }
            _styleEditedSinceSelect = false;
            _picker = Picker.None;
            ChoosePart(PartNone, add: false); // the Details page picks one
            CancelCutawayDrag();
            return;
        }

        if (!_styleEditedSinceSelect || _cutDragMode != CutDragMode.None || _pieceDrag is not null) return;
        _styleEditedSinceSelect = false;
        if (_edited is not null)
        {
            if (IsJustDrawn) RestyleLine(s);
            RestyleSelectedPlanItem(s);
        }
        else if (_activeChain is { } drawing && ToolOf(drawing.Profile) == _tool)
        {
            RestyleLine(s);
            OnPlanEdited(immediatePreview: true);
        }
    }

    private static void LoadStyle(PlannerClientConfig s, object item)
    {
        if (item is PlannedPlot plot)
        {
            plot.Profile.SaveToConfig(s);
            s.ActivePlotPreset = plot.StyleName;
            if (plot.Profile.FallbackMaterial != 0) s.SelectedMaterial = plot.Profile.FallbackMaterial;
            return;
        }
        if (item is not PlannedChain chain) return;
        var p = chain.Profile;
        switch (ToolOf(p))
        {
            case PlannerTool.Bridges:
                p.SaveToConfig(s);
                s.ActiveBridgePreset = chain.StyleName;
                break;
            case PlannerTool.Canals:
                new RoadProfile(p.FallbackMaterial, p.Boxes, levelElevation: true, sealEnds: p.SealEnds).SaveToConfig(s);
                s.ActiveCanalPreset = chain.StyleName;
                s.CanalHeightCells = chain.HeightCells;
                break;
            default:
                p.SaveToConfig(s);
                s.ActivePreset = chain.StyleName;
                s.RoadHeightCells = chain.HeightCells;
                LoadGround(s, chain);
                break;
        }
        if (p.FallbackMaterial != 0) s.SelectedMaterial = p.FallbackMaterial;
    }

    private static void LoadGround(PlannerClientConfig s, PlannedChain road)
    {
        s.HugTerrain = road.HugTerrain;
        s.RoadFlat = road.IsFlat;
        s.RoadLevelEnds = road.LevelEnds && road.Level is null;
    }

    /// <summary>How far a new road or canal is above or below the ground, in cells. The other tools have it in their styles.</summary>
    private static int HeightFor(PlannerClientConfig s, PlannerTool tool) => tool switch
    {
        PlannerTool.Roads => Math.Clamp(s.RoadHeightCells, PlannedChain.MinHeightCells, PlannedChain.MaxHeightCells),
        PlannerTool.Canals => Math.Clamp(s.CanalHeightCells, PlannedChain.MinHeightCells, PlannedChain.MaxHeightCells),
        _ => 0,
    };

    private static string HeightText(int cells) => cells switch
    {
        0 => "",
        > 0 => $"raised {cells * 0.5f:0.#} m",
        _ => $"lowered {-cells * 0.5f:0.#} m",
    };

    /// <summary>Gives a planned road, canal or bridge the style in the settings.</summary>
    private void GiveStyle(PlannerClientConfig s, PlannedChain pc)
    {
        switch (ToolOf(pc.Profile))
        {
            case PlannerTool.Bridges:
                pc.Profile = RoadProfile.BridgeFromConfig(s);
                pc.HugTerrain = false;
                pc.StyleName = StyleLabel(s, PlannerTool.Bridges);
                break;
            case PlannerTool.Canals:
                pc.Profile = RoadProfile.CanalFromConfig(s);
                pc.HugTerrain = false;
                pc.HeightCells = HeightFor(s, PlannerTool.Canals);
                pc.StyleName = StyleLabel(s, PlannerTool.Canals);
                break;
            default:
                pc.Profile = RoadProfile.FromConfig(s);
                pc.HeightCells = HeightFor(s, PlannerTool.Roads);
                GiveGround(s, pc);
                pc.StyleName = StyleLabel(s, PlannerTool.Roads);
                break;
        }
    }

    /// <summary>How a road goes over the ground: a slope between its points, along the ground, or flat. A slope keeps the elevation
    /// that it has.</summary>
    private void GiveGround(PlannerClientConfig s, PlannedChain road)
    {
        road.HugTerrain = s.HugTerrain && !s.RoadFlat && !road.Profile.HasDetails;
        if (s.RoadFlat)
        {
            road.Level ??= _buildLevel ?? FloorAtStart(road);
            road.LevelEnds = true;
            return;
        }
        if ((road.HugTerrain && road.HeightCells == 0) || (road.IsFlat && _buildLevel is null)) road.Level = null;
        road.LevelEnds = s.RoadLevelEnds && road.Level is null;
    }

    private void RestyleSelectedPlanItem(PlannerClientConfig s)
    {
        switch (SelectedItem())
        {
            case PlannedChain pc:
                GiveStyle(s, pc);
                break;
            case PlannedPlot pp:
                pp.Profile = PlotProfile.FromConfig(s);
                pp.StyleName = StyleLabel(s, PlannerTool.Plots);
                break;
            default:
                return;
        }
        MarkSelectedEditTouched();
        OnPlanEdited(immediatePreview: true);
    }

    /// <summary>Stops editing. Changes stay in the plan; a built item that wasn't changed leaves it.</summary>
    private void EndEditing(PlannerClientConfig s)
    {
        var had = _chains.Count + _plots.Count;
        DiscardUntouchedLoadedEdit();
        ClearPlanSelection();
        SyncEditing(s);
        if (_chains.Count + _plots.Count != had) OnPlanEdited(immediatePreview: true, onlyLooked: true);
    }

    /// <summary>"Road 2": built ones are counted first, in the order they were built, then the planned ones.</summary>
    private string NumberName(object item)
    {
        var tool = ToolOf(item);
        var replacing = ReplacingId(item);
        var n = 0;
        var built = _networkItems;
        for (var i = 0; i < built.Count; i++)
        {
            if (ToolOfBuilt(built[i]) != tool) continue;
            n++;
            if (ReferenceEquals(built[i].Chain, item) || ReferenceEquals(built[i].Plot, item) || (replacing != 0 && built[i].EntryId == replacing))
                return $"{ToolNoun(tool)} {n}";
        }
        if (tool == PlannerTool.Plots)
        {
            foreach (var pp in _plots)
            {
                if (pp.ReplacingEntryId != 0) continue;
                n++;
                if (ReferenceEquals(pp, item)) break;
            }
        }
        else
        {
            foreach (var pc in _chains)
            {
                if (pc.ReplacingEntryId != 0 || ToolOf(pc.Profile) != tool) continue;
                n++;
                if (ReferenceEquals(pc, item)) break;
            }
        }
        return $"{ToolNoun(tool)} {Math.Max(1, n)}";
    }

    /// <summary>What the next one drawn will be called.</summary>
    private string NextItemName(PlannerTool tool)
    {
        var n = 1;
        foreach (var item in _networkItems)
            if (ToolOfBuilt(item) == tool) n++;
        if (tool == PlannerTool.Plots)
        {
            foreach (var pp in _plots)
                if (pp.ReplacingEntryId == 0) n++;
        }
        else
        {
            foreach (var pc in _chains)
                if (pc.ReplacingEntryId == 0 && ToolOf(pc.Profile) == tool) n++;
        }
        return $"{ToolNoun(tool)} {n}";
    }

    private static PlannerTool ToolOfBuilt(BuiltNetworkItem item) => item.Chain is { } c ? ToolOf(c.Profile) : PlannerTool.Plots;

    private static string ToolNoun(PlannerTool tool) => tool switch
    {
        PlannerTool.Canals => "Canal",
        PlannerTool.Bridges => "Bridge",
        PlannerTool.Plots => "Plot",
        PlannerTool.Interiors => "Interior",
        _ => "Road",
    };

    private static string StyleLabel(PlannerClientConfig s, PlannerTool tool)
    {
        var name = tool switch
        {
            PlannerTool.Canals => s.ActiveCanalPreset,
            PlannerTool.Bridges => s.ActiveBridgePreset,
            PlannerTool.Plots => s.ActivePlotPreset,
            PlannerTool.Interiors => ActiveName(s, tool),
            _ => s.ActivePreset,
        };
        return string.IsNullOrWhiteSpace(name) ? $"Custom {ToolNoun(tool)}" : name;
    }
}
