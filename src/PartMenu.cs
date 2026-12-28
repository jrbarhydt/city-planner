using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>The menu of a part of the cross-section: a right-click on it, or A on a controller. On an empty spot it has the
/// parts to add there.</summary>
internal sealed partial class PlannerMode
{
    /// <param name="OnPart">Of what is selected; otherwise of an empty spot.</param>
    /// <param name="Spot">Where it was opened, in units.</param>
    /// <param name="CellX">The same in the cross-section, in cells from its middle or the plot's edge.</param>
    /// <param name="Opener">The control that gets the focus back.</param>
    private sealed record PartMenu(bool OnPart, Vector2 Spot, float CellX, string Opener);

    private readonly record struct MenuRow(string Id, string Label, ArtPiece? Icon, Color Color, string Note, Action Do, bool Danger = false);

    /// <summary>A part's name while it is being changed.</summary>
    private sealed class PartNaming(int part, string text)
    {
        public readonly int Part = part;
        public string Text = text;
        public bool Typing; // the field has the keyboard
    }

    private PartMenu? _partMenu;
    private PartNaming? _naming; // while its field is in the menu's title
    private Vector4 _partMenuBox; // its corners, in units

    private byte _shownMaterial;  // the one the list goes to
    private bool _showMaterial;
    private long _shownAt;

    private void OpenPartMenu(int part, bool mirrored, Vector2 spot, float cellX, string opener = "")
    {
        if (part != PartNone && !IsChosen(part)) ChoosePart(part, add: false, mirrored);
        _naming = null;
        _partMenu = new PartMenu(part != PartNone, spot, cellX, opener);
        _partMenuBox = default;
        // At the materials, not at the name above them.
        if (part != PartNone && MaterialsInStyle(DraftOf(config.Value, EditTool(config.Value))) is [var first, ..]) _g.WantFocus($"P.use.{first}", "P.copy", "P.clip");
        else _g.WantFocus();
    }

    /// <summary>With a controller: beside the selected part.</summary>
    private void OpenPartMenuAtPart(string opener = "")
    {
        foreach (var b in _editBoxes)
        {
            if (b.Part != _part || b.Mirrored != _partMirrored) continue;
            var (scale, x0, y0) = _cutView;
            OpenPartMenu(_part, _partMirrored, new(x0 + b.X1 * scale + 12, y0 - b.Y1 * scale), 0, opener);
            return;
        }
        OpenPartMenu(_part, _partMirrored, new(_w / 2, _h / 3), 0, opener);
    }

    /// <summary>A right-click beside the menu closes it, and may open it anew.</summary>
    private void CloseMenuAt(UiDraw ui, float k)
    {
        if (!IsMenuOver || PointerOf(ui) is not { } p) return;
        float x = p.X / k, y = p.Y / k;
        if (_layerMenu is not null)
        {
            if (x >= _layerMenuBox.X && x <= _layerMenuBox.Z && y >= _layerMenuBox.Y && y <= _layerMenuBox.W) return;
            CloseLayerMenu();
            _overMap.Clear(); // the map hears this click again
            return;
        }
        if (x >= _partMenuBox.X && x <= _partMenuBox.Z && y >= _partMenuBox.Y && y <= _partMenuBox.W) return;
        TakeName(config.Value, DraftOf(config.Value, EditTool(config.Value)));
        _partMenu = null;
    }

    private void StartNaming(Draft d)
    {
        _naming = new PartNaming(_part, d.Parts[_part].Name);
        if (_g.Pad) _g.WantsLetters = ("P.name", _naming.Text, "Name of this part", MaxPartName + 1);
    }

    /// <summary>Gives the part the name that was typed.</summary>
    private void TakeName(PlannerClientConfig s, Draft d)
    {
        if (_naming is not { } naming) return;
        _naming = null;
        if (naming.Part == _part && naming.Part < d.Parts.Count) RenamePart(s, d, naming.Part, naming.Text);
        if (_partMenu is not null && _g.ShowFocus) _g.WantFocus("P.rename");
    }

    /// <summary>The field for the name, in the menu's title.</summary>
    private void DrawNaming(PlannerClientConfig s, Draft d, PartNaming naming, float x, float y, float w)
    {
        var g = _g;
        g.TextField("P.name", x, y, w, 32, ref naming.Text, "Name", 18, lit: true, MaxPartName + 1, focus: !naming.Typing);
        if (g.FieldActive) naming.Typing = true;
        else if (g.Pad ? _typing is null && g.WantsLetters is null : naming.Typing) TakeName(s, d);
    }

