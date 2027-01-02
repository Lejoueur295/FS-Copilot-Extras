# One ATC app for the whole crew

    Purpose:  BeyondATC (or another ATC app) runs on one PC; everybody in the session hears it and can talk to it.
    Scope:    AtcRadio.cs (the rules), AtcVoice.cs (microphones, keys), the BATC tab.
    Status:   Rules tested with four pretend PCs (AtcRadioTests). Not tried with BeyondATC and real microphones yet.

It was written for two pilots: all voices that came in went into one buffer, and "the other pilot is talking" was one yes or no.

- **One at a time.** The PC with the ATC app decides, because the voices meet there. Whoever pressed first has the radio until they
  let go. Whoever pressed meanwhile hears a sound and why, and has to press again: ATC would get half a sentence.
- **Everybody is told** who has it and whether that PC takes voices at all (`AtcOnAir`), and again when somebody joins.
- **The crew hears each other's calls**, also those of whoever runs the ATC app. Voices go to everybody in the session anyway; only
  the one who has the radio is played. Through BeyondATC Bridge that person's own microphone stays in the bridge, so theirs isn't heard.
- **Who may talk** is an area like the others, "Talking to ATC": pilots and the radio operator, others when the captain ticks them.
  Both their own PC and the one with the ATC app check it.
- **Passengers** hear none of it, as before.
- **Letting go:** the key stays down up to 300 ms more, until what was on its way has been played. 1.5 s without a voice, or a minute of
  talking, gives the radio back.
- **CPDLC:** each message was given out once per callsign. With two others aboard only one of them got it; it is once per person now.
