using Kiln;

namespace CityPlanner;

/// <summary>
/// The shopping list on the game screen: what the plan still needs, in Survival while the Planner Hammer is in hand, or always when it's pinned.
/// It's one of Kiln's HUD panels, so players can move, resize or hide it in Kiln's HUD editor.
/// </summary>
internal sealed partial class PlannerMode
{
    private const float ShopWidth = 350, ShopHeight = 590;
    private const float ShopPad = 16, ShopRow = 33, ShopNote = 20, ShopHead = 68;
    private const int ShopRows = 13;
    private const long ShopDoneMs = 10_000;

    private volatile ShoppingList? _shopping;
    private HudPanel? _shopPanel;
    private bool _shopShown;
    private long _pinToldAt;
    private volatile bool _shopDone; // the last thing was collected: the list says so for a moment, then it goes
    private long _shopDoneUntil;     // 0 until that was on the screen
    private long _menuClosedAt = long.MinValue / 2;

    public void OnShoppingList(ShoppingList list)
    {
        var missed = _shopping is { HasPlan: true, Blocks.Count: > 0 };
        if (list is not { HasPlan: true, Blocks.Count: 0 })
        {
            _shopDone = false;
        }
        // When it's the plan that was changed, the planner already showed that nothing is missing.
        else if (missed && _menu is not { IsOpen: true } && Environment.TickCount64 - Interlocked.Read(ref _menuClosedAt) > 2_000)
        {
            Interlocked.Exchange(ref _shopDoneUntil, 0);
            _shopDone = true;
            log.Info("shopping list: everything for the plan is there");
        }
        _shopping = list;
    }

    /// <summary>The server only counts without the hammer in hand when it knows that the list is pinned.</summary>
    private void TellPinned()
    {
        var pinned = config.Value is { ShowShoppingList: true, PinShoppingList: true };
        var now = Environment.TickCount64;
        if (_state is not { } state || state.Pinned == pinned || now - Interlocked.Read(ref _pinToldAt) < 2_000) return;
        Interlocked.Exchange(ref _pinToldAt, now);
        Client.Post(() => requestPin(new ShoppingPin(pinned)));
    }

    private void RegisterShoppingPanel()
    {
        if (!Hud.Available) return;
        // Below the game's health and stamina and right of its buffs.
        _shopPanel = Hud.Panel("shopping-list", new HudPanelOptions
        {
            Title = "City Planner shopping list", Width = ShopWidth, Height = ShopHeight, Units = HudPanelUnits.Canvas1080,
            Anchor = HudAnchor.TopLeft, OffsetX = 84, OffsetY = 270, PlayHudOnly = true, Preview = DrawShoppingSample,
        });
    }

    private bool WantsShoppingList(ShoppingList? list) =>
        list is { HasPlan: true } && (list.Blocks.Count > 0 || _shopDone) && _state is { Creative: false } &&
        config.Value.ShowShoppingList && (config.Value.PinShoppingList || HoldingHammer);

    /// <summary>What lies under the text: only here can the game's pictures of items be drawn outside a menu.</summary>
    public void DrawUnderShoppingList(RenderFrameEvent e)
    {
        if (_shopPanel is not { } panel) return;
        var list = _shopping;
        var show = WantsShoppingList(list) && InPlay && _menu is not { IsOpen: true } && !e.MenuOpen && !e.Capturing;
        if (show != _shopShown)
        {
            _shopShown = show;
            if (show) log.Info($"shopping list shown: {list!.Blocks.Count} blocks and {list.ToCraft.Count} things to craft them from are missing");
        }
        if (show && _shopDone) EndDone();
        panel.Visible = show;
        if (panel.IsArranging) list = SampleList();
        else if (!show || !panel.IsVisible) return;
        if (panel.Scale <= 0 || panel.Rect.Width <= 0) return;

        var (k, x, y) = (panel.Scale, panel.Rect.X, panel.Rect.Y);
        var rows = LayOut(list!);
        e.Draw.FillRect(x, y, x + ShopWidth * k, y + rows.Height * k, GameLook.Page.WithAlpha(205), 3 * k);
        e.Draw.Rect(x, y, x + ShopWidth * k, y + rows.Height * k, GameLook.FieldEdge.WithAlpha(190), 1, 3 * k);
        foreach (var (line, cy, _) in rows.Lines)
        {
            if (line.ItemId == 0 || Ui.ItemImage(new ItemId(line.ItemId)) is not { } icon) continue;
            float left = x + ShopPad * k, top = y + (cy - 14) * k;
            e.Draw.ImageTrimmed(icon, left, top, left + 28 * k, top + 28 * k);
        }
    }

    /// <summary>Counts from when it was first seen: the last thing may have been taken out of a chest, with the list hidden.</summary>
    private void EndDone()
    {
        var now = Environment.TickCount64;
        var until = Interlocked.Read(ref _shopDoneUntil);
        if (until == 0) Interlocked.Exchange(ref _shopDoneUntil, now + ShopDoneMs);
        else if (now > until) _shopDone = false;
    }

