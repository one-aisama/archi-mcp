# Reading a model

`revit_read` has four ways to read. One call uses one of them.

## The overview

Only `document`: categories with counts, levels, types, views, rooms, linked files, warnings of Revit. Start with it in every file you do not know.

## Any elements: `find`

All conditions work together.

- `categories`: as Revit names them (`Doors`) or built-in names (`OST_Doors`). Built-in names work in a Revit of any language.
- `kinds`: the name of a command without `.create`: `wall_type`, `line_style`, `view_template`. This also finds what has no category in Revit.
- `types: true`: look for types and not for placed elements. This is how you learn the names that commands need in the field `type`.
- `type`, `level`, `box_mm`: only elements of this type, on this level, in this box.
- `where`: conditions on parameters: `{"param": "Fire Rating", "op": "empty"}`, `{"param": "Width", "op": "gt", "value": 900}`.

What comes back is set by `return`:

- `params`: these parameters.
- `all: true`: every parameter. Use it on one element to learn the names of its parameters.
- `geometry: true`: place, angle, bounding box, area, volume.
- `values: true`: the element as the fields of its command `.change`. You can edit these values and send them back.

`group_by` counts instead of listing, and `sum` adds up a parameter in every group: `{"categories": ["Walls"], "group_by": "type", "sum": "Area"}`.

Examples:

```json
{"document": "House", "find": {"categories": ["Doors"], "types": true}}
{"document": "House", "find": {"categories": ["Doors"], "level": "Level 1", "return": {"params": ["Mark", "Width", "Height"]}}}
{"document": "House", "find": {"kinds": ["text_type"], "types": true}}
```

## Walls: `walls`

`walls: "all"` or a list of ids. Every wall in one form: the line, the height, the layers with materials and thicknesses, the openings with their sizes. All of it is measured in the model. What could not be read is in `skipped`.

## Schedules: `schedule`

The rows of a schedule as text, as Revit shows them. For exact values with units use `find` with `params`.

## Pictures

`revit_view` shows a view or a sheet by name, or the whole model in 3D from a side (`from`), cut by a box (`box_mm`). A picture is for looking at: sizes come from `revit_read`.

## Good to know

- A parameter that some elements do not have is reported in `missing`, with the number of these elements.
- `total` tells how many were found, `offset` continues the list.
- What is inside a linked file is not listed here. `check.link` compares a link with the model, `check.clash` with `in_links` looks for clashes with it.
