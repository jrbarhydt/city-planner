# Ideas

An idea starts under Open Ideas. Once it's chosen it moves to To Do, with what the first version does and what has to be found out. When it's built and has been played, it goes to Implemented.

## To Do
- **Interiors of plots:** A plot is a style (its edge) with a variant, and an interior (what lies inside) with a variant of its own.
  - *The split* (built and tried out): Plain, Flower Border and the three ponds can go into every plot style. "Same as Style" takes the plot's materials. The style "Plain" has no edge, and the ponds that were styles before are now that style with a pond in it.
  - *The interior designer* (built and played): the page Interior, where an interior is made of pieces that fit themselves to the plot: paths to the gates, in a cross or in a ring, borders, beds, crop rows, water, raised beds, graves, a plaza and a building site. Gardens, water, farms, a graveyard and a square come with it. What is made there is saved as an interior.
  - *Covered buildings and pergolas* (built and played): a flat roof, a gable roof, a vault or a pagoda, on posts, arches or walls, that other pieces can lie under, and beams with leaves over the paths. With them come Pergola Walk, Pagoda Garden, Water Pavilion, Vaulted Bathhouse, Mausoleum and Covered Market, and the Farmyard has a barn and the Churchyard a chapel.
  - *Then, a brush* for what the pieces can't do, by hand on one plot.
  - *Later:* a floor that isn't leveled ("Natural Ground"), and trees.
- **Material review:** Go through the materials of every road, canal, bridge, plot and interior in the game, by hand: the variants that are a style's own and the biome ones. What isn't right gets changed in the styles afterwards.
  - *A list of materials for each biome* (made): a page with every block under its biome, the styles and parts that use it now, and the ones that nothing uses yet. Which block belongs where is in `review/biomes.txt`, to be changed by hand.
  - *A second page with every build* (made): a picture of each variant with the blocks of its parts, where other blocks can be chosen, those of its biome first.
  - *A filter by biome in the material list* (built, temporary): it is there while `review/biomes.txt` lies in the mod's folder. A release leaves that file out. After the review the filter and the file can go.
  - *Known so far:* the game gives all but one of the 131 blocks a tier from 1 to 7: Springlands, then Revelwood and Blackmire together, Nomad Highlands, Kindlewastes, Albaneve Summits, Veilwater Basin and Cinder's Cradle. The two in one tier have to be told apart by hand, and so do the blocks that suit more than one biome.
- **Terrain tool:** Shapes the ground itself, next to Roads, Canals, Bridges and Plots. Everything is a plan first, with a cost and undo like the rest.
  - *Built, to be played:* brushes to raise and lower, level (to a height picked from the map, stepped, or the build level, also only digging or only filling), smooth and restore, with a size, an edge from soft to hard, and round or square. Dug and filled ground in two colors, how much of each, what it costs, a step back for each stroke. Both layouts with a switch, and the controller.
  - *Still missing from the first version:* the even slope between two points, leveling an area with "Balanced", the cross-section at the pointer, and typing a height. The plan isn't kept with the world yet, and trees on shaped ground aren't looked after.
  - *First version:* brushes to raise and lower, level to a height (typed, picked from the map or the build level, also only digging or only filling), smooth, and an even slope between two points that says how steep it is. A size and an edge from soft to hard, and one stroke is one step, however long the button is held. Also: level a whole area, where "Balanced" finds the height at which digging gives as much as filling needs, and a brush that restores the ground.
  - *While shaping:* dug and filled ground in two colors on the map, how much of each, a cross-section at the pointer, contour lines, and a step back for each stroke. Buildings and what is locked stay as they are.
  - *Where the tools are:* two layouts to compare in the game, with a switch: in the left panel like the other tools, or in a bar on the map as in Cities: Skylines.
  - *Survival:* as with everything else, filled ground costs its material, digging costs nothing and gives nothing, and Undo gives back what was paid.
  - *3D view:* it may be of little use for ground. To be seen in the game, and it can go for this tool.
  - *Then, paint the ground:* grass, gravel, dirt, sand or moss with a brush, without changing its height, also as a mix of two or three. There are many materials, so it gets a sidebar with the list, saved mixes and what else makes it quick. Trees and bushes become part of it later.
  - *Then, water:* fill a hollow (click a low place, slide the water level while the map shows the shoreline and where it would run out), and draw a stream that winds downhill with the uneven edge that ponds have.
  - *Later:* terraces, cliffs and retaining walls, islands and beaches, a natural roughness, ground that fits itself to a road or plot, and a small fall in a stream.
  - *Not wanted:* copying a hill to another place.
  - *To find out:* how large an area can be shaped at once without a pause (the log says how long each build took), what happens to trees and props on the ground, how smooth slopes look, how it looks in Survival where natural ground without an item is filled with the payable ground below it, or dirt, and whether water stays in a sloping stream. It could take in the ideas "Build level, what is left of it", "Dry retaining walls" and "Forest & foliage brush".
  - *What people use in city builders (December 2026):* Cities: Skylines: Extra Landscaping Tools has 2.4 million subscribers (brushes for terrain, water and trees) and Surface Painter 1.2 million, far more than mods that only do water, tides or rain. In Cities: Skylines II, Water Features (streams and lakes with a chosen water level) is among the well-known ones. Citystate Metropolis: Lake It (fill a hollow, with a preview of the shoreline and a water level) has the most subscribers of its water mods, and contour lines have a mod of their own. So: brushes and painting first, then filling a hollow, then streams.
