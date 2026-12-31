#!/bin/bash
# Installs the bot on a Raspberry Pi: gets .NET from Microsoft and starts the bot with the Pi.
set -e
cd "$(dirname "$(readlink -f "$0")")"
here="$PWD"

case "$(uname -m)" in
  aarch64|armv7l|x86_64) ;;
  *) echo "This Pi is too old for .NET ($(uname -m)). A Pi 3, 4, 5 or Zero 2 works."; exit 1 ;;
esac
if [ "$(id -u)" = 0 ]; then echo "Run it as your normal user, without sudo."; exit 1; fi

ready() { grep -Eq "^$1=.{20,}" keys.txt 2>/dev/null; }
if ! ready discord || ! ready github; then echo "keys.txt needs both keys first, see README.txt"; exit 1; fi
chmod 600 keys.txt

# A 32-bit system from before 2023 can't run anything newer than .NET 8.
version=10.0
if [ "$(getconf LONG_BIT)" = 32 ]; then
  libc=$(getconf GNU_LIBC_VERSION | awk '{print $2}')
  if [ "$(printf '%s\n' "$libc" 2.35 | sort -V | head -n 1)" != 2.35 ]; then version=8.0; fi
fi

# in the bot's own folder, so it can't mix with another .NET on this Pi
dotnet="$here/dotnet/dotnet"
if ! "$dotnet" --list-runtimes 2>/dev/null | grep -q "NETCore.App ${version%.*}\."; then
  echo "Getting .NET $version from Microsoft..."
  rm -rf "$here/dotnet"
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
  bash dotnet-install.sh --channel "$version" --runtime dotnet --install-dir "$here/dotnet" --no-path
  rm dotnet-install.sh
fi
if ! "$dotnet" --list-runtimes; then echo ".NET doesn't run on this system, see the line above."; exit 1; fi

echo "Starting the bot with the Pi (this asks for your password)..."
sudo tee /etc/systemd/system/fsc-bot.service > /dev/null <<END
[Unit]
Description=FS Copilot profile bot
Wants=network-online.target
After=network-online.target

[Service]
User=$(id -un)
WorkingDirectory=$here
ExecStart="$dotnet" "$here/FsCopilotBot.dll"
Restart=on-failure
RestartSec=180

[Install]
WantedBy=multi-user.target
END
before=$(cat bot.log 2>/dev/null | wc -l)
sudo systemctl daemon-reload
sudo systemctl enable fsc-bot
sudo systemctl restart fsc-bot

echo "Waiting for the bot..."
for i in $(seq 1 45); do
  sleep 1
  if [ -f bot.log ] && tail -n +"$((before + 1))" bot.log | grep -Eq "are ready|on the server yet|Stopped"; then break; fi
done
if [ -f bot.log ] && [ "$(wc -l < bot.log)" -gt "$before" ]; then
  tail -n +"$((before + 1))" bot.log
else
  echo "The bot didn't start. This is why:"
  journalctl -u fsc-bot -n 15 --no-pager
  exit 1
fi
echo
echo "What it does: tail -f \"$here/bot.log\""
