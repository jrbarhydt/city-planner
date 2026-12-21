using Kiln;

namespace CityPlanner;

/// <summary>
/// The Planner Hammer: a copy of the Construction Hammer crafted at the Workbench. While it is in hand, Tab (LT on a
/// controller) opens the City Planner menu instead of the game's building mode. Its custom icon is registered at boot
/// via assets/assets.json under <see cref="ItemGuid"/>.
/// </summary>
internal static class PlannerHammer
{
    public const string HammerItem = "Tool_Quickbuilder_Hammer";
    public const string ItemName = "CityPlanner_PlannerHammer";
    public const string RecipeName = "CityPlanner_PlannerHammer_Recipe";

    // Fixed forever: saves and assets/assets.json keep these GUIDs.
    private static readonly Guid ItemGuid = Guid.Parse("8d3f6c41-9b2a-4e87-a154-3f62c8d04e72");
    private static readonly Guid RecipeGuid = Guid.Parse("4e7a19b5-2c83-4d6f-9b12-7a48e0c53f19");
    private const string ModelGuid = "c06c8fe1-f120-4aac-b41d-3603f96eca24";
    private const string VisualGuid = "3e056f56-7808-4a16-b335-b09b711b4191";

    public static uint Id { get; private set; }

    private const string DisplayName = "Planner Hammer";
    private const string Caption = "City";
    private const string TabHint = "Open City Planner";
    private const string Description =
        "<b>Hammer of the Architect:</b> A Flame-touched hammer that surveys your Flame Altar's lands from above.\n\n" +
        "Hold it inside a base and press <b>Tab</b> to open a <b>top-down topographic map</b>, pick a road material, " +
        "and build roads across your settlement.";

    public static bool Is(uint item) => item != 0 && item == Id;

    public static void Define(Logger log)
    {
        try
        {
            var item = NewContent.Register(new ItemDefinition
            {
                Guid = ItemGuid,
                Name = ItemName,
                BaseOn = HammerItem,
                DisplayName = DisplayName,
                Description = Description,
                Refs = new Dictionary<string, string>
                {
                    ["equipment.visualEntity"] = VisualGuid,
                    ["equipment.equipmentEntityModelSetup.model"] = ModelGuid,
                    ["iconModel"] = ModelGuid,
                },
                Texts = new Dictionary<string, ItemTexts>
                {
                    ["en"] = new() { Name = DisplayName, Caption = Caption, Description = Description, TertiaryAction = TabHint },
                },
            });
            Id = item.Id;
            log.Info($"planner hammer: {item.Name} id {Id:x8}, {item.State}{(item.Problem is { } p ? $" ({p})" : "")}");

            var recipe = NewContent.Register(new RecipeDefinition
            {
                Guid = RecipeGuid,
                Name = RecipeName,
                Station = StationKind.Workbench.Workshop,
                Inputs = [("Material_T1_Wood_Logs", 5), ("Material_T1_Metal_Scraps", 2)],
                Outputs = [(ItemName, 1)],
                Unlock = RecipeUnlock.Always,
            });
            log.Info($"planner hammer recipe: {recipe.Name} at {StationKind.Workbench.Workshop}, {recipe.State}{(recipe.Problem is { } q ? $" ({q})" : "")}");
        }
        catch (Exception e)
        {
            log.Warn($"planner hammer: failed to register ({e.GetType().Name}: {e.Message})");
        }
    }
}
