# Ideas

## Implemented
- Curved roads (quadratic Bezier splines, Cities: Skylines style) with Shift cardinal lock and draggable handles.
- Curbs, sidewalks, and road edge trim via interactive Road Details cutaway editor + custom material presets.
- Canals & quay walls via Canal Details cutaway editor, flat waterline, `Kiln.Water` fill, and single-click Undo.
- Building plots (Rectangle & Polygon) with terracing elevation offset, perimeter wall cutaway editor, entrance gates, and custom presets.
- Standing tree trunk markers on the topographic map (`Trees: ON / OFF`) and fixed-column hover telemetry with full material names.

## Open Ideas
- **Right-side Map Options / Layers panel (Cities: Skylines / SimCity style):** Move map display toggles (`Grid`, `Grid Size`, `Contours`, `Trees`, zoom/fit/refresh) and biome/base overlays (`Landmarks`: Flame Altar, workstations, chests, beds; `Rocks & Ruins`; `Crops & Gardens`; `Ore Veins`; `Hazards`: lava, shroud lava, steep cliffs; `Slope / Elevation Heatmaps`) into a dedicated collapsible panel on the far right so the main left sidebar stays focused on planning tools.
- **Modify already-placed roads, canals, and plots:** Persist built plan geometry in world data so players can select an already-built road, canal, or plot on the map and tweak its nodes/location/style later. Needs investigation into safe interaction when the player manually builds or edits blocks in-game between City Planner edits (e.g., compare-and-restore / preserving player-modified voxels).
- **Road & canal decorations (along splines):** Automatically place real game props (streetlights, benches, bollards, signposts, canal railings, mooring posts) spaced along planned road or canal splines.
- **Prop fences & gates on plot perimeters:** Support real placeable game fence/gate props around plot edges in addition to voxel perimeter walls.
- **City decorations & stamps:** Trees, planters, circular plazas, fountains, and props placed directly from the planner screen.
- **Unified popup/toast style across all mods:** Settle on one cohesive visual style for notifications and popups and apply it consistently across every mod.
- **Optional outside-base building:** Build roads/canals/plots outside Flame Altar zones via Kiln save regions.
- **Optional live 3D bird's-eye camera mode (`Kiln.Camera`):** Toggle between the top-down topographic map and a real overhead 3D camera.

