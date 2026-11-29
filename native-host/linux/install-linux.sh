#!/usr/bin/env bash
set -euo pipefail

HOST_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
C_SRC="$HOST_DIR/dragimage-helper.c"
BIN_PATH="$HOST_DIR/dragimage-helper"
PARENT_BG="$HOST_DIR/../bg_worker.py"
LOCAL_BG="$HOST_DIR/bg_worker.py"
HOST_NAME="com.dragimage.helper"

CHROME_HOSTS_DIR="$HOME/.config/google-chrome/NativeMessagingHosts"
MANIFEST_PATH="$CHROME_HOSTS_DIR/$HOST_NAME.json"

EXTENSION_ID="${1:-}"
if [[ -z "$EXTENSION_ID" && -f "$MANIFEST_PATH" ]]; then
  EXTENSION_ID="$(python3 -c "import json,re,sys; d=json.load(open(sys.argv[1])); o=d.get('allowed_origins',[]); m=re.search(r'chrome-extension://([a-p]{32})/', o[0] if o else ''); print(m.group(1) if m else '')" "$MANIFEST_PATH" 2>/dev/null || true)"
fi

if [[ -z "$EXTENSION_ID" ]]; then
  echo "Para vincular el asistente nativo con Chrome necesitas el ID de la extension DragImage."
  echo "Puedes copiarlo desde chrome://extensions/ o desde el popup de la extension."
  read -r -p "Pega el ID de la extension (32 letras): " EXTENSION_ID
fi

EXTENSION_ID="$(echo "$EXTENSION_ID" | tr -d '[:space:]')"
if [[ ! "$EXTENSION_ID" =~ ^[a-p]{32}$ ]]; then
  echo "Error: ID de extension invalido: '$EXTENSION_ID'. Debe tener 32 letras minusculas (a-p)." >&2
  exit 1
fi

if [[ ! -x "$BIN_PATH" || "$C_SRC" -nt "$BIN_PATH" ]]; then
  if ! command -v gcc >/dev/null 2>&1 || ! pkg-config --exists gtk+-3.0 json-glib-1.0; then
    echo "Error: Se requiere gcc, gtk+-3.0 y json-glib-1.0 para compilar." >&2
    echo "En Ubuntu/Debian ejecuta: sudo apt-get install -y build-essential libgtk-3-dev libjson-glib-dev" >&2
    exit 1
  fi
  pkill -x dragimage-helper >/dev/null 2>&1 || true
  echo "Compilando dragimage-helper (Linux GTK3)..."
  # shellcheck disable=SC2046
  gcc -O2 -Wall -Wextra -o "$BIN_PATH" "$C_SRC" $(pkg-config --cflags --libs gtk+-3.0 json-glib-1.0) -lpthread
  chmod +x "$BIN_PATH"
fi

if [[ -f "$PARENT_BG" ]]; then
  if [[ ! -f "$LOCAL_BG" || "$PARENT_BG" -nt "$LOCAL_BG" ]]; then
    cp "$PARENT_BG" "$LOCAL_BG"
  fi
fi

TARGET_DIRS=(
  "$HOME/.config/google-chrome/NativeMessagingHosts"
)
for PARENT in \
  "$HOME/.config/chromium" \
  "$HOME/.config/BraveSoftware/Brave-Browser" \
  "$HOME/.config/microsoft-edge"; do
  if [[ -d "$PARENT" ]]; then
    TARGET_DIRS+=("$PARENT/NativeMessagingHosts")
  fi
done

for DIR in "${TARGET_DIRS[@]}"; do
  mkdir -p "$DIR"
  cat > "$DIR/$HOST_NAME.json" <<EOF
{
  "name": "$HOST_NAME",
  "description": "DragImage Linux Native Drag Helper",
  "path": "$BIN_PATH",
  "type": "stdio",
  "allowed_origins": [
    "chrome-extension://$EXTENSION_ID/"
  ]
}
EOF
done

echo ""
echo "Asistente nativo de Linux instalado correctamente."
echo "  Ejecutable : $BIN_PATH"
echo "  Manifiesto : $MANIFEST_PATH"
if command -v python3 >/dev/null 2>&1 && [[ -f "$LOCAL_BG" ]]; then
  PY_CHECK="$(python3 "$LOCAL_BG" --check 2>/dev/null || echo '{"ok":false}')"
  echo "  Python IA  : $(command -v python3) ($PY_CHECK)"
fi
echo ""
echo "Ya puedes recargar tus pestanas en Chrome y arrastrar imagenes directamente a GIMP, Krita o tu gestor de archivos."
