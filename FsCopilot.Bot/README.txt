FS Copilot profile bot
======================

Puts profiles from Discord on the GitHub page. The app downloads them from there.

In the command forum
  /publish-profile   a profile
  /publish-extras    an Extras file
  Easier: post the file like any message, then right click the message > Apps > Publish profile (or Publish Extras file).
  It says "Profile ... published by ..." and puts it on GitHub. This can replace any profile, also the ones with an
  Extras file.

Posts with a yaml and a rocket, in the other forum
  Same thing, but never for an aircraft that has an Extras file, or that is under "keep:" in settings.yaml.
  The bot posts nothing there. What it did is in bot.log.
  An older post never replaces a newer one. If the bot was off, it catches up with the last two weeks.
  Rockets from before its very first start are left alone.

Files the app can't read are refused. So are newer words (local: and only: need 1.5.2, passenger: needs 1.5.4)
while the profiles are still for an older app: that's the first <Version> in FsCopilot.csproj.
A profile that only FS Copilot Extras can load gets "# extras: true" on top, if it isn't there yet.


Setup, once
-----------

1. Start FsCopilotBot.exe once. It makes keys.txt and stops.

2. The Discord key: discord.com/developers/applications > New Application > Bot.
   - turn on "Message Content Intent" (without it the bot can't see the files in posts)
   - Reset Token, and put it in keys.txt after discord=

3. The GitHub key: github.com > Settings > Developer settings > Fine-grained tokens > Generate new token.
   - Repository access: Only select repositories, FS-Copilot-Extras
   - Permissions: Contents, Read and write. Nothing else
   - put it in keys.txt after github=

4. In settings.yaml:
   - publish_by: who can use the publish commands
   - rocket_by: whose rocket counts
   Both are lists of Discord IDs of people or roles, or just the word everyone. Nobody can publish while they're empty.
   Everything published goes to every pilot, so only put people you trust.

5. Start FsCopilotBot.exe again. It shows a link: an admin of the Discord server has to open it to let the bot in.

Trying it first: put your own Discord server and channels in settings.yaml (normal text channels work too) and
"branch: bot-test". The bot makes that branch on GitHub, and pilots only get what is on main.

Raspberry Pi (3, 4, 5 or Zero 2)
--------------------------------

Close the bot on the PC first: two at once with the same key would both answer.

1. Copy the folder to the Pi, with your own keys.txt and settings.yaml in it.
2. In that folder on the Pi: bash install-pi.sh
   It gets .NET from Microsoft, and the bot starts with the Pi from then on.

   Stop:     sudo systemctl stop fsc-bot
   Restart:  sudo systemctl restart fsc-bot
   Remove:   sudo systemctl disable --now fsc-bot


The bot only works while it runs, so leave the window open (or put it on a small server).
What it does is in bot.log. Never share keys.txt: with it anybody can change the page.

"FsCopilotBot check folder" only tells which yaml files in a folder it would refuse.
