# Views, annotation, sheets, schedules

## Views

- `plan_view.create`, `ceiling_plan.create`, `section_view.create` (with a detail type it makes a detail), `facade_view.create` (elevations, also of the walls of a room), `callout.create`, `model_view.create` (3D), `drafting_view.create`.
- `job.plans` makes the plans of other stories from one finished plan. `job.room_views` makes the elevations of the walls of rooms.
- Settings that many views share belong into `view_template.create`. A view with a template takes these settings from it, and a command that sets them on the view is refused.
- `view_filter.create` colors or hides elements by a rule, `view.look` does it for single elements in one view.

## Dimensions, tags, texts

- `job.dimensions` dimensions a whole plan, section or elevation. `dimension.create` makes one chain: name what it holds to (grid, level, face of a wall, edge of an opening).
- `tag.all` tags everything of the named categories that has no tag and looks for free places. `tag.create` makes one tag.
- `spot.create` for spot elevations, `text_note.create` for texts, `detail_line.create` and `region.create` for lines and hatches.
- Coordinates on a view: on a plan they are x and y of the model; on a section or an elevation x goes to the right across the view and y is the elevation; on a sheet and a drafting view they are counted from its own origin.
- A detail drawn from data is one command: `view.draw` with lines, hatches, texts and dimensions. A repeat changes only what has changed.

## Sheets

- `job.sheet` makes a whole sheet from one description: the title block, views, schedules, texts. With `place: "auto"` it finds the places itself. A repeat updates the sheet and moves nothing that did not change.
- `job.sheets` lays out many finished views on as many sheets as needed.
- Single steps: `sheet.create`, `sheet_view.create`, `sheet_table.create`.
- Fields of the title block go into `values`.

## Schedules

- `schedule.create` with `category`, `fields`, `filters`, `sorting`. Read the result with `revit_read` and `schedule`.
- `free_table.create` is a table with your own texts. `job.volumes` is a quantity takeoff without a schedule.
- `export.table` writes a schedule to CSV or XLSX, and `import.table` brings edited values back.

## Before you give the sheets away

1. `check.sheets`: views that are not on sheets, empty fields of title blocks, elements without tags, overlaps, small text.
2. `revit_view` with the number or name of every sheet. Look at it as a person would: is every text readable, does anything overlap, does a leader point at the right thing.
3. Compare the numbers in texts with the model. Archi compares sizes of elements, not the words you write.
4. `export.pdf` for sheets, or `export.album` for one file with all of them.