- **Find a route:** Click where a road starts and ends, and get a curved road that goes around buildings, water and steep ground, to change by hand afterwards. The map already knows heights, buildings and water.
  - *To find out:* how much of a detour is worth a gentler slope. Maybe a choice between short and gentle.

### Only if a test looks good
- **Walk through the plan:** See the plan in the world as see-through shapes while walking around with the Planner Hammer, before it is built (`Render.CreateFaces` in Kiln, which hides what is behind walls and hills). First a quick test with the outer faces of one planned road, to see whether it looks good and stays smooth. If it doesn't, it goes: Build and Undo already do nearly the same.

## Implemented
- Curved roads (quadratic Bezier splines, Cities: Skylines style) with Shift cardinal lock and draggable handles.
- Curbs, sidewalks, and road edge trim via interactive Road Details cutaway editor + custom material presets.
- Canals & quay walls via Canal Details cutaway editor, flat waterline, `Kiln.Water` fill, and single-click Undo.
- Building plots (Rectangle & Polygon) with terracing elevation offset, perimeter wall cutaway editor, entrance gates, and custom presets.
- Standing tree trunk markers on the topographic map (`Trees: ON / OFF`) and fixed-column hover telemetry with full material names.
- Right-side Map Options / Layers panel (Cities: Skylines / SimCity style) with Topographic / Slope / Elevation / Resources info views, Hazards, Landmarks, Crops, Obstacles, Trees, Grid, Contours, and Network layers.
- Bridges tool with Bridge Details cutaway + 2D side-profile preview, walkable arch slopes, grounded spaced piers, and Auto-Bridge 3-way road splitting (`Road -> Bridge -> Road`) over canals, water, and optional ravines.
- Multi-style unified blueprints, cross-style intersections, and persistent Network editing (click built or planned edges to adjust width live, drag nodes, restyle & rebuild, or remove/Delete with terrain restoration and water clearing).
- Built-in styles gone over: wider bridges, and 29 more roads, canals, bridges and plots, some with walls of roof tiles without a cap.
- Styles and variants: a style is the shape, a variant its set of materials, with a few of its own and one for each biome. Each has its own list, from narrow to wide, and saving tells a new variant from a new style.
- Names for parts: the pencil next to a part's name in its right-click menu.
- A saved style keeps the variants of the style it was made from, without the one that was changed.
- Other names for saved styles and variants (the pencil in their lists), also for what is built with them already, and favorite variants.
- Height for roads, canals and bridges in the main menu, as plots have it, with ramps at the ends of a road.
- Shopping list: in Survival, what the plan still needs, how many are there and what the missing blocks are crafted from, while the Planner Hammer is in hand or always when it's pinned, under the plan's materials or in the settings. Plans that aren't built yet are kept with the world, one for each base.
- Building in parts: a plan is built as far as the materials reach, and the rest stays a plan. Roads, canals and bridges from their first point on, plots whole or not at all. Each part has its own undo, which brings its plan back.
- Ponds: a free shape becomes a pond with sloping shores, a depth, a water level and an edge from smooth to wild. On a slope the lowest point of the shore sets the water level. Any ground holds the water.
- Select tool: click anywhere on what is built or planned, click again for what lies below it, right-click for a list, and a padlock that keeps something from being changed, deleted or undone. The drawing tools only draw.
- Arcades: any part of a road, canal or bridge can go on posts or arches at even distances, with a post at each end, corner and crossing. Styles: Pergola Walk, Arcade Street, Arcade Quay and Covered Bridge, and an Arcade button on the Details page.
- Cloisters: a covered walk around the inside of a plot, open to the garden in the middle. Any plot style can have one (Covered Walk on the Details page), on posts or arches, with a sloped or flat roof or beams with leaves. Styles: Cloister and Vine Cloister.
- Live 3D bird's-eye view (`Kiln.Camera`) with planning, Info Views and the snap grid drawn over the real base.
- Hover texts in a narrow box of the mod's own: beside a row, with its name, a short text, a line for each choice, and what stops the value; under or above a button, with its key.

