# Building a model

## Coordinates

- X goes to the right of the plan, Y goes up the plan, Z is height. Points on a plan are `[x, y]` in millimeters from the internal origin of the project.
- Heights named "from the level" are counted from the level of the element, "from the project zero" from the origin.
- In outlines (`contour_mm`) corners go in order around the shape. The third number of a corner bends the side to the next corner into an arc: how far its middle stands off the straight line, plus is outward.

## A usual order

1. `level.create`, `grid.create`.
2. Types: take the ones in the file (`find` with `types: true`), or make them with `wall_type.create`, `floor_type.create`, `roof_type.create`, `material.create`. Loadable families come from `family.library` and `family.load`, or are made with `family.create`. A piece of furniture that exists as a 3D model becomes a family with `family.from_model` (an `.obj` file; ask the user where it may come from).
3. `wall.create`, `column.create`, `beam.create`, `foundation_slab.create`, `floor.create`, `roof.create`, `stair.create`, `railing.create`.
4. `door.create`, `window.create`, `opening.create`, `floor_opening.create`, `shaft.create`.
5. `room.create`, or `job.rooms` for all enclosed places of a level. A room goes up to the next storey; `height_mm` says otherwise.
6. Systems: `network.run`, `network.route`, `component.create` for fixtures and equipment, `network.tie` to connect them.
7. `check.model`, `check.clash`, `check.supports`, `check.network`.

## Walls

- `line` says which plane of the wall runs through `start_mm` and `end_mm`. For exterior walls `core_outside` is handy: finishes can change later and the structure stays.
- `outside` is the side of the exterior face, looking from the start to the end.
- Where two walls meet, the end of one lies on the line of the other, not on its face. Revit joins them.
- `left_mm` of doors, windows and openings is counted from the start of the wall to the near edge.
- To bring a wall up to a sloped roof or down to the terrain use `wall.fit`, and repeat it after the roof changes.

## Things that go wrong often

- A door or a window needs a family in the file. If `find` with `types: true` shows none, load or make one first.
- `opens_to` and `faces` set the hand and the side of a door. Check them on a picture of the plan.
- Doors, fixtures and furniture do not check each other. `check.clearance` finds what stands in front of a door or in its swing; you set the sizes of the zone.
- A room appears only where walls, room separators and other room-bounding elements close around the point.
- An element at the wrong height usually has the wrong level or offset. Read it back with `geometry: true`.
- An element you cannot see may be there. `check.visible` tells why it is not visible in a view and which command helps.

## Copies and repetition

`element.copy` copies to levels or by a vector, `element.array` in a row or around a circle, `element.mirror` mirrors. `copy_between` and `project.take` bring types, templates and elements from another project.
