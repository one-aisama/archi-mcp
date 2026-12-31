# What changed

## 0.2.0 (December 31, 2026)

New
- `archi --read-only`, and `install.ps1 -ReadOnly`: the agent gets only the tools that change nothing.
- Lengths in commands may be given in feet and inches: `"9' 6 1/2\""`.
- `family.from_model`: a family out of a 3D model (`.obj`) with its materials and its outline on plans.
- A refused batch tells all its mistakes at once, in `also_refused`, and not one at a time.
- `terrain_type.create` and `terrain_type.change`: how deep the ground goes and what it is made of, for example deep enough for a pit.
- `height_mm` of a room. A new room goes up to the next storey by itself, so stairs and shafts do not reach through several.
- A material that is told only its color has that color on realistic pictures too; before, it was grey there. `tint` of an appearance gives a ready brick or a photo another color.
- A material may be made without its thermal conductivity.
- Categories are understood in English in a Revit of any language: `Windows`, `Structural Framing`.
- The build and the installer follow the .NET of the installed Revit: .NET 8, or .NET 10 from the update 2025.5 on. Not yet run in 2025.5 itself.

Safety
- `code.run` could reach files in three roundabout ways: through properties that hold the name of a file, through point clouds, and by starting an analysis of systems, which runs another program. All three are refused now.

Mended
- The end of a wall that is joined to another wall goes where it is told, also when another wall hangs on it; before, Revit held it and the command was refused.
- A rounded corner whose arc is told in rounded numbers is built. Revit moves the ends of such walls by tenths of a millimetre along the wall, up to 2 mm are accepted, and the reply names both places; before, all of it was undone.
- Families made for walls have the arrows that turn them, so an own door or window can be turned every way.
- A window right under a concrete belt that is joined with the wall keeps its place; before, the whole batch was refused.
- Another appearance no longer repaints a material on drawings.
- A file may be named with forward slashes: `C:/work/house.rvt`.
- `check.path` left Revit unable to find any ways out until it was restarted.
- Newer windows of Revit that a command had opened could stay open after a failure.
- Wall, floor and roof types that are nothing but finish can be made. A layer of no thickness that is not a membrane is refused with the reason.
- `element.join` with lists joins what touches and names what does not, instead of refusing all of it.
- `tag.all` keeps the names of rooms inside the crop of a view, and the tags of doors and windows off the hatch of their wall.
- Numbers of neighbouring dimensions no longer read as one.
- `terrain.excavate` says when a pit goes right through the terrain.
- `revit_read` gives the number of a room apart from its name.

## 0.1.0 (December 28, 2026)

The first release.
