# City Planner

Plan and build roads, canals, bridges, plots and ponds in your Enshrouded bases, from a map seen from above or in 3D. A mod for [Kiln](https://github.com/frostdev-ops/kiln).

It is still being made: there is no version to download yet.

## Features

- **Planner Hammer:** Crafted at the Workbench (5 Wood Logs, 2 Metal Scraps). Holding it lets `Tab` (`LT` on controller) open the City Planner screen instead of normal build mode.
- **Top-down topographic map:** Shaded relief with toggleable 2 m / 10 m contour lines, existing roads, buildings, water, Flame Altar boundary, and your live position/heading.
- **3D view:** Switch the map to a live bird's-eye camera over your base (`M`, or `3D View` above the map). Plan, drag and build in it just like on the 2D map.
- **Map navigation & grid:** Zoom (`100%` fit-to-base up to `1200%`), pan with `WASD` or right/middle-drag, and snap to `0.5 m`, `1 m`, `2 m`, `4 m`, or `8 m` grids (`0.5 m` = 1 voxel block).
- **Interactive road planning:** Place connected road chains (and intersecting branches), click-and-hold any waypoint node to drag it live, adjust width (`1–14 m`), and choose how it lies on the ground: **Slope** (even between its points, with embankments and 3 m headroom cuts), **Contour** (along the ground) or **Flat** (one elevation over its whole length: the build level, or as high as where it starts).
- **Terrain:** Shape the ground with a brush: raise or lower it, level it to a height, smooth it, or take back what is planned there. Set how large the brush is and how soft its edge. **Slope** makes an even slope between two points and tells you how steep it is. **Area** levels a whole rectangle or polygon, and **Balanced** finds the height where you dig as much as you fill. A cross-section shows the ground at the pointer, before and after. The map shows in orange where ground is filled and in blue where it is dug, with the amounts and the materials in the plan, and nothing changes until you build. Buildings and what the planner built stay as they are. In Survival, filled ground costs its material, and digging costs nothing and gives nothing. **Large Map View** moves the brush's options onto the map, which gets wider.
- **Select and lock:** The drawing tools always draw, also inside a plot or on a road. The Select tool changes what is there: click anywhere on a road, canal, bridge or plot to select the one on top, and click again for the one below it. A right-click lists all that is there. The pencil next to a name, there or at the left while you edit it, gives a piece your own name. The map shows it along the road, and leaves out names that have no room until you zoom in; the Names layer turns the names on and off. The padlock on something built locks it: clicks go through it, and it can't be changed, deleted or undone until you unlock it.
- **Styles and variants:** A style is the shape: 13 roads, 9 canals, 10 bridges and 18 plots, from a garden path to a royal way, with hedges, flower beds, glowing curbs and walls of roof tiles. A variant is what it's made of: every style has a few of its own, like Cobble or Brick, and one for each of the eight biomes. Pick each from its own list, or go through them with the arrows. The built-in roads, canals and bridges go from narrow to wide, and the plots by what is around them: open ones, gardens, walls, cloisters, castles and temples. In Survival they use the blocks you have learned.
- **Height:** Raise or lower a road, canal, bridge or plot in the main menu. Raised and sunken roads lead down or up to the ground at their ends by themselves, or stay level to go on from there, and roads that cross meet at the same height.
- **Build level:** On hilly ground, build everything new at one elevation (`L`, or the button under the map): click the ground or a road, canal, bridge or plot to take its elevation, and change it by half metres. A gold line on the map shows where the ground has it. Hills are cut open and hollows are filled up to it, and Height counts from there. A road's ends lead to the ground, unless its Ground is Flat. In the Select tool a right-click brings one piece, or all your plans, to an elevation or back to the ground.
- **Plots:** Level, raised or lowered building plots with walls, several gates, posts, a moat with rounded or square corners, and stairs or a ramp inside or outside.
- **Cloisters:** Any plot can have a covered walk around the inside, open to the garden in the middle: add it on the Details page, or pick the style Cloister or Vine Cloister. It stands on posts or arches, under a sloped or a flat roof or under beams with leaves, as wide and high as you set.
- **Interiors:** What lies inside a plot is a choice of its own, with its own variants: gardens, ponds and pools, a pagoda, a bathhouse, a covered market, a kitchen garden, a farmyard with a barn, a graveyard, a square with a fountain, or a plain floor. Every plot can have any of them, they fit themselves to its size and shape, and "Same as Style" gives it the materials of the plot around it. On the plot style "Plain", which has nothing around it, the interior is all there is.
- **Arcades, pergolas and covered bridges:** Any part of a road, canal or bridge can be solid, stand on posts, or have arches, at the distance you set. There is always a post at the ends, at corners and beside crossings. On the Details page, "Arcade" puts arches and a roof over the sidewalk of any road or quay, and a small picture shows it from the side.
- **Ponds:** Interiors of the Plots tool: a natural pond, a garden pond or a bathing pool. Draw a rectangle or any other shape in the style "Plain", and it becomes a pond with rounded, sloping shores, or a pool with straight edges. In any other plot style the pond lies inside the plot, with as much room around it as you set. Set how high the water stands, how deep it is (from 0.5 m), how wide its shore is, down to 0 for upright walls, and how uneven a rounded edge is, from a smooth pool to a wild pond. The details page shows it from above. A pool with straight edges or upright walls lies level all the way around, like a plot; around other ponds the edge follows the ground, and the lowest point of the shore sets the water level. You can also draw one inside a plot that is there already. A pond needs some ground between it and other ponds, canals and moats.
- **Interior page:** Change what lies inside a plot, or make it from scratch, seen from above. It is made of pieces: paths, borders, beds, crop rows, water, graves, a plaza, covered buildings, a pergola over the paths, a place for a house. A covered building has a flat roof, a gable roof, a vault or the roofs of a pagoda, on posts, arches or walls, and other pieces can lie under it, like a pool. Click one to choose it, drag it to another side or drag its edge to make it larger, change its settings and materials on the right and below, and save it as an interior of your own. You see it on the plot that you are changing, or on plots of other sizes and shapes, and it says what found no room there.
- **Details page:** Change the parts, sizes and materials of a road, canal, bridge or plot in a cross-section, and save it. When only materials are changed it becomes a variant of that style, otherwise a style of your own, which keeps the other variants of the style you made it from. The materials you used last and your favorites are one click away, also by right-clicking a part.
- **Materials & crafting:** Supports both terrain road blocks and building blocks, with a search box and Survival recipe filtering (only learned recipes in Survival; all blocks in Creative). Automatically checks Bag → Base Magic Chests → other bases' Magic Chests (`OtherBases`), and can **Craft & Build** missing road blocks on the spot from raw ingredients.
- **Shopping list:** In Survival, while you hold the Planner Hammer, a list on the screen shows which materials your plan still needs, terrain included, how many you have, and what the missing blocks are crafted from. It goes with you when you leave the base to find them, and goes away once you have everything. Turn on **Pin Shopping List** under the plan's materials (or in the settings) to keep it on the screen without the hammer too.
- **Building in parts:** When your materials don't reach for the whole plan, you can build as far as they do: the button says how much that is, like "Build 40 of 120 m", and a mark on the map shows where it ends. Roads, canals and bridges are built from their first point on, plots whole. The rest stays planned, and the shopping list then shows what is still missing for it. A canal gets its water with its last part.
- **Plans are kept:** A plan that isn't built yet, terrain too, is saved with the world, one for each base, and is back on the map when you open the planner there again.
- **Safe building & Undo:** Existing player buildings are highlighted and preserved automatically. Blocks that are buried where you plan something stay too, and everything above them is built as planned. Where one would show in the new floor or under the water, the floor takes its place, and it comes back when you undo or delete the build. A raised bed or a roof garden keeps its soil. The map marks the ones that stay in sight red. Every build is one atomic session undo entry, each part of a plan too. Undo gives the materials back (`GiveBackToChests`), but not for blocks that were dug out or changed since. Without room for them in your bag and chests it waits until there is, so nothing gets lost.
- **Controller support:** Everything works with a controller: step through the panels, choose tools on a wheel, draw and move roads with the stick, with the buttons shown at the bottom.

## Controls

- **Keyboard & Mouse:**
  - `Tab` (while holding Planner Hammer): open / close menu
  - `Esc`: close the menu (an open list closes first)
  - Left-click map: place waypoint
  - Left-click a waypoint while drawing a line: connect the line to it
  - Left-click & hold on a waypoint: drag node (with the Plots tool, hold inside a planned plot to move all of it)
  - `T`: Select, and back to the drawing tool
  - Terrain: hold the left button and move to shape the ground, let go to end the stroke · `Shift`: lower instead of raise · Right-click with Level: take the height there · `Ctrl` + Mouse wheel: brush size · `Z`: undo the last stroke · `Esc`: give up the one you are drawing
  - Terrain, Slope and Area: click each point, or drag from the first to the last · Right-click: close a polygon · `Shift`: straight, or a square · `Ctrl` + Mouse wheel: width of the slope, or of the bank around an area · `Z`: take the last point back · Click a height or size to type it
  - `L`: Build level, then click the ground or a piece to take its elevation; `L` again turns it off
  - Select: left-click a road, canal, bridge or plot: select it, click again: what is below it · Right-click: list all that is there, to select, rename or lock it · Hold inside the selected plot to move it
  - `Alt` + Left-click: select while you draw
  - `Del`: delete what is selected · Padlock next to it: lock it, or unlock it
  - On a plot's outline: click `+` to add a gate, drag a gate along the wall or to another side, right-click it to remove it
  - Right-click map: finish current road chain; what you drew stays selected, and another right-click lets go of it
  - `Space`: build the plan
  - `WASD` or Right/Middle-drag: pan map
  - Mouse wheel: zoom around cursor
  - `Z` / `Backspace`: undo last waypoint · `C`: clear plan (`Z` brings it back) · `Ctrl` + `Z`: the same, and with nothing left to take back, or right after a part of a plan was built, it undoes the last build · `G`: toggle grid · `R`: refresh map
  - `H`: fullscreen map, and back; with Terrain first the Large Map View · `O`: Map Options · `E`: Details, with a plot on to its Interior, and back to the map · `V`: straight or curved lines
- **Details page (keyboard & mouse):**
  - Drag a part, or its edge, to move or resize it · Right-drag: move the picture · Mouse wheel: zoom
  - Right-click a part: rename it with the pencil next to its name, give it a material of this style, a recent one or a favorite, duplicate or copy it, move it to the front or back, reset it to how the style had it, or delete it · Right-click an empty spot: add or paste a part there
  - `Ctrl` + `C` / `Ctrl` + `V`: copy the selected parts and paste them where the mouse is, also into another style
  - Double-click a part or a material above the list: show that material in the list
  - `Shift` + Click: select several parts, to move, duplicate, reset, delete or give a material to all of them at once
  - Click the star on a style, variant or material, or press `F` with the mouse on it: make it a favorite (also in the Style and Variant lists)
  - Click the pencil next to one of your own in the Style or Variant list: give it another name
  - `Del`: delete the selected parts · `Z` / `Backspace`: undo · `E`: on to the Interior of a plot, or back to the map
- **Interior page (keyboard & mouse):**
  - Click a piece in the picture or in the list to choose it, click the same spot again: what lies below it
  - Drag a pond, a raised bed, a covered building or a building site to another side of the plot · Drag the edge of the chosen piece to change its size
  - Click a diamond at the edge of the plot: with or without a gate there
  - `Del`: delete the piece · `Z`: undo · `E`: back to the map
- **3D view (keyboard & mouse):**
  - `M`: switch between 2D map and 3D view
  - `WASD` or Right-drag: pan · Mouse wheel: zoom
  - Middle-drag, `Alt` + Right-drag or arrow keys: turn and tilt
  - `Q`: switch between angled and top-down · `N` button: face north
- **Controller:**
  - `LT` (while holding Planner Hammer): open the menu
  - `LB` / `RB`: previous / next panel, the buttons above the map included. The D-pad and left stick stay in the panel with the gold frame · `B`: back to the map, or close · `Menu`: build, or save the style on the Details page
  - `View` (the small button left of the middle): from the map to Details, with a plot on to its Interior, and back · Hold it and point a stick: choose a tool, Select, 3D View, Fullscreen Map or Terrain, then let go
  - Map: Left stick / D-pad: move the cursor · Right stick: pan, press it for the 3D view or the 2D map · `LT` / `RT`: zoom · `Y`: toggle grid
  - Map: `A`: place a point; hold it to move a point, a gate or a plot · `B`: finish road / stop editing · `X`: undo, or remove the gate under the cursor
  - Map with Terrain: `A`: hold it to shape the ground, or place a point · `B`: close a polygon, or give up · D-pad: size and height · `Y`: turn Raise around, or take the height under the cursor · `X`: undo
  - Map with Select: `A`: select what is on top, again: what is below it · `Y`: list all that is there, to select one or lock it
  - 3D view: Left stick / D-pad: pan · Right stick: turn and tilt · `A` works at the center of the view
  - Panels: D-pad or left stick: choose, left and right change a value · `A`: press · `Y`: make a style, variant or material a favorite, or open a part's menu · Right stick: scroll
  - Interior page, on the picture: up and down choose a piece, left and right change its size, `A`: its settings
  - Names and the search: `A` opens letters on the screen
  - Cross-section: Left stick: choose a part · D-pad: move it · `A`: its menu, with materials and more · Right stick: move the picture · `LT` / `RT`: zoom · `Y`: fit · `X`: undo

## Configuration

- `city-planner-client.json` (also editable in Kiln's Settings menu): grid enabled/size, contours, default road width, grade mode, selected material, `ShowShoppingList`, `PinShoppingList`, and `GiveBackToChests`.
- The shopping list can be moved, resized or hidden in Kiln's HUD editor.
- `city-planner-server.json`: `OtherBases` (pull survival materials from Magic Chests in your other bases).

## Requirements

- [Kiln](https://github.com/frostdev-ops/kiln) 0.2.0-dev.33.7 or later.

## Credits

- The names on the map are drawn with letter shapes from [Alegreya Sans](https://github.com/huertatipografica/Alegreya-Sans), under the SIL Open Font License (`art/map-letters-OFL.txt`).
