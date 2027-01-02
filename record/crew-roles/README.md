# Crew roles and divided controls

    Purpose:  More than two people aboard: who may work what, and who has the engines.
    Scope:    Crew.cs, CrewAreas.cs, the gates in Coordinator.cs, `engine:` and `area:` in profiles.
    Status:   Tested with three and four pretend PCs (CrewTests). Not flown in the simulator yet.

## What a person is

Own choice, "My seat" in the main window: Captain, First Officer, Flight Engineer, Navigator, Radio Operator. Saved on that PC,
told to the others by `CrewCheck` in the place where the seat was. Flight Engineer is only in the menu for an aircraft that has
one (`HasFlightEngineer`); with another aircraft loaded, an engineer is back in the pilot's seat they had. Two people in one pilot's seat is a problem that is said;
two engineers are not.

An engineer, navigator or radio operator has no stick: joined yokes, sidesticks and the captain's side leave them out.

**Passengers are no crew.** They have no areas, get nothing handed over and don't count as somebody who could fly. A pilot who
takes a passenger seat gives the flight controls to somebody who may have them, the engines go along, and comes back as what
they were. What passengers can work is the profile's `passenger:` section only.

## Three things that are not the same

| | One at a time? | Who decides |
|---|---|---|
| Flight controls (`master:`, and the aircraft's position) | yes | `MasterSwitch`, as before |
| Engines (`engine:`) | yes | `Crew`, `EngineSet` |
| Everything else (`shared:`) | no, several people can | areas, `AccessSet` |

**Engines.** Until somebody takes them alone they go with the flight controls, so an aircraft nobody divides behaves as before.
Taking only the flight controls leaves the engines with whoever had both. MASTER takes both. When the one who has the engines
is gone, they are the flying pilot's at once; back within 30 seconds, they have them again.

**Only with `engine:` in the profile.** Without it there are no FLIGHT and ENGINE buttons and nothing changes.

**Areas.** `CrewAreas` finds a control's area from its name, the remark next to the line and the heading above it. `area:` on
the line wins. What fits nowhere is "Everything else", which every role has. An area nobody else aboard may work is left to
everybody: an engineer alone with the aircraft isn't locked out.

The captain or whoever made the session ticks the areas, for a role (kept in the settings) or for one person (this session
only). Flight controls are an area too: without it, that person can't take control.

## A switch that isn't theirs

It isn't sent, and after 1.5 s the others' value is put back in that person's aircraft, at most three times in 30 s. Said once
per area in 20 s. Events (`H:`, `K:`) can't be undone: they are only not sent.

This keeps a crew in order. It is no protection against somebody with a changed app.

## Two at the same moment

`EngineSet` and `AccessSet` carry a turn number. The higher one counts, at a tie the lower peer ID, so every PC ends up with
the same answer whatever order the packets come in. Whoever has the last word says it again when somebody joins.

## For profile authors

Move the lines of throttles, mixture, propeller levers and reversers from `master:` to `engine:`. Nothing else is needed.
A build without this feature refuses a profile with `engine:` or `area:`. Profiles from GitHub are only offered to builds
at least as new as the repo's version, so the version has to go up in the release that has both.

TU-154M: its throttles were in `shared:` (everybody could move them). They are in `engine:` now.

707 and Yak-40 have theirs in `shared:` and were left alone.

## Tests

`CrewTests` runs the real `Coordinator`, `MasterSwitch` and `Crew` on a table of values in place of the simulator. The filter
for echoes (`Skip`) is static, so there all PCs share one: wait half a second after a change before the next one.
