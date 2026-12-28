# Reading drawings

`drawing_read` and `drawing_view` read DWG, DXF, PDF and IFC files and need no Revit. Coordinates are millimeters of the drawing.

## The order

1. `drawing_read` with `path` alone: units, layers with counts, sheets, separate drawings in the model (`parts`), axes, texts, dimensions.
2. If there are several drawings in the file, take `area_mm` of the one you need and give it in every later call.
3. `drawing_view`: look at it.
4. `drawing_read` with `wall_layers` and `opening_layers`: walls with thicknesses, openings with marks and written sizes, rooms, columns.
5. `drawing_view` with the same fields: the walls and openings that were understood are drawn over the drawing with their numbers, and circles mark what was not understood.
6. Settle everything in `unclear` and `missing` with the user. Then build with `revit_run`.

## Which layers

Names of layers usually tell. If they do not, call `drawing_read` with `layers` and a small `area_mm` around a piece of a wall: it shows exactly which lines are on which layer. When walls share a layer with other things and differ only by their hatch, use `wall_hatches`.

## Other things in a drawing

- `layers`: every line, arc, text and block on these layers with exact coordinates. `blocks` opens blocks and gives what is inside.
- `what: "tables"`: schedules by rows and columns, and the fields of title blocks. `table` gives one table whole.
- `what: "heights"`: level marks and slabs of sections and elevations. A plan does not know its heights: name the section in the field `section`, and the walls get their height from it.
- `find`: where these words stand, on sheets too.
- `sheet`: a sheet as it is printed.

## What to keep in mind

- Dimensions whose text differs from what is drawn are listed in `dimensions.differ`. The user decides which number is right.
- If the file does not name its unit, it is worked out from the dimensions, or you give `mm_per_unit`.
- PDF: only drawings with lines. Layers are named by pen and color. A scan has no lines, you only get its picture.
- IFC: layers are `story | Walls`, `story | Rooms` and so on.
- Which walls are exterior is a guess from the outline of the plan. What walls are made of is known only if a legend says it.
- Words are understood in English and Russian: marks (`W-1`, `D-2`), `WINDOW`, `DOOR`, `SILL`, titles of schedules, `Level 2 plan`. Words in other languages come as plain text. The number of a story is taken from a title like `Level 2 plan`; `first floor` is not turned into a number, because it means different stories in different countries.
- Fields of title blocks are recognized only in the layout of the standard GOST R 21.101. From other title blocks take the texts with `sheet` and `find`.
