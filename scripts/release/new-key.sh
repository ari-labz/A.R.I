#!/bin/bash
# Makes the key that signs releases. Run it once, on the maintainer's own machine.
#
# The private key stays in ~/.ari-release and never goes near GitHub. BACK IT UP somewhere safe: without it, installs can't
# update themselves again and everyone has to install the next version by hand.
# The public key goes in ARI.Core/release-key.pub.pem, which is committed and built into the app.
#
# To replace a key: run this with --add, release once signed with the OLD key (that version trusts both), then switch.
set -eu
umask 077
DIR="${ARI_RELEASE_KEY_DIR:-$HOME/.ari-release}"
PUB="$(cd "$(dirname "$0")/../.." && pwd)/ARI.Core/release-key.pub.pem"
KEY="$DIR/key.pem"
if [ "${1:-}" = "--add" ]; then KEY="$DIR/key-new.pem"; elif [ -e "$PUB" ]; then echo "There is already a release key ($PUB). Use --add to bring in a second one."; exit 1; fi
[ -e "$KEY" ] && { echo "$KEY already exists, so nothing was changed."; exit 1; }
mkdir -p "$DIR"
openssl ecparam -name prime256v1 -genkey -noout -out "$KEY"
openssl ec -in "$KEY" -pubout 2>/dev/null >> "$PUB"
chmod 644 "$PUB"
echo "Private key: $KEY   <- back this up, and never share or upload it"
echo "Public key:  $PUB   <- commit this"