    public void DrawShoppingPanel(UiDraw ui)
    {
        if (_shopPanel is { IsVisible: true, IsArranging: false, Scale: > 0 } panel && _shopShown && _shopping is { } list)
            DrawShoppingList(ui, list, panel.Rect.X, panel.Rect.Y, panel.Scale);
    }

    private void DrawShoppingSample(UiDraw ui)
    {
        if (_shopPanel is { Scale: > 0 } panel) DrawShoppingList(ui, SampleList(), panel.Rect.X, panel.Rect.Y, panel.Scale);
    }

    /// <summary>Some blocks, for the player who moves the panel.</summary>
    private ShoppingList SampleList()
    {
        var blocks = _materials?.Where(m => m.IsBuilding).Take(5).Select(m => m.ItemId).ToList() ?? [];
        while (blocks.Count < 5) blocks.Add(0);
        return new ShoppingList(true, false, [.. blocks.Take(3).Select((b, i) => new ShoppingLine(b, 120 + 64 * i, 40 * i))],
            [.. blocks.Skip(3).Select((b, i) => new ShoppingLine(b, 90 - 30 * i, 24))]);
    }

    private sealed record ShoppingRows(List<(ShoppingLine Line, float Y, float NoteY)> Lines, float Height, float CraftHead, int Left, float LeftY, float SeenY);

    /// <summary>Where everything goes, in units from the top of the panel. When there is too much, the last ones are only counted.</summary>
    private static ShoppingRows LayOut(ShoppingList list)
    {
        var lines = new List<(ShoppingLine, float, float)>();
        int blocks = list.Blocks.Count, craft = list.ToCraft.Count;
        if (blocks + craft > ShopRows)
        {
            craft = Math.Min(craft, Math.Max(5, ShopRows - blocks));
            blocks = ShopRows - craft;
        }
        var y = ShopHead + 4;
        float craftHead = 0, leftY = 0, seenY = 0;
        void Add(ShoppingLine line)
        {
            lines.Add((line, y + ShopRow / 2, line.NotLearned ? y + ShopRow + 5 : 0));
            y += ShopRow + (line.NotLearned ? ShopNote : 0);
        }
        // Each note takes room that a line would have had.
        var room = (ShopRows - craft) * ShopRow;
        var shown = 0;
        foreach (var line in list.Blocks.Take(blocks))
        {
            room -= ShopRow + (line.NotLearned ? ShopNote : 0);
            if (room < 0) break;
            Add(line);
            shown++;
        }
        if (craft > 0)
        {
            craftHead = y + 20;
            y += 38;
            foreach (var line in list.ToCraft.Take(craft)) Add(line);
        }
        var left = list.Blocks.Count - shown + list.ToCraft.Count - craft;
        if (left > 0)
        {
            leftY = y + 12;
            y += 24;
        }
        if (list.Blocks.Count == 0) y += 30;
        if (list.AsLastSeen)
        {
            seenY = y + 13;
            y += 24;
        }
        return new ShoppingRows(lines, y + 12, craftHead, left, leftY, seenY);
    }

    private void DrawShoppingList(UiDraw ui, ShoppingList list, float px, float py, float k)
    {
        var g = _g;
        g.BeginHud(ui, k, log);
        using var font = ui.Font(UiFont.Game); // outside a menu it would be Kiln's own
        float x = px / k + ShopPad, y = py / k, w = ShopWidth - 2 * ShopPad;
        var rows = LayOut(list);
        g.Text("City Planner", x, y + 24, 20, GameLook.Ink, bold: true, maxW: w);
        g.Heading("Shopping list", x, y + ShopHead - 17, w);
        if (list.Blocks.Count == 0)
        {
            g.Icon(Icon.Check, x + 11, y + ShopHead + 17, 21, GameLook.Ok);
            g.Text("You have everything for the plan", x + 30, y + ShopHead + 17, 17.5f, GameLook.Ok, maxW: w - 30);
        }
        if (rows.CraftHead > 0) g.Heading("Materials required", x, y + rows.CraftHead, w);
        foreach (var (line, cy, noteY) in rows.Lines)
        {
            var need = g.Text($" / {line.Need:N0}", x + w, y + cy, 17.5f, GameLook.Ink, bold: true, align: 1);
            var have = g.Text($"{line.Have:N0}", x + w - need, y + cy, 17.5f, GameLook.Bad, bold: true, align: 1);
            g.Text(ItemName(line.ItemId), x + 36, y + cy, 17.5f, GameLook.Ink, maxW: w - 36 - need - have - 12);
            if (noteY > 0) g.Text("Recipe not learned", x + 36, y + noteY, 15.5f, GameLook.Warn);
        }
        if (rows.Left > 0) g.Text($"and {rows.Left} more", x + 36, y + rows.LeftY, 16.5f, GameLook.Muted);
        if (rows.SeenY > 0) g.Text("Chests as you last saw them", x, y + rows.SeenY, 15.5f, GameLook.Muted, maxW: w);
    }

    private static string ItemName(uint item) => item == 0 ? "Block" : _nameOf(item) ?? "Unknown item";

    private static Func<uint, string?> _nameOf = id => Items.DisplayName(new ItemId(id)); // the tests have no items
}
