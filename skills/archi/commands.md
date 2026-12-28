# Finding a command

The add-in has about 600 commands. Do not guess their names: ask `revit_commands`.

## Three ways to ask

- `query` in words: `{"query": "put dimensions on the plan"}`. The best commands come first, one line for each.
- `query` with names: `{"query": "wall.create, wall_type.create"}`. All fields with their types, limits and descriptions. Do this before the first use of a command.
- Without `query`: all names by groups. With `group`: what the commands of this group do.

## How names are built

- `<kind>.create` builds and `<kind>.change` changes the same kind of element: `wall.create`, `wall.change`. In `.change` name only what has to change.
- `<kind>_type.create` makes a type: `wall_type.create`, `floor_type.create`. `type.copy` copies any type under a new name.
- `element.…` works on elements of any category: `element.move`, `element.copy`, `element.rotate`, `element.retype`, `element.set`, `element.delete`.
- `job.…` does a whole job in one command: `job.dimensions`, `job.rooms`, `job.sheet`, `job.plans`. Look for a job first: it is shorter and places things by itself.
- `check.…` looks for problems and changes nothing: `check.model`, `check.clash`, `check.sheets`, `check.visible`.
- `export.…` writes files: `export.pdf`, `export.dwg`, `export.ifc`, `export.table`.
- `network.…` lays pipes, ducts, cable trays and conduits: `network.run`, `network.route`, `network.tie`, `network.ports`.

## Reading the fields

- `required` lists what must be given. Everything else may be left out, and the description says what happens then.
- "id or name" means: the `id` you gave, or the name in Revit. For loadable families it can be `Family: Type`.
- A field that takes `null` can be cleared with `null`. A field that is left out in `.change` stays as it is.
- Lists such as `layers`, `points` or `filters` are given whole: a new list replaces the old one, unless the description says otherwise.

## When nothing fits

1. Ask again with another word: the thing itself (`gutter`), not the purpose.
2. Look at the group.
3. Set a parameter with `element.set`: many settings of Revit are plain parameters.
4. Write your own code with `code.run`, see the topic `code`.