    private void DrawPartMenu(PlannerClientConfig s, bool creative)
    {
        if (_partMenu is not { } menu) return;
        var g = _g;
        var ui = g.Ui;
        var d = DraftOf(s, EditTool(s));
        const float w = 372, pad = 16, iw = w - pad * 2, tile = 42, rowH = 37;
        const int across = 7;

        // ---- what is in it ----
        List<(string Title, List<byte> Of)> materials = [];
        var rows = new List<MenuRow>();
        var title = "Add a part here";
        byte has = 0;
        if (menu.OnPart)
        {
            var several = _alsoParts.Count > 0;
            title = several ? $"{_alsoParts.Count + 1} Parts" : PartName(d, _part);
            if (LeadMaterial(d) is { } lead)
            {
                has = lead.All;
                var inStyle = MaterialsInStyle(d);
                var recent = Usable(s.RecentMaterials, creative);
                recent.RemoveAll(inStyle.Contains);
                var favorites = Usable(s.FavoriteMaterials, creative);
                favorites.RemoveAll(m => inStyle.Contains(m) || recent.Take(across).Contains(m));
                materials.Add(("In this style", inStyle));
                if (recent.Count > 0) materials.Add(("Recent", recent));
                if (favorites.Count > 0) materials.Add(("Favorites", favorites));

                if (has != 0)
                {
                    rows.Add(new("find", "Show in the Material List", Icon.Search, GameLook.Caption, g.Pad ? "" : "Double-click", () => ShowInList(s, has, focus: true)));
                    var same = PartsOf(d).Where(p => MaterialOfPart(d, p) == has).ToList();
                    if (same.Any(p => !IsChosen(p)))
                        rows.Add(new("same", "Select All of This Material", Icon.Layers, GameLook.Caption, $"{same.Count} parts", () => SelectParts(same)));
                }
            }
            if (!several) AddPartRows(s, d, rows);
            if (ChosenBoxes(d).Count is var boxes and > 0)
            {
                if (CanAddBoxes(d, boxes)) rows.Add(new("copy", "Duplicate", Icon.Copy, GameLook.Caption, "", () => DuplicateParts(s, d)));
                rows.Add(new("clip", "Copy", Icon.Plan, GameLook.Caption, g.Pad ? "" : "Ctrl+C", () => CopyParts(d)));
            }
            if (g.Pad) AddPasteRow(s, d, rows, null);
            if (!several) AddOrderRows(s, d, rows);
            if (WithPartsReset(s, d) is { } reset) rows.Add(new("reset", ResetText(d), Icon.Refresh, GameLook.Caption, "", () => ResetParts(s, reset)));
            var goes = several ? "Delete These Parts" : IsWalkPart(_part) ? "Remove Covered Walk" : _part is PartSteps or PartPiers ? $"Remove {PartName(d, _part)}" : "Delete";
            if (several || _part is PartSteps or PartPiers || IsWalkPart(_part) || (_part >= 0 && (d.Plot is not null || d.Parts.Count > 1)))
                rows.Add(new("delete", goes, Icon.Trash, GameLook.DangerInk, g.Pad ? "" : "Del", () => DeletePart(s, d), Danger: true));
        }
        else
        {
            AddPasteRow(s, d, rows, menu.CellX);
            var i = 0;
            foreach (var part in AddableParts(d.Tool))
            {
                if (CanAdd(d, part))
                    rows.Add(new($"add{i}", part.Label, null, AddColor(d, part), "", () => AddPart(s, d, part, menu.CellX)));
                i++;
            }
            rows.Add(new("fit", "Fit the Picture", Icon.Fit, GameLook.Caption, "", FitCrossSection));
            if (_styleBefore.Count > 0) rows.Add(new("undo", "Undo", Icon.Undo, GameLook.Caption, g.Pad ? "" : "Z", () => UndoStyleChange(s)));
        }

        // ---- and its place ----
        var h = 46 + materials.Count * (tile + 32) + (materials.Count > 0 && rows.Count > 0 ? 6 : 0) + rows.Count * rowH + 10;
        var x = Math.Clamp(menu.Spot.X, 12, _w - w - 12);
        var y = Math.Clamp(menu.Spot.Y, 70, Math.Max(70, _bottom - h));
        _partMenuBox = new(x, y, x + w, y + h);

        g.Group = (int)PadPanel.PartMenu;
        g.Place(0, 0);
        ui.BeginChild("P", ui.Width, ui.Height, UiChildFlags.None, UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        g.Rect(x + 5, y + 6, w, h, new Color(0, 0, 0, 90));
        g.Box(x, y, w, h, GameLook.Tip, GameLook.TipEdge);
        g.Rect(x + 1, y + 1, w - 2, 38, GameLook.Bar);
        var from = x + pad;
        var to = x + w - pad; // where the title has to end
        if (menu.OnPart && _alsoParts.Count == 0)
        {
            g.Box(from, y + 12, 16, 16, PartColor(d, _part), new Color(255, 255, 255, 120));
            to -= g.Text(PartSize(d, _part), to, y + 20, 16, GameLook.Sub, align: 1) + 10;
            from += 26;
        }
        if (!menu.OnPart || _alsoParts.Count > 0 || _part != _naming?.Part) _naming = null;
        var titleW = 0f;
        if (_naming is { } naming) DrawNaming(s, d, naming, from - 9, y + 4, to - from + 9);
        else titleW = g.Text(title, from, y + 20, 19, GameLook.Ink, bold: true, maxW: to - from - 34);

        Action? chosen = null;
        var at = y + 46;
        foreach (var (name, of) in materials)
        {
            g.Text(name.ToUpperInvariant(), x + pad, at + 9, 15, GameLook.Caption, bold: true);
            at += 22;
            const float step = tile + (iw - tile * across) / (across - 1);
            for (var i = 0; i < Math.Min(of.Count, across); i++)
            {
                var m = of[i];
                var tx = x + pad + i * step;
                var hit = g.Hit($"P.use.{m}", tx, at, tile, tile);
                g.Rect(tx, at, tile, tile, hit.Hovered ? GameLook.Hover : GameLook.Field);
                g.Outline(tx, at, tile, tile, m == has ? GameLook.Gold : GameLook.FieldEdge, m == has ? 2 : 1);
                g.ItemIcon(FindMaterialItemId(m), tx + tile / 2, at + tile / 2, 32);
                if (hit.Focused) g.FocusRing(tx, at, tile, tile);
                g.Tooltip(ResolveMaterialName(m));
                if (hit.Clicked) chosen = m == has ? () => { } : () => SetMaterials(s, d, m);
            }
            at += tile + 10;
        }
        if (materials.Count > 0 && rows.Count > 0)
        {
            g.Line(x + pad, at, iw, GameLook.Rule);
            at += 6;
        }
        foreach (var row in rows)
        {
            var hit = g.Hit($"P.{row.Id}", x + 6, at, w - 12, rowH - 1);
            if (hit.Hovered || hit.Focused) g.Rect(x + 6, at, w - 12, rowH - 1, GameLook.Hover);
            if (hit.Focused) g.Outline(x + 6, at, w - 12, rowH - 1, GameLook.Gold, 2);
            if (row.Icon is { } icon) g.Icon(icon, x + pad + 11, at + rowH / 2, 21, row.Color);
            else g.Box(x + pad + 3, at + rowH / 2 - 8, 16, 16, row.Color, new Color(255, 255, 255, 120));
            var nw = g.Text(row.Note, x + w - pad, at + rowH / 2 - 1, 15.5f, GameLook.Muted, align: 1);
            g.Text(row.Label, x + pad + 34, at + rowH / 2 - 1, 18, row.Danger ? GameLook.DangerInk : GameLook.Ink, maxW: iw - 44 - nw);
            if (hit.Clicked) chosen = row.Do;
            at += rowH;
        }
        // After the rest, so that a controller starts at the materials.
        if (menu.OnPart && _alsoParts.Count == 0 && _part >= 0 && titleW > 0)
        {
            var hit = g.Hit("P.rename", from - 6, y + 4, titleW + 40, 32);
            if (hit.Hovered) g.Rect(from + titleW + 5, y + 6, 28, 28, GameLook.Hover);
            g.Icon(Icon.Edit, from + titleW + 19, y + 20, 17, hit.Hovered || hit.Focused ? GameLook.Ink : GameLook.Caption);
            if (hit.Focused) g.Outline(from - 6, y + 4, titleW + 40, 32, GameLook.Gold, 2);
            g.Tooltip("Rename this part");
            if (hit.Clicked) StartNaming(d);
        }
        ui.EndChild();

        if (_typing is not null) return; // the letters lie over it
        if (chosen is not null)
        {
            TakeName(s, d);
            _partMenu = null;
            chosen();
            if (menu.Opener.Length > 0 && !_g.FocusWanted) _g.WantFocus(menu.Opener);
        }
        else if (_pressed && !PointerIn(x, y, w, h))
        {
            TakeName(s, d);
            _partMenu = null;
        }
    }

    /// <summary>What can be done with one part, but for its material.</summary>
    private void AddPartRows(PlannerClientConfig s, Draft d, List<MenuRow> rows)
    {
        if (_part == PartSteps && d.Plot is { Walk: null } plot)
        {
            rows.Add(new("inside", plot.StepsGoInside ? "Put Them Outside" : "Put Them Inside", Icon.Stairs, GameLook.Caption, "", () =>
            {
                plot.StepsInside = !plot.StepsGoInside;
                ApplyDraft(s, d, name: null);
            }));
        }
        if (_part < 0) return;
        var b = d.Parts[_part];
        if (d.Plot is null && b.MinX != -b.MaxX)
            rows.Add(new("both", "On Both Sides", Icon.Mirror, GameLook.Caption, b.Mirror ? "On" : "Off", () =>
            {
                d.Parts[_part] = b with { Mirror = !b.Mirror };
                ApplyDraft(s, d);
            }));
    }

    private void AddPasteRow(PlannerClientConfig s, Draft d, List<MenuRow> rows, float? atX)
    {
        if (_copied.Count > 0) rows.Add(new("paste", $"Paste {CopiedText()}", Icon.Plan, GameLook.Caption, _g.Pad ? "" : "Ctrl+V", () => PasteParts(s, d, atX)));
    }

    private void AddOrderRows(PlannerClientConfig s, Draft d, List<MenuRow> rows)
    {
        if (_part < 0) return;
        if (_part + 1 < d.Parts.Count) rows.Add(new("front", "To the Front", Icon.Offset, GameLook.Caption, "", () => OrderPart(s, d, 1)));
        if (_part > 0) rows.Add(new("back", "To the Back", Icon.Topdown, GameLook.Caption, "", () => OrderPart(s, d, -1)));
    }

    private void OrderPart(PlannerClientConfig s, Draft d, int by)
    {
        (d.Parts[_part + by], d.Parts[_part]) = (d.Parts[_part], d.Parts[_part + by]);
        _part += by;
        ApplyDraft(s, d);
    }

    private void SelectParts(List<int> parts)
    {
        ChoosePart(parts[0], add: false);
        foreach (var part in parts.Skip(1)) _alsoParts.Add(part);
    }

    /// <summary>The materials of the style's parts, each once.</summary>
    private static List<byte> MaterialsInStyle(Draft d)
    {
        var all = new List<byte>();
        foreach (var part in PartsOf(d))
            if (MaterialOfPart(d, part) is { } m and not 0 && !all.Contains(m)) all.Add(m);
        return all;
    }

    /// <summary>The material that all selected parts have, 0 when they have different ones. Null when none has one.</summary>
    private (int Part, byte All)? LeadMaterial(Draft d)
    {
        (int Part, byte All)? lead = null;
        foreach (var part in PartsOf(d))
        {
            if (!IsChosen(part) || MaterialOfPart(d, part) is not { } m) continue;
            if (lead is not { } had) lead = (part, m);
            else if (had.All != m) return (had.Part, 0);
        }
        return lead;
    }

    // ---- going to a material in the list ----

    /// <summary>Brings a material into view in the list below the picture.</summary>
    private void ShowInList(PlannerClientConfig s, byte material, bool focus = false)
    {
        if (material == 0) return;
        _search = "";
        if (_materials?.FirstOrDefault(m => m.MaterialId == material) is { } found && !IsOnTab(s, found, _filter)) _filter = MaterialFilter.All;
        if (BiomeShown(s) is { Length: > 0 } biome && BiomeRank(material, biome) == 2) _biome = EveryBiome;
        _shownMaterial = material;
        _showMaterial = true;
        _shownAt = Environment.TickCount64;
        if (!focus || !_g.Pad) return;
        UsePanel(s, PadPanel.Materials);
        _g.WantFocus($"D.material.{material}");
    }

    private static bool IsOnTab(PlannerClientConfig s, RoadMaterial m, MaterialFilter tab) => tab switch
    {
        MaterialFilter.Roads => m.IsRoadTerrain,
        MaterialFilter.Blocks => m.IsBuilding,
        MaterialFilter.Terrain => !m.IsBuilding && !m.IsRoadTerrain,
        MaterialFilter.Favorites => s.FavoriteMaterials.Contains(m.MaterialId),
        _ => true,
    };
}
