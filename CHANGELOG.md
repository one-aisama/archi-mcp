# What changed

## 0.2.0

New
- `archi --read-only`, and `install.ps1 -ReadOnly`: the agent gets only the tools that change nothing.
- Lengths in commands may be given in feet and inches: `"9' 6 1/2\""`.
- `family.from_model`: a family out of a 3D model (`.obj`) with its materials and its outline on plans.
- The build and the installer follow the .NET of the installed Revit: .NET 8, or .NET 10 from the update 2025.5 on. Not yet run in 2025.5 itself.

Safety
- `code.run` could reach files in three roundabout ways: through properties that hold the name of a file, through point clouds, and by starting an analysis of systems, which runs another program. All three are refused now.

Mended
- The end of a wall that is joined to another wall goes where it is told, also when another wall hangs on it; before, Revit held it and the command was refused.
- A file may be named with forward slashes: `C:/work/house.rvt`.
- `check.path` left Revit unable to find any ways out until it was restarted.
- Newer windows of Revit that a command had opened could stay open after a failure.
- Wall, floor and roof types that are nothing but finish can be made. A layer of no thickness that is not a membrane is refused with the reason.
- `element.join` with lists joins what touches and names what does not, instead of refusing all of it.
- `tag.all` keeps the names of rooms inside the crop of a view, and the tags of doors and windows off the hatch of their wall.
- Numbers of neighbouring dimensions no longer read as one.
- `terrain.excavate` says when a pit goes right through the terrain.
- `revit_read` gives the number of a room apart from its name.

## 0.1.0

The first release.
