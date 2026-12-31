# Errors and what to do

A refusal has a `code`, a `message` and often `where`: the field that is wrong. `also_refused` has the other mistakes of the same request, up to 20: correct all of them before you try again. Commands that name something refused are not listed, and some of the others may come from the first one. After a refusal of `revit_run` the model is as it was before.

| Code | What it means | What to do |
|---|---|---|
| `not_running` | Revit is closed, or the add-in is not loaded in it | Ask the user to start Revit and to choose Always Load for Archi. `archi doctor` on the command line finds the cause |
| `several_running` | Several Revits are open | Take the number from `details` and give it in `revit` |
| `busy` | A window or an unfinished action is open in Revit | Ask the user to close it. Archi presses nothing in windows that a person has opened |
| `still_running` | The job goes on | Call `revit_status` with the `job`, do not repeat the request |
| `not_responding` | Revit does not answer at all | Ask the user to look at Revit. A very busy computer answers the same way |
| `revit_gone` | Revit was closed or has crashed | What was not saved is lost. After a restart read the model first. If it happens again, halve the batch to find the command |
| `lost` | The connection broke during the work | It is not known whether the change was made. Read the model before you repeat |
| `no_document` | No such file is open | `revit_status` shows what is open |
| `bad_args` | A field is wrong, missing or unknown | Read `where` and look up the fields with `revit_commands` |
| `not_found` | There is no such command, type, level, view or element | Look up the name with `revit_commands` or `revit_read` |
| `ambiguous` | The name fits several things | Use the id, the uid or `Family: Type` |
| `exists_different` | This `id` or name is taken by something with other values | Change it with `.change`, or take another `id` |
| `mismatch` | Revit built something else than was asked for | `details` has asked and got. Often a join with a neighbor or a limit of the family |
| `changed_by_hand` | A person made or edited this | Ask the user. `over_hand_changes: true` only with their permission |
| `unsaved` | The file has changes that are not saved | Ask the user whether to save |
| `revit_refused` | Revit did not accept it, its own words are in the message | Correct the cause. If the reason is not clear, try the elements one by one |
| `not_supported` | Revit does not let programs do this, or Archi cannot do it | The message says why. Look for another way or tell the user |
| `read_only`, `read_only_parameter` | The file or the parameter cannot be changed | Look for the parameter that drives this value |
| `unreadable` | The drawing or this layer cannot be read | Call `drawing_read` with `path` alone and look at the names |
| `engine_error`, `internal` | A mistake in Archi itself | Do not repeat it unchanged. Read the model, try another way and report the case |

## Habits

- Read the whole message before you try again: most of them name the right value.
- The same request sent twice gives the same refusal. Change something first.
- After three failures step back: read the element, look at a picture, and build a small case.
- Tell the user what was not done. A partial result that is called complete costs more than a refusal.
