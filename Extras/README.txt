FSCOPILOTEXTRAS: A TOOLBOX FOR PROFILE CREATORS
===============================================
If you make a profile, you can add a file here for what a profile can't do. You choose which tools the aircraft gets.
Nothing here is made or switched on by itself. Pilots only need the file that comes with the profile.

Each .yaml file here is one aircraft, of any maker: Airbus, Boeing, Bombardier, Cessna... Open them with Notepad.
An aircraft without a file here gets no extras at all: FS Copilot shares its profile, as always.
The A350 and A380 are two of these files: look at them for examples. The Fenix has one too, with a part of its own:
"program:".

Two different files make an aircraft work:
  Definitions\<aircraft>.yaml   the PROFILE: every switch, knob and light that is shared, and what is checked.
  Extras\<aircraft>.yaml        THIS FILE, only if needed: what a profile can't do.

START
  1. Copy "New aircraft.txt" to a new name ending in .yaml, and fill in "name:" and "aircraft:".
  2. Take the # away from the lines you want, and fill in the names.
  3. Save. It counts straight away. To see what is on, and any mistake
     with its line number: FsCopilotExtras.exe check (the file named log says the mistakes too).
  4. Share it together with the profile. Both pilots need the same file.
A file saved with a mistake that makes it unreadable changes nothing: what it said before stays.

TWO SMALL EXAMPLES
  A Boeing, or anything with yokes            An aircraft with sidesticks
    name: My Boeing                             name: My jet
    aircraft: my-boeing                         aircraft: my-jet
    controls:                                   controls: yes
      linked: yes
  "aircraft:" is a part of the aircraft's folder name (in SimObjects\Airplanes).

