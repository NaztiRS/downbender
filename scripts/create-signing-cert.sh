#!/usr/bin/env bash
# Creates, once, the self-signed certificate that signs the macOS app (scripts/bundle.sh).
#
# macOS ties Full Disk Access to the app's signature. Ad hoc, that is the exact hash of one build,
# so each update silently lost the permission. With this certificate it is the bundle ID plus the
# certificate, the same in every version. Keep it: a new certificate is a new identity, and
# everyone would have to remove and add Downbender in Full Disk Access once more.
#
# Free, no Apple account; Gatekeeper treats the app exactly as before (not notarized).
set -euo pipefail

NAME="${DOWNBENDER_SIGN_IDENTITY:-Downbender}"
KEYCHAIN="$HOME/Library/Keychains/login.keychain-db"

IDENTITIES="$(security find-identity -p codesigning)"
if grep -qF "\"$NAME\"" <<<"$IDENTITIES"; then
  echo "The \"$NAME\" signing certificate already exists; nothing to do."
  exit 0
fi

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

cat >"$WORK/cert.cnf" <<EOF
[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = $NAME
[ext]
basicConstraints = critical, CA:false
keyUsage = critical, digitalSignature
extendedKeyUsage = critical, codeSigning
subjectKeyIdentifier = hash
EOF

# The system LibreSSL on purpose: its .p12 encryption is the one `security import` reads.
/usr/bin/openssl req -x509 -newkey rsa:2048 -nodes -days 7300 -sha256 \
  -config "$WORK/cert.cnf" -keyout "$WORK/key.pem" -out "$WORK/cert.pem" 2>/dev/null
PASS="$(/usr/bin/openssl rand -hex 16)"
/usr/bin/openssl pkcs12 -export -name "$NAME" -inkey "$WORK/key.pem" -in "$WORK/cert.pem" \
  -out "$WORK/identity.p12" -passout "pass:$PASS"
security import "$WORK/identity.p12" -k "$KEYCHAIN" -P "$PASS" -T /usr/bin/codesign

echo "Created the \"$NAME\" signing certificate in the login keychain (valid 20 years)."
echo "Back it up: Keychain Access → My Certificates → $NAME → Export."
