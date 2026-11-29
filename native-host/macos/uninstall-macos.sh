#!/usr/bin/env bash
set -euo pipefail

HOST_NAME="com.dragimage.helper"
HOST_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

for DIR in \
  "$HOME/Library/Application Support/Google/Chrome/NativeMessagingHosts" \
  "$HOME/Library/Application Support/Chromium/NativeMessagingHosts" \
  "$HOME/Library/Application Support/BraveSoftware/Brave-Browser/NativeMessagingHosts" \
  "$HOME/Library/Application Support/Microsoft Edge/NativeMessagingHosts"; do
  if [[ -f "$DIR/$HOST_NAME.json" ]]; then
    rm -f "$DIR/$HOST_NAME.json"
    echo "Eliminado: $DIR/$HOST_NAME.json"
  fi
done

if [[ -f "$HOST_DIR/DragImageHelper" ]]; then
  rm -f "$HOST_DIR/DragImageHelper"
  echo "Eliminado: $HOST_DIR/DragImageHelper"
fi

echo "Asistente nativo de macOS desinstalado."
