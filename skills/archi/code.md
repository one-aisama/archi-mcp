# Your own C# code

`code.run` is for what no command does. It runs C# in the open model under the same rules as every command: a trial is undone, a batch is one action, and what people have made is protected.

```json
{"name": "code.run", "args": {"code": "var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();\nsay($\"walls: {walls.Count}\");\nreturn walls.Where(w => w.Width.Mm() > 300).Select(w => w.Id.Value).ToList();"}}
```

## What is given

- `code` is the body of a method. `doc` is the `Document`, `view` is the view on the screen or `null`.
- `say("…")` adds a line to the reply.
- `return` gives back a value: a number, a text, an element, a point (it arrives in millimeters), a list or a dictionary of them. Anonymous objects work too.
- Lengths inside Revit are in feet. `100.0.Ft()` turns millimeters into feet, `x.Mm()` turns feet into millimeters. For other units use `UnitUtils`.
- Open namespaces: `System`, `System.Linq`, `System.Text`, `System.Collections.Generic`, `Autodesk.Revit.DB` and its parts `Architecture`, `Structure`, `Mechanical`, `Plumbing`, `Electrical`. Name others in full.

## What is not allowed

- `Transaction`, `SubTransaction`, `TransactionGroup`: a transaction is already open.
- Files, network, processes, windows, threads, reflection.
- Opening, saving, closing, exporting, printing, importing, loading families, and whatever else takes the name of a file. There are tools and commands for these.
- Starting an analysis of systems: it runs another program in the background.
- Your own classes. Use local functions.

The compiler checks this before anything runs, and the reply names the line.

## Advice

- Read first, change later: the first run only collects and returns.
- Call `doc.Regenerate()` before you read geometry that you have just changed.
- Return what you need to check the result. Archi reports what the code has made, but it does not know what you wanted, so nothing is compared.
- The time limit is 60 seconds; the field `seconds` sets it up to 600. Loops are stopped when the time is over, one long call of Revit is not.
- `over_hand_changes: true` only with the permission of the user.
- When the same code is needed again and again, it is worth a command of its own: see `docs/building-commands.md` in the repository.
