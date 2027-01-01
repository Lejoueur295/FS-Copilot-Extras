#!/usr/bin/env bash
# Signs a release, so the app can tell it's ours (AppUpdate.cs). Run it on your own PC, in Git Bash. Keep the key file
# off GitHub, secrets included: it's there for the day someone else gets into the GitHub account.
#
#   Once:            bash .github/sign-release.sh new-key my-key.pem
#                    and put the line it prints into SigningKey in FsCopilot/AppUpdate.cs
#   Each release:    bash .github/sign-release.sh FS-Copilot-1.5.4.zip my-key.pem
#                    and upload FS-Copilot-1.5.4.zip.sig next to the zip, before publishing the release
set -euo pipefail

[ $# -eq 2 ] || { sed -n '2,8p' "$0"; exit 1; }

if [ "$1" = new-key ]; then
  [ ! -e "$2" ] || { echo "$2 exists already, nothing done"; exit 1; }
  (umask 077; openssl ecparam -name prime256v1 -genkey -noout -out "$2")
  openssl ec -in "$2" -pubout -outform DER 2> /dev/null | openssl base64 -A
  echo
  exit
fi

name=$(basename "$1")
[[ "$name" =~ ^FS-Copilot-([0-9]+(\.[0-9]+)+)\.zip$ ]] || { echo "The app only takes FS-Copilot-<version>.zip, not $name"; exit 1; }
sha=$(openssl dgst -sha256 -r "$1" | cut -d' ' -f1)
printf 'FS Copilot %s %s' "${BASH_REMATCH[1]}" "$sha" | openssl dgst -sha256 -sign "$2" | openssl base64 -A > "$1.sig"
echo "Made $1.sig"
