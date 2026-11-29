#!/usr/bin/env bash
set -euo pipefail

HOST_NAME="com.dragimage.helper"
HOST_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

for DIR in \
  "$HOME/.config/google-chrome/NativeMessagingHosts" \
  "$HOME/.config/chromium/NativeMessagingHosts" \
  "$HOME/.config/BraveSoftware/Brave-Browser/NativeMessagingHosts" \
  "$HOME/.config/microsoft-edge/NativeMessagingHosts"; do
  if [[ -f "$DIR/$HOST_NAME.json" ]]; then
    rm -f "$DIR/$HOST_NAME.json"
    echo "Eliminado: $DIR/$HOST_NAME.json"
  fi
done

if [[ -f "$HOST_DIR/dragimage-helper" ]]; then
  rm -f "$HOST_DIR/dragimage-helper"
  echo "Eliminado: $HOST_DIR/dragimage-helper"
fi

echo "Asistente nativo de Linux desinstalado."
