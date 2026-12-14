#!/bin/sh
# Installs VncSuite for the current user, so that launchers list it. Run again to update.
# "install.sh --remove" takes it out.
set -e
here=$(dirname "$(readlink -f "$0")")
bin="$HOME/.local/bin/vncsuite"
data="${XDG_DATA_HOME:-$HOME/.local/share}"
entry="$data/applications/vncsuite.desktop"
icon="$data/icons/hicolor/scalable/apps/vncsuite.svg"

if [ "${1:-}" = "--remove" ]; then
    rm -f "$bin" "$entry" "$icon"
    echo "Removed."
    exit 0
fi

install -Dm755 "$here/vncsuite" "$bin"
install -Dm644 "$here/vncsuite.svg" "$icon"
mkdir -p "$(dirname "$entry")"
# The full path, because launchers do not always have ~/.local/bin in their PATH.
sed "s|^Exec=.*|Exec=\"$bin\"|" "$here/vncsuite.desktop" > "$entry"
echo "Installed to $bin. It is listed in your launcher as \"VNC\"."