WHAT YOU CAN PUT IN IT (leave out what the aircraft doesn't have)
  controls:          Each aircraft gets both pilots' controls.
    linked: yes      Yokes joined together: both pilots holding the same turn is that turn, not twice as much. Pulling
                     against each other cancels out. Without this line they add up, as Airbus sidesticks do.
                     Only some of them joined? Name those: linked: [rudder, tiller] (sidesticks, but joined pedals and
                     tillers, as in most airliners with sidesticks).
    share:           Which ones: [pitch, roll, rudder, tiller, brakes]. Without this line: all.
    priority_button: Holding it gives priority. Without it there is no priority.
      captain:, first_officer:   the variable of each button. Or both: when there is only one.
      signal:        change = the value changes at every press; press = it goes to 1 for a moment;
                     held = it is 1 for as long as the button is held (the best one, joystick buttons work too).
      locks_after:   40 = priority lasts for as long as the button is held, the last one pressed wins, and after 40 s it
                     stays until a button is pressed again. Needs signal: held. Without it: held for a second gives
                     priority, again takes it back.
      press_once:    yes = one short press gives priority and keeps it, again gives it back, the other pilot's takes it
                     over (the A220's buttons on the glareshield).
      let_go:        first_officer (or captain, both), with locks_after: for a button that makes the aircraft ignore the
                     stick the simulator moves. It is put back at once, and the hold is timed from the mouse.
    priority_lights: captain_red, captain_green, first_officer_red, first_officer_green
                     keep_on: yes when the aircraft puts them out again by itself. The same variable for both sides:
                     each PC shows its own pilot's light.
    drawn_sticks:    captain_roll, captain_pitch, first_officer_roll, first_officer_pitch: each stick then shows
                     its own pilot's hands. Moves the wrong way? reversed: yes
    callouts: yes    Says "dual input" and "priority left/right". Only for an aircraft that has these calls but doesn't
                     say them itself. If it has a variable for each call, name them and it says them in its own voice:
                     dual_input:, priority_left:, priority_right: (each is held at 1 for a second; one variable for
                     all calls: L:NAME = 34). A call the aircraft doesn't have: priority_left: no
    seat:            A variable of the aircraft's tablet: 0 captain, 1 first officer.
    events:          Only if the aircraft listens to other events than the usual ones (pitch: AXIS_ELEVATOR_SET ...).
  typing:            What you type on your real keyboard into the FMS is typed in the other cockpit too.
    key:             How a key is pressed, with {side} and {key} in it, as the profile has it:
                       L:MCDU{side}_{key}          a variable that goes to 1 and back to 0
                       H:FMC_{side}_BTN_{key}      an event (K: and B: too)
                       {key} (>L:CDU_{side}_KEY)   any command with (> in it
    field:           The variable that is 1 while the FMS takes what you type. With {side} in it if each side has its own.
    sides:           What {side} is: [1, 2] without this line. Others: [L, R], [left, right].
    names:           Keys this aircraft calls something else (DECIMAL: DOT).
                     If keys are only numbers, give each one its number: A: 27 and so on.
  switches:          Controls each pilot can choose to share or not. Each has a tick box in the aircraft's tab. Works only
                     when both pilots turn it on.
    - name:          What the tick box says.
      about:         A line of explanation under it.
      on: yes        On until the pilot changes it. Without this line: off.
      variables:     Names from the profile. L:RADIO_* is every name that starts with L:RADIO_
  levers:            Thrust levers: the pilot who moved one last has it, and the other PC's is held there. A list of names.
                     (Counts the next time the aircraft is loaded.)
  lever_travel:      What such a variable goes up by from idle to full power, if that is not 1 (or 100 for percent). A lever
                     that moves by 3 % of it has been moved by hand; less is a hardware lever that trembles.
  levers_driven:     For an aircraft whose autothrottle moves the levers (Boeing, C-17, ...): the variable that says it does,
                     L:NAME, or with its value: L:NAME = 3. Then only a step of 10 % away from the other pilot's lever
                     counts as a hand.
  screens:           The displays. There are two kinds: drawn by the aircraft's own program (a .wasm file), for wasm:, and
                     web pages (HTML), for all the other lines. The log says which is which, see FINDING THE NAMES.
    wasm:            The displays the aircraft draws itself: clicks, drags and the other pilot's mouse are shared. Nothing is
                     needed in the profile. "yes" is all of them, [DU, ISIS] the ones with these names. Or a line each:
    - gauge:         The display's name, or "*" for all of them.
      numbers:       Which ones, when several have the same name: [1, 2]. Without this line: all.
      page:          A variable that says which page the display has open: L:NAME. A click then waits, up to a second, for
                     the page it was made on. {number} in it is the display's number: L:PAGE_{number}
      clicks:        no: share only the mouse. For a display that takes a click where this PC's own mouse is instead of
                     where it is told: the other pilot's click would then press what is under your mouse. To find out: rest
                     your mouse on one button of the display while the other pilot clicks another one.
      hover:         no: don't tell the display that a mouse came onto it before a click. Only if clicks land wrong.
      follow:        yes: the display's own cursor goes where the other pilot's mouse is, not only when they click.
                     For displays with a cursor of their own. While you move your mouse there it stays yours, and
                     the other pilot is the arrow. Both PCs need a version with this.
      captain:, first_officer:   the lights that say whose cursor is on this display: L:NAME. In a session a mouse
                     then only works there when the light of its pilot's side ("My seat") is on; the other pilot is
                     the arrow. Only one of the two for a display that belongs to one side.
                     The first line that fits a display counts. Keys on the pedestal go by the profile, as always.
                     "ignore: WasmInstrument" in the profile can stay: the displays named here are shared all the same.
                     Tried on a PMDG 777 with nothing but "wasm: yes". The FYCYC C919 is one that needs clicks: no.
    mouse:           The displays that show where the other pilot's mouse is. A list of the names under "pointer:" in the
                     profile (their clicks are shared by that line).
    pages:           Displays made with React and Redux keep what they show in a "store". Each line keeps one value of it the
                     same on both PCs, whoever changed it last. For whoever can read the display's script. All in the A220.
    - screen:        The display's name.
      value:         Where the value stands in the store: map.range
      set:           The store's action that puts a value there. Or toggle: for one that switches between on and off,
                     or up: and down: for ones that go a step at a time.
      with:          What goes with the action. The word value is the value: "{index: 1, page: value}"
      each:          The same line for several: {display: [1, 2]} with {display} in value: and with:.
                     Take the keys that change these pages out of the profile, or they count twice.
                     (A line taken away counts the next time the aircraft is loaded.)
    private:         Parts of a tablet each pilot keeps to themselves, by their id in the page, or by a class with a dot:
                     [settings, .plan-list]. Clicks and typing there are not shared; what they change on a display
                     that is compared (avionics:) still goes to the other pilot.
    keyboard:        For an aircraft whose displays tell each other the typed line with an event.
      text:          That event's name.
      enter:         The cockpit's own ENTER key: H:NAME. More than one: [H:NAME_1, H:NAME_2]
      fields:        The displays with the fields, as under mouse:. Each pilot then types a line of their own, and it goes
                     to the other one with the click, or ENTER, that puts it into a field. Leave the letter, number, clear
                     and ENTER keys out of the profile.
      screen:        Instead of fields: the display that takes the real keyboard. Both pilots then share one line.
    tabs:            Buttons of a display of which one is lit: the same one gets lit on both PCs, whoever touched the
                     displays last. For after a lost click; the clicks themselves go by "pointer:" in the profile.
    - screen:        The display's name.
      buttons:       Which buttons, as a CSS selector: ".menu .button". Buttons next to each other are one group.
      lit:           The class the lit one has.
      router:        Instead of those two, for an FMC made with the simulator's avionics framework: where its element keeps
                     the pages (fsInstrument.router). The same page is then open on both PCs, the keys stay in the profile.
    avionics:        For displays made with the simulator's own avionics framework (the Garmin and Honeywell displays of
                     many aircraft; their scripts talk of "msfs-sdk" or "wt.eb.evt"). They tell each other everything, so
                     what they hold is compared on both PCs, whatever page is open: a second after somebody touched them,
                     every 15 seconds and when a pilot joins. What differs is taken from who touched them last.
      screen:        The display that does it. One that is always on.
      settings:      Names of settings as the displays' scripts have them: mapRange_3
      own_settings:  The same, for the ones the aircraft saves for its pilot: each has their own again after the session.
      flight_plans:  Numbers of the flight plans to compare: [0] is mostly the active one.
      edited_plan:   A plan that is being changed before it counts: {plan: 1, while: L:NAME}, with the variable that is 1
                     during it.
      plans_name:    Only if the aircraft's flight planner has a name of its own.
      values:        Values the displays pass on to each other, such as speeds that were typed in.
      - event:       The event that carries it.
        by:          Parts of it that say which one it is: [type, label]
        value:       The part that is the value.
        ignore:      Parts of the value the aircraft keeps working out by itself. They change all the time, so they aren't compared.
  session:           The same on both PCs during a session: what the pilot in control has. Each pilot's own is kept, and comes
                     back when the session ends.
    simbrief:        The box of the tablet where the SimBrief ID is typed. (Tablets that are web pages only.)
                     FS Copilot then shows a SimBrief box in the aircraft's tab: what the pilot who makes the session
                     types there goes in both tablets. Left empty, the tablet of the pilot in control counts.
      screens:       The tablets that have the box: [TABLET_1, TABLET_2], names as under "pointer:" in the profile.
      field:         The box's id in the page. Or, when the page keeps it in its own script instead of a box, where it stands
                     there: Settings.simbrief_id
      label:         Instead of field:, for a box that has no id: the words of the label beside it, exactly: SimBrief User ID
      takes: name    For a tablet that wants the SimBrief user name and not the number. A number in FS Copilot's box then
                     counts as empty.
      variable:      Instead of those two, for a tablet that keeps the ID in a variable: L:NAME
      set:           The event that changes it, if the aircraft has one: K:NAME
    page_values:     Options a tablet keeps in its own script (its units, say). For whoever can read the tablet's script.
    - screens:       The tablets.
      values:        Where they stand: [Settings.weight_unit]
      event:         What the page tells its own parts when an option has changed, so they show it at once. May be left out.
    settings:        The aircraft's options (kg or lb, alignment time, ...): a list of their variables, L:NAME.
                     Leave out what is personal: volumes, brightness, seat, accounts.
                     Some values must not go to the other pilot? Write that one in two lines:
                       - variable: L:NAME
                         except: 1            (or several: [1, 3])
                     Changed by an event instead of by writing the variable? A line under it: set: K:NAME
                     T:NAME is a value kept by the iFly's tablet program (T:RangeArcs). It works for the SimBrief ID too.
                     (A line taken away counts the next time the aircraft is loaded. "session: true" in a profile
                     still works; a variable in both places goes as the profile says.)
  weights: yes       Weights go from the host to the other pilot, once boarding is finished.
                     (Counts the next time the aircraft is loaded.)
  boarding:          The variable that is 1 while the aircraft boards by itself.
  position: yes      The position comes from the PC of whoever is hand-flying (needs controls).
  program:           Only for an aircraft that runs a program of its own beside the simulator. FsCopilotExtras knows one so
                     far, the Fenix: look at fenix-a320.yaml. The file has the names, FsCopilotExtras knows what to do with
                     them. A part you leave out is not kept the same. Both pilots need the same file, and a change counts
                     the next time FS Copilot starts.
    kind: fenix      Which program it is.
    audio_panels:    Knobs and buttons each pilot keeps to themselves, until both switch them on in the Fenix tab.
    external_power:  The button and its lights. The PC that is wrong presses its own button.
    autobrake:       The same for lo, med and max.
    fcu:             The knobs, pushes, windows and lights of the FCU and both altimeters. All its names are needed.
    mcdu:            key: the variable of a key, with {side} and {key}. display: the name of the screen's text.
                     keys: every key. page_keys: the ones that open a page.
    flight_data:     What the flight computers hold (V speeds, flex, FROM/TO, ...): name, type if it can be written
                     straight away, and keys, the page and line key it is entered with.
    tablet:          Values of the tablet, each with its type: text, yes/no, whole or decimal.
    options:         The program's own settings: those of the pilot who made the session, then each pilot's own again.
    simbrief:        The setting that holds the SimBrief ID.
                     Sign-ins, codes and passwords are never shared, whatever stands here.

A FIRST PROFILE BY ITSELF
  FsCopilotExtras.exe draft "...\Community\my-aircraft" reads the cockpit's files and writes a profile to the folder Drafts:
  every switch, button, knob, guard and circuit breaker it can find, and at the end a list of those it couldn't, with the
  reason. Parts in another package? Give that folder too, after the first (the Fenix: fnx-aircraft-320 and
  fnx-aircraft-a32x-common).
  It is a draft. Put it in Definitions under the name of the aircraft's folder in SimObjects\Airplanes, and try every switch
  with two people. Where it says CHECK THE DIRECTION the files don't say which number turns it up: swap the two if it is wrong.
  Throttles, flaps and trim have to be added to master: by hand, and screens as said above.
  An encrypted aircraft (Marketplace) has nothing to read. For those there is "learn".

  FsCopilotExtras.exe learn "...\Community\my-aircraft" makes the same draft with the aircraft loaded in the simulator. Keep
  your hands off for 15 seconds, then click every switch once. What the files didn't say is added as it changes. It also takes
  in the input events the aircraft has, so an encrypted one gets a draft too. Press Enter at the end.
  With --try after the folder it first works the up/down switches by itself, there and back, to see which number turns them up.
  Only parked with the engines off. It leaves fire, oxygen and evacuation alone.
  To watch every variable there is, as in the Behaviors window of the Developer Mode, and not only those named in the files:
  copy the folder fscopilot-names (next to FsCopilotExtras.exe) to Community and restart the simulator. Take it out again after.

FINDING THE NAMES
  The aircraft's profile in Definitions has most of them already, after "get:" (leave out the comma and the unit).
  Others: in the simulator's Developer Mode, Tools > Behaviors shows the variables of the switch under the mouse
  (Ctrl+G on it).
  Displays: load the aircraft with FS Copilot open and look in its log (the file "log" next to it).
  "Displays the aircraft draws itself, for wasm: ... DU (8), ISIS (1)" lists them, with how many have each name. Then move
  the mouse over a display: "The mouse is on DU number 3", or "... (a web page, for pointer: in the profile)".

GOOD TO KNOW
  - Take the priority lights and drawn sticks out of the profile: each PC works them out itself. The priority buttons can
    stay in it.
  - Sharing the controls works when the aircraft listens to the simulator's normal controls. One that reads the joystick
    by itself can't be done this way.
  - If the profile sends the tiller or brakes itself, FS Copilot leaves those lines out while both pilots fly together.
  - Try it alone first, at the gate: your own controls must feel the same as without the file.
  - To check every file without the simulator: FsCopilotExtras.exe check
