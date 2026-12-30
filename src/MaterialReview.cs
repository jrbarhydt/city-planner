namespace CityPlanner;

/// <summary>For going through the materials of the styles: a filter by biome in the material list. It is only there while
/// review/biomes.txt lies in the mod's folder. Deploy copies that file, and a release leaves it out.</summary>
internal sealed partial class PlannerMode
{
    public const string ReviewFile = "review/biomes.txt";

    private const string EveryBiome = "", OfTheVariant = "variant", NoBiome = "None", SuitsAll = "all";

    // The names take less room than the game's.
    private static readonly (string Biome, string Label)[] BiomeTabs =
    [
        (EveryBiome, "ALL"), (OfTheVariant, "VARIANT'S"), ("Springlands", "SPRINGLANDS"), ("Revelwood", "REVELWOOD"), ("Blackmire", "BLACKMIRE"),
        ("Nomad Highlands", "HIGHLANDS"), ("Kindlewastes", "KINDLEWASTES"), ("Albaneve Summits", "ALBANEVE"), ("Veilwater Basin", "VEILWATER"),
        ("Cinder's Cradle", "CINDER'S"),
    ];

    private volatile Dictionary<string, string[]>? _blockBiomes; // by a block's English name: its own biome, then others that it suits
    private string _biome = EveryBiome;

    /// <summary>How much higher the panel with the materials is for it.</summary>
    private float BiomeRowH => _blockBiomes is null ? 0 : 34;

    /// <summary>Lines like "Moss = Albaneve Summits, all".</summary>
    public void LoadReview(string text)
    {
        var read = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (line[0] != '#' && line.Split('=', 2, StringSplitOptions.TrimEntries) is [var block, var biomes])
                read[block] = biomes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (read.Count == 0) return;
        _blockBiomes = read;
        log.Info($"material review: a filter by biome for {read.Count} blocks");
    }

    private string[] BiomesOf(byte material) =>
        _blockBiomes is { } known && StyleBlocks.NameOf(FindMaterialItemId(material)) is { } name && known.TryGetValue(name, out var biomes) ? biomes : [NoBiome];

    /// <summary>What the material list is of now: a biome, or "" for all.</summary>
    private string BiomeShown(PlannerClientConfig s) => _blockBiomes is null ? EveryBiome : _biome == OfTheVariant ? BiomeInHand(s) : _biome;

    /// <summary>The biome of the variant in hand, or "" when it is one of the style's own.</summary>
    private string BiomeInHand(PlannerClientConfig s)
    {
        var tool = EditTool(s);
        if (StyleBehind(s, tool, ActiveName(s, tool)) is not { } from) return EveryBiome;
        var variant = from.Variant.IsSame && EdgeInHand(s) is { } edge ? edge.Variant : from.Variant;
        return variant.IsBiome ? variant.Name : EveryBiome;
    }

    /// <summary>0 when a block belongs to the biome, 1 when it suits it, and 2 when it is only for others.</summary>
    private int BiomeRank(byte material, string biome) =>
        BiomesOf(material) is var known && known[0] == biome ? 0 : known.Contains(biome) || known.Contains(SuitsAll) ? 1 : 2;

    private void OwnFirst(List<RoadMaterial> list, string biome)
    {
        List<RoadMaterial> inOrder = [.. list.OrderBy(m => BiomeRank(m.MaterialId, biome))];
        list.Clear();
        list.AddRange(inOrder);
    }

    /// <summary>A block's name, and its biomes while there is a filter for them.</summary>
    /// <summary>The name of the material drawn last, and its biomes while those are gone through.</summary>
    private void TellMaterial(byte material)
    {
        if (_blockBiomes is null) _g.Tooltip(ResolveMaterialName(material));
        else _g.Tooltip(string.Join(", ", BiomesOf(material).Select(b => b == SuitsAll ? "Suits all" : b == NoBiome ? "No biome" : b)), title: ResolveMaterialName(material));
    }

    private void DrawBiomeRow(PlannerClientConfig s, float x, float y, float w)
    {
        var g = _g;
        var shown = BiomeShown(s);
        var names = BiomeTabs.Sum(t => g.Measure(t.Label, 14.5f, bold: true));
        var pad = Math.Min(24, (w - names) / BiomeTabs.Length);
        foreach (var (biome, label) in BiomeTabs)
        {
            var tw = g.Measure(label, 14.5f, bold: true) + pad;
            var hit = g.Hit($"D.biome.{label}", x, y, tw, 30);
            var on = _biome == biome;
            g.Text(label, x + tw / 2, y + 14, 14.5f, on ? GameLook.Ink : shown == biome && shown.Length > 0 ? GameLook.Gold : hit.Hovered ? GameLook.Sub : GameLook.Muted, bold: true, align: 0.5f);
            if (on) g.Rect(x + pad / 2 - 4, y + 27, tw - pad + 8, 3, GameLook.TabRule);
            if (hit.Focused) g.FocusRing(x + 1, y, tw - 2, 30);
            if (hit.Clicked) _biome = biome;
            x += tw;
        }
    }
}
