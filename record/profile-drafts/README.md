# A first profile from the cockpit's files

    Purpose:  Make the long, dull part of a new aircraft's profile by itself: every switch, and what a click on it writes.
    Scope:    ProfileDraft.cs (reading, sorting, the file), CockpitCode.cs (the clicks' code), FsCopilotExtras draft.
    Status:   Compared with handmade profiles. No draft has been flown.

- **Position and click.** Every clickable thing has a variable its animation shows and code for the mouse. The click writes that
  variable: plain `get:`. It writes a number to something many switches share (`L:..._trigger_VAL`, `K:ROTOR_BRAKE`): the code is run
  for every kind of click, and the numbers become the `set:`.
- **Running it** (`CockpitCode`) instead of searching for numbers: PMDG adds them up over several lines.
- **Compiled cockpits** (2024, `<123456789>code</123456789>`) have no templates left, but a list of all controls. Code of the mouse is
  kept apart from it, under the number of the same component.
- **The direction** of an up/down click isn't in the files. On the iFly the usual guess was right for 140 of 223. So it says CHECK.
- **Nothing is left out without a word:** whatever can be clicked is in the draft or in the list at its end, with the reason.
- **Drafts, not Definitions:** FS Copilot would load it, and a wrong direction turns switches against the other pilot.

| Aircraft | By hand | In the draft | Of those that belong to something clickable |
| --- | --- | --- | --- |
| Bluebird 757 | 846 | 760 (90%) | 99% |
| iFly 737 MAX | 562 | 536 (95%) | 97% |
| PMDG 737-800 | 637 | 613 (96%) | 100% |
| Fenix A320 | 879 | 852 (97%) | 99% |
| iniBuilds A350 | 889 | 754 (85%) | 99% |
| iniBuilds A380 | 1076 | 584 (54%) | 99% |
| FlyByWire A380 | 408 | 31 (8%) | its building blocks are in a package that wasn't given |

Counted are `L:` and `B:` names. The rest of the handmade ones are failures, system states and lights: nothing in a cockpit file
says that they need sharing. The last column counts against what this reader recognises as clickable, so it is the kinder number.
