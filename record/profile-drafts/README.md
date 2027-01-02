# A first profile from the cockpit's files, and from the running simulator

    Purpose:  Make the long, dull part of a new aircraft's profile by itself: every switch, and what a click on it writes.
    Scope:    CockpitFiles.cs (the templates), ProfileDraft.cs (sorting, the file), CockpitCode.cs (the clicks' code),
              CockpitWatch.cs and FsCopilotExtras\Learn.cs (in the simulator), FsCopilot.Bridge.Names (the names of all variables).
    Status:   Files: compared with handmade profiles. Simulator: only tried against a stand-in. No draft has been flown.

## From the files (draft)

- **Position and click.** Every clickable thing has a variable its animation shows and code for the mouse. The click writes that
  variable: plain `get:`. It writes a number to something many switches share (`L:..._trigger_VAL`, `K:ROTOR_BRAKE`): the code is run
  for every kind of click, and the numbers become the `set:`.
- **Running it** (`CockpitCode`) instead of searching for numbers: PMDG adds them up over several lines.
- **The templates are worked out in full**: parameters, conditions, switches, loops, functions, input events with their presets.
  The simulator's own (`fs-base-aircraft-common`) are read too. `Check` is true for an empty parameter, `Valid` isn't.
- **Cockpits in deeper folders** (`attachments\...\model\behaviour\legacy`): the first version only looked right under `model` and
  found 8% of the FlyByWire A380. Its building blocks had been there all along.
- **Compiled cockpits** (2024, `<123456789>code</123456789>`) have no templates left, but a list of all controls. Code of the mouse is
  kept apart from it, under the number of the same component.
- **The direction** of an up/down click isn't in the files. On the iFly the guess is right for 147 of 230, on the PMDG 737 for none of
  the 8 that can be compared. No rule helps: the PMDG 737 and 777 profiles go different ways. So it says CHECK, or `learn --try` finds out.
- **Nothing is left out without a word:** whatever can be clicked is in the draft or in the list at its end, with the reason. What moves
  without a click (doors, seats, and every needle) is listed with a # in front.
- **Drafts, not Definitions:** FS Copilot would load it, and a wrong direction turns switches against the other pilot.

| Aircraft | By hand | In the draft | First version |
| --- | --- | --- | --- |
| Fenix A320 | 879 | 864 (98%) | 97% |
| iFly 737 MAX | 562 | 543 (97%) | 95% |
| PMDG 737-800 | 637 | 613 (96%) | 96% |
| Bluebird 757 | 846 | 760 (90%) | 90% |
| iniBuilds A350 | 889 | 754 (85%) | 85% |
| FlyByWire A380 | 408 | 321 (79%) | 8% |
| iniBuilds A380 | 1076 | 584 (54%) | 54% |

Counted are `L:` and `B:` names that are the same in both. On the iniBuilds A380 another 91 switches are in the draft under their
event's name. Of its other 401 only 38 are named in the cockpit files at all: the rest are failures, slides and system states.

## In the simulator (learn)

- **SimConnect, not the developer mode.** The Behaviors window can't be reached from outside. What it shows can: the values by
  SimConnect, and the list of names by a small module in the simulator. The developer mode doesn't have to be on.
- **Hands off first.** What changes in those 15 seconds (clocks, needles) is never taken for a switch.
- **A click is a moment.** What changes first, with at most two others, is the switch. What follows, or also changes with a known switch,
  is what the switch does. More at once goes in the list for somebody to look through.
- **Input events** (`B:`) are listed by the simulator for every aircraft, encrypted or not. Beside a draft from files one that wasn't
  clicked is only a hint: it is often the second name of a switch that is in there already.
- **--try** sends one number, looks where the switch went, and sends the other. Parked and engines off only; fire, oxygen and
  evacuation are left alone; what didn't come back is named.
- **A module of its own**, not a part of the bridge: nobody who only flies needs it, and the bridge stays as it is. `build.cmd` needs the SDK.
