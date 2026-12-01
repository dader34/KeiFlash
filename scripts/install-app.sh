#!/bin/sh
# Copies dist/KeiFlash.app into /Applications, replacing the old copy.
# Quits a running KeiFlash first and opens it again afterwards.
#
#   scripts/install-app.sh [destination folder, default /Applications]
set -e
cd "$(dirname "$0")/.."
SRC="dist/KeiFlash.app"
DEST_DIR="${1:-/Applications}"
DEST="$DEST_DIR/KeiFlash.app"
[ -d "$SRC" ] || { echo "no $SRC: run scripts/make-app.sh first"; exit 1; }

was_running=0
if pgrep -x KeiFlash >/dev/null; then
    was_running=1
    osascript -e 'tell application id "app.keiflash" to quit' >/dev/null 2>&1 || true
    for _ in 1 2 3 4 5 6 7 8 9 10; do
        pgrep -x KeiFlash >/dev/null || break
        sleep 1
    done
    if pgrep -x KeiFlash >/dev/null; then
        echo "KeiFlash is still running (busy?); quit it and run scripts/install-app.sh again"
        exit 1
    fi
fi

rm -rf "$DEST.new"
ditto "$SRC" "$DEST.new"
rm -rf "$DEST"
mv "$DEST.new" "$DEST"
xattr -dr com.apple.quarantine "$DEST" 2>/dev/null || true
echo "installed $DEST"

if [ "$was_running" = 1 ]; then
    sleep 1
    open "$DEST" || echo "could not reopen KeiFlash; open it from Applications"
fi
exit 0
