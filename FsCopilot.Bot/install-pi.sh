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

dotnet="$HOME/.dotnet/dotnet"
if ! "$dotnet" --list-runtimes 2>/dev/null | grep -q "NETCore.App 10\."; then
  echo "Getting .NET 10 from Microsoft..."
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
  bash dotnet-install.sh --channel 10.0 --runtime dotnet
  rm dotnet-install.sh
fi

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
sudo systemctl daemon-reload
sudo systemctl enable fsc-bot
sudo systemctl restart fsc-bot
sleep 8
tail -n 5 bot.log
echo
echo "Done. What it does: tail -f \"$here/bot.log\""