## Open Ideas
- **A road through a plot in the same plan:** Built one after another, a road cuts the walls and hedges that it runs through. Planned together, they stay standing across the road. The roofs of covered buildings make room already.
- **More for building in parts:** Choose what is built first, and an undo that brings the plan back after any build, not only after a part.
- **Closing a crossing:** When one of two crossing roads is deleted, the other keeps the opening in its curbs and sidewalks until it is changed and built again. Offer to close it, or close it at once.
- **Things that are built keep each other whole:** Two cases still cut into what is there. A plot that is changed goes over the roads and bridges that run across it; they come back only when they are built again, also when they are locked. A canal that is dug under a finished low bridge cuts the bridge's deck. Layers (below) would solve both.
- **Layers:** What is built last lies on top. Each built road, canal, bridge and plot would keep its place in that order when it is changed, and the list that a right-click with the Select tool opens gets Bring to Front and Send to Back: a road over a plot, or the plot over the road.
- **Pools that touch:** Each pool takes its height from the ground around it, so where the paths of two pools on a slope overlap, one cuts into the other. Pools that touch could share one height and one path.
- **Height for a single point:** Raise or lower one point of a road, so that a road can climb where the player wants it to.
- **3D preview under roofs:** The map only knows the highest surface, so the 3D preview of a road under a roof is drawn on top of the roof and in red, even though it builds correctly on the ground. Send the ground height to the preview too.
- **More in the right-click menu of a part:** swap a material in the whole style at once, copy the look of one part to another, and lock a part so it can't be moved by accident.
- **City walls:** A high, thick wall with a path on top that is drawn like a road, where streets that cross it get a gate of their own width. As a road style it doesn't work: the wall and the street cut into each other.
- **Posts with a material of their own:** Posts on a plot take the material of its wall. Stone posts between walls of roof tiles would look good.
- **Connecting canals at different elevations (sluice / weir / lock / waterfall):** Test how Enshrouded's simulated water behaves when joining two canals at different heights, and explore building a clean transition piece — such as a stepped weir, sluice gate, canal lock, or cascading waterfall drop — without draining the upper canal dry.
- **Road & canal decorations (along splines) — Design & Visualization Notes:**
  - *Kiln capabilities verified:* Kiln has no offscreen 3D prop-model viewport (`UiCharacterPreview` is characters only, `RenderTexture` captures the main scene), **but** we have exact 3D prop footprints & heights before placement (`Content.ItemData` `equipment.placementAABBmin/max` / `Build.CheckPlacement`), crisp in-game item icons (`Ui.ItemImage`), `Build.PlaceProp` joined to `BuildTransaction` for single-click Undo, and optional in-world depth-tested `WorldFaceBatch` ghosts.
  - *Prop Loadout Designer UI (dual 2D view):*
    - **Top-down Sample Street / T-Intersection canvas:** Renders a ~20 m sample stretch (with a toggle between *Straight* and *T-Intersection* preview) of the active road/canal cross-section on a 0.5 m grid. Each prop renders at its real `W × D` footprint with its game icon and a facing arrow, repeated at the chosen spacing. Players can drag props directly to tweak lateral offset (curb, sidewalk, median, quay edge), phase/stagger offset, facing (`0°/90°/180°/270°` relative to spline tangent), side (`Left / Right / Both / Alternating / Corners`), and intersection clearance.
    - **Cross-section elevation preview:** Shows each prop's real `H` height silhouette + icon standing on top of the cutaway curb/sidewalk/quay so vertical scale and placement are obvious before building.
    - **Map spline preview:** Shows exact computed prop markers along planned roads/canals on the main map before clicking Build.
    - **Reusable Prop Loadouts:** Save, load, delete, and share named prop loadouts (e.g., *Lantern Avenue*, *Market Promenade*, *Harbor Mooring Quay*) independently from road/canal geometry presets so any road/canal can be paired with any prop loadout.
