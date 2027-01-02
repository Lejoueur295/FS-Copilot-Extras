# Observer, checklist, ready check

    Purpose:  What a crew of three or more does together besides the cockpit, and a seat for somebody who only watches.
    Scope:    Checklist.cs, ReadyCheck.cs, CrewToolsPanel, CrewPost.Observer, Checklists/*.txt, throttles of the 707 and Yak-40.
    Status:   Tested with two to four pretend PCs (CrewToolsTests, CrewTests). Not in the simulator. The tab was drawn, not clicked through.

- **Observer:** a role with no areas, whatever is ticked. "What nobody else aboard may work, everybody may" doesn't count for them.
  Besides the areas: their pause, GSX services and jetways stay on their PC. Alone in the session it is their own aircraft.
- **An observer with the controls:** who becomes one hands them to a pilot aboard. Who made the session as an observer keeps them
  until a pilot takes them, and is told so: the newcomer's aircraft may still be anywhere.
- **Passengers** see neither the checklist nor the ready check, and aren't waited for. An observer isn't one: they hear ATC and the
  crew, and need no passenger code.
- **Checklist:** the text is sent along, so only who chooses it needs the file. Every line has its own count of changes, so two who
  tick at the same moment don't undo each other. A tick that comes before its list (two people, two ways) waits for it.
- **Ready check:** only tells, holds nothing back. Who leaves or becomes an observer isn't waited for, who joins is asked too.
- **707 and Yak-40:** their throttles were in `shared:` (everybody could move them, nobody had them). In `engine:` the pilot in
  control has them, or whoever takes ENGINE. With two pilots this is a change: the other pilot has to take ENGINE first.
