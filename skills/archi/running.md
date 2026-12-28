# Running commands

`revit_run` takes a list of commands and does them in order as one action.

```json
{
  "document": "House",
  "title": "Outer wall with a window",
  "mode": "trial",
  "commands": [
    {"name": "wall_type.create", "args": {"id": "WT1", "name": "Exterior 300", "external": true, "layers": [
      {"role": "insulation", "material": null, "thickness_mm": 100},
      {"role": "bearing", "material": null, "thickness_mm": 200}]}},
    {"name": "wall.create", "args": {"id": "W1", "type": "WT1", "level": "Level 1", "start_mm": [0, 0], "end_mm": [6000, 0],
      "line": "core_outside", "outside": "left", "bottom_mm": 0, "height_mm": 3000}},
    {"name": "opening.create", "args": {"id": "O1", "wall": "W1", "left_mm": 2000, "width_mm": 1500, "bottom_mm": 900, "height_mm": 1500}}
  ]
}
```

A command may use what an earlier command of the same batch has made: here the wall takes the type `WT1`, and the opening takes the wall `W1`.

## Trial, then apply

- `trial` builds everything in the real model, measures it and undoes it. Files are not written.
- `apply` does the same and keeps it. The name in the undo list of Revit is `Archi: ` and your `title`.
- Send the same commands in both. If you changed something after the trial, make a new trial.
- Checks and other commands that only read need no `apply`.

## What is compared

After building, Archi reads each element back from the model and compares it with your request, lengths to 0.1 mm. If one value differs, the whole batch is undone and `mismatch` names what was asked for and what came out. So a success means: the model has exactly these values. It does not mean that the values are right.

## The reply

- `applied`: whether the changes stayed.
- `elements`: one entry for each command. `measured` holds the compared values, `already: true` means it was in the model and nothing was done, `also` names other elements that changed together with it, `result` is the answer of a check or a job.
- `warnings`: what Revit warned about. Read them, they often show a real mistake: overlapping walls, a room that is not enclosed.
- `phase`: in which phase the new elements are.
- `files`, `files_failed`: what was written to disk.
- `asked_by_revit`: questions of Revit that were answered without the user. Show them to the user.

## Repeating and changing

- The same command with the same `id` and the same values does nothing: `already: true`. It is safe to send a batch again.
- The same `id` with other values gives `exists_different`. Use `.change`.
- An error in one command cancels the whole batch, and `error.where` names the command by its number, from 0: `commands[2].args.type`.

## Size of a batch

Put together what belongs together: a story, a sheet, a system. Several hundred elements in a batch are fine. Very large batches take long and fail as a whole, so build a building in several steps and look at the picture after each one.

## Undo

- `edit.undo`, alone in its batch, takes back the last action of Archi. If a person has worked after it, it refuses.
- A person can use the Undo button in Revit: one step for each batch.
- Written files are not undone. Some actions of Revit itself clear the undo list, so make a copy with `file.copy` before large changes.