- **Prop fences & gates on plot perimeters:** Support real placeable game fence/railing/gate props around plot edges in addition to voxel perimeter walls (using exact prop widths from `placementAABB` for clean edge tiling and gate centering).
- **City decorations & stamps:** Trees, planters, fountains, and props placed directly from the planner screen.
- **Plazas & roundabouts:** One-click circular or rectangular paved plazas and roundabouts (with optional center island, curb trim, and auto-connecting road spokes).
- **Parallel roads & canals:** Draw one spline and automatically lay a parallel road, promenade, or twin canal at a configurable lateral offset.
- **Marquee select, move, rotate & duplicate (Move It style):** Box-select multiple planned or built roads, canals, bridges, and plots to reposition, rotate, or stamp copies of whole blocks/courtyards.
- **Build level, what is left of it:** The build level itself is there (one elevation for everything new, and for what is planned). Still open: tint the map where the ground lies above or below it, so that you see what will be dug and what filled.
- **More for ponds:** An island, a pond joined to a canal, and a pond as the middle of a cloister garden.
- **Forest & foliage brush:** Paint natural clusters of trees, saplings, bushes, and flower beds with configurable density, radius, and mix — plus a brush to clear foliage from build sites.
- **Building plots snapped along roads or canals:** Snap and/or auto-subdivide rows of equal-sized building plots directly along road or canal edges, with entrance gates automatically placed on the street/quay side.
- **Auto-staircase for steep roads:** Option to automatically convert steep road segments above walkable slope into stepped grand staircases with side curbs/balustrades.
- **Dry retaining walls (terraced hillside quays):** Single-sided stone retaining walls along hillside edges (separate from water canals) to support tiered hillside terraces cleanly.
- **Unified popup/toast style across all mods:** Settle on one cohesive visual style for notifications and popups and apply it consistently across every mod.
- **Build anywhere:** An option to build roads, canals, bridges and plots anywhere in the world, not only inside a Flame Altar's zone. It is possible, but may need other things first.
  - *To find out:* how Kiln handles a mod that does this (Kiln's save regions may be the way), whether it needs Creative Mode, and what else has to be in place.

### Added 24 December 2026
- **Worn and mixed materials:** Give a part two or three materials that are scattered through it, such as cobble with some mossy or cracked stones, with a slider for how much of each. Also as variants of the built-in styles ("Old Cobble").
- **Tunnels:** When a road goes through a hill, keep the hill and build a lined tunnel with a portal at each end, instead of cutting it open to the sky.
- **Repair:** Put back the missing blocks of a built road, canal, bridge or plot with one click, and pay only for those. It could also close the opening that a deleted crossing leaves.
- **Street blocks:** Drag a rectangle over the map and get a whole grid of streets with plots between them, in the styles that are chosen. Goes well with plots that snap along roads.
- **Pick a material from the world:** Point at anything on the map or in the 3D view and use its material for the selected part.

### Added 31 December 2026
- **Overwriting defaults:** A player can overwrite a built-in style or variant with their own version. The built-in one isn't really overwritten: their variation is only shown in its place, so it can be brought back at any time.
