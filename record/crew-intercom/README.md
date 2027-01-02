# Crew intercom

    Purpose:  Everybody in a session talks to each other without Discord.
    Scope:    Intercom.cs, IntercomLine.cs, IntercomSound.cs, the Intercom tab.
    Status:   Tested without sound devices (IntercomTests). Not tried with real microphones yet.

- **Off until switched on**, for each person. The microphone is open only while somebody else is on the intercom too.
- **Push-to-talk or open microphone.** Open: it opens at a loudness, closes half a second after the last word, and sends the
  60 ms before it opened as well, or first syllables would be missing.
- **ATC doesn't get it.** It is played to the default output only. The ATC audio that is shared is recorded from the ATC app
  alone, and the voice for the ATC app goes through its own way (`AtcVoice`). While this pilot holds ATC's push-to-talk,
  nothing goes to the intercom. One key can't be both.
- **On the wire:** Opus, 24 kbit/s, 20 ms a packet, unreliable, straight to everybody (`IntercomFrame`), only while somebody talks.
  `IntercomOn` says who has it on, again for whoever joins. It is as private as everything else the session sends.
- **Passengers aren't on it**, like ATC: who joined with a passenger code neither hears the cockpit nor talks to it. A pilot who
  takes a passenger seat for a while stays on.
- **Each person has their own buffer and decoder** (60 ms; more than 300 ms behind, the oldest goes). Two at once are both heard.
- **Output is filled as fast as the device empties it**, not by our own clock: the two drift apart in a long flight.
- **Devices:** the ones chosen in the tab, or Windows' default communications microphone and default output, and it follows when
  those change. A chosen one that is unplugged: Windows' own until it is back.
- **Echo (`EchoCanceller`):** the whole output is listened to (loopback), not only the intercom, so the simulator and ATC out of
  the loudspeakers go too. A filter of 300 ms learns the room. A second one always keeps learning and takes over only when it has
  proved better, so somebody who talks at the same time doesn't spoil it. It costs 20 ms, and nothing while nothing is played.
  ATC's own microphone (AtcVoice) is another one and doesn't have this.
