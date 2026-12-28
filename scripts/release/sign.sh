#!/bin/bash
# Signs a release once GitHub has built it, so installs will update themselves to it.
#
#   scripts/release/sign.sh v0.24.0
#
# It signs the list of fingerprints the release workflow made (SHA256SUMS), after checking that the release was built from the
# same commit as the tag here, and that the files on GitHub are the ones on the list.
set -eu
TAG="${1:?Usage: scripts/release/sign.sh v0.24.0}"
REPO="${ARI_RELEASE_REPO:-ari-labz/A.R.I}"
KEY="${ARI_RELEASE_KEY:-$HOME/.ari-release/key.pem}"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
[ -f "$KEY" ] || { echo "No release key at $KEY."; exit 1; }
W="$(mktemp -d)"; trap 'rm -rf "$W"' EXIT

HERE="$(git -C "$ROOT" rev-parse "refs/tags/$TAG^{commit}")"
THERE="$(gh api "repos/$REPO/commits/$TAG" --jq .sha)"
[ "$HERE" = "$THERE" ] || { echo "$TAG is $HERE here but $THERE on GitHub. Not signed."; exit 1; }

gh release download "$TAG" --repo "$REPO" --pattern SHA256SUMS --dir "$W"
gh api "repos/$REPO/releases/tags/$TAG" --jq '.assets[] | select(.name | startswith("SHA256SUMS") | not) | "\(.digest | ltrimstr("sha256:"))  \(.name)"' | sort > "$W/github"
sort "$W/SHA256SUMS" > "$W/listed"
diff "$W/listed" "$W/github" || { echo "The files on GitHub aren't the ones on the list. Not signed."; exit 1; }
if grep -vq "  ARI_Server_${TAG}_" "$W/listed"; then echo "The list names a file that isn't from $TAG. Not signed."; exit 1; fi

openssl dgst -sha256 -sign "$KEY" -out "$W/SHA256SUMS.sig" "$W/SHA256SUMS"
# The app checks with the public key in the code, so a signature that doesn't fit it is useless.
openssl ec -in "$KEY" -pubout 2>/dev/null > "$W/pub.pem"
python3 - "$ROOT/ARI.Core/release-key.pub.pem" "$W/pub.pem" <<'PY' || { echo "This key isn't the one built into the app. Not signed."; exit 1; }
import sys
sys.exit(open(sys.argv[2]).read().strip() not in open(sys.argv[1]).read())
PY
openssl dgst -sha256 -verify "$W/pub.pem" -signature "$W/SHA256SUMS.sig" "$W/SHA256SUMS"
cat "$W/SHA256SUMS"
gh release upload "$TAG" --repo "$REPO" "$W/SHA256SUMS.sig" --clobber
echo "Signed $TAG. Installs can update to it now."
