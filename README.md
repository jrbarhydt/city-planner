# City Planner

Plan and build roads across your Enshrouded bases from a top-down topographic map.

## Features

- **Planner Hammer:** Crafted at the Workbench (5 Wood Logs, 2 Metal Scraps). Holding it lets `Tab` (`LT` on controller) open the City Planner screen instead of normal build mode.
- **Top-down topographic map:** Shaded relief with toggleable 2 m / 10 m contour lines, existing roads, buildings, water, Flame Altar boundary, and your live position/heading.
- **3D view:** Switch the map to a live bird's-eye camera over your base (`M`, or `3D View` in Map Options). Plan, drag and build in it just like on the 2D map.
- **Map navigation & grid:** Zoom (`100%` fit-to-base up to `1200%`), pan with `WASD` or right/middle-drag, and snap to `0.5 m`, `1 m`, `2 m`, `4 m`, or `8 m` grids (`0.5 m` = 1 voxel block).
- **Interactive road planning:** Place connected road chains (and intersecting branches), click-and-hold any waypoint node to drag it live, adjust width (`1–8 m`), and choose **Graded Slope** (smooth ramps with embankments and 3 m headroom cuts) or **Hug Terrain**.
- **Plots:** Level, raised or lowered building plots with walls, several gates, posts, a moat, and stairs or a ramp inside or outside.
- **Details page:** Change the parts, sizes and materials of a road, canal, bridge or plot in a cross-section, and save it as a style of your own. The materials you used last and your favorites are one click away.
- **Materials & crafting:** Supports both terrain road blocks and building blocks, with a search box and Survival recipe filtering (only learned recipes in Survival; all blocks in Creative). Automatically checks Bag → Base Magic Chests → other bases' Magic Chests (`OtherBases`), and can **Craft & Build** missing road blocks on the spot from raw ingredients.
- **Safe building & Undo:** Existing player buildings are highlighted and preserved automatically. Every road build is one atomic session undo entry with full material refunds (`GiveBackToChests`).
- **Controller support:** Full gamepad navigation, stick cursor/pan, trigger zoom, and button hints.

## Controls

- **Keyboard & Mouse:**
  - `Tab` (while holding Planner Hammer): open / close menu
  - `Esc`: close the menu (an open list closes first)
  - Left-click map: place waypoint
  - Left-click a waypoint while drawing a line: connect the line to it
  - Left-click a planned or built road, canal, bridge or plot: edit it · `Del`: delete it
  - Left-click & hold on a waypoint: drag node (with the Plots tool, hold inside a plot to move all of it)
  - On a plot's outline: click `+` to add a gate, drag a gate along the wall or to another side, right-click it to remove it
  - Right-click map: finish current road chain; what you drew stays selected, and another right-click lets go of it
  - `Space`: build the plan
  - `WASD` or Right/Middle-drag: pan map
  - Mouse wheel: zoom around cursor
  - `Z` / `Backspace`: undo last waypoint · `C`: clear plan (`Z` brings it back) · `U`: undo last road build · `G`: toggle grid · `R`: refresh map
  - `H`: hide or show the side panels · `O`: Map Options · `E`: Details · `V`: straight or curved lines
- **Details page (keyboard & mouse):**
  - Drag a part, or its edge, to move or resize it · Right-drag: move the picture · Mouse wheel: zoom
  - `Shift` + Click: select several parts, to move, delete or give a material to all of them at once
  - Click the star on a style or material, or press `F` with the mouse on it: make it a favorite (also in the map's Styles list)
  - `Del`: delete the selected parts · `Z` / `Backspace`: undo · `E`: back to the map
- **3D view (keyboard & mouse):**
  - `M`: switch between 2D map and 3D view
  - `WASD` or Right-drag: pan · Mouse wheel: zoom
  - Middle-drag, `Alt` + Right-drag or arrow keys: turn and tilt
  - `Q`: switch between angled and top-down · `N` button: face north
- **Controller:**
  - `LT` (while holding Planner Hammer): open / close menu
  - Left stick / D-pad: move cursor · Right stick: pan · `LT` / `RT`: zoom
  - In 3D view: Left stick / D-pad: pan · Right stick: turn and tilt · `A` places at the centre of the view
  - `A`: place waypoint · `B`: finish road / stop editing / close · `X`: undo point / undo build · `Y`: toggle grid
  - `LB`: switch focus (Map / Sidebar) · `RB`: cycle grid size · `Start/Menu`: Build Road

## Configuration

- `city-planner-client.json` (also editable in Kiln's Settings menu): grid enabled/size, contours, default road width, grade mode, selected material, and `GiveBackToChests`.
- `city-planner-server.json`: `OtherBases` (pull survival materials from Magic Chests in your other bases).

## Requirements

- [Kiln](https://github.com/frostdev-ops/kiln) 0.2.0-dev.33.7 or later.
