#!/usr/bin/env bash
set -euo pipefail

HOST_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SWIFT_SRC="$HOST_DIR/DragImageHelper.swift"
BIN_PATH="$HOST_DIR/DragImageHelper"
PARENT_BG="$HOST_DIR/../bg_worker.py"
LOCAL_BG="$HOST_DIR/bg_worker.py"
HOST_NAME="com.dragimage.helper"

CHROME_HOSTS_DIR="$HOME/Library/Application Support/Google/Chrome/NativeMessagingHosts"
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

if [[ ! -x "$BIN_PATH" || "$SWIFT_SRC" -nt "$BIN_PATH" ]]; then
  if ! command -v swiftc >/dev/null 2>&1; then
    echo "Error: No se encontro 'swiftc'. Instala Xcode Command Line Tools con: xcode-select --install" >&2
    exit 1
  fi
  pkill -x DragImageHelper >/dev/null 2>&1 || true
  echo "Compilando DragImageHelper (macOS Swift/AppKit)..."
  swiftc -O -framework AppKit -framework Foundation -o "$BIN_PATH" "$SWIFT_SRC"
  chmod +x "$BIN_PATH"
fi

if [[ -f "$PARENT_BG" ]]; then
  if [[ ! -f "$LOCAL_BG" || "$PARENT_BG" -nt "$LOCAL_BG" ]]; then
    cp "$PARENT_BG" "$LOCAL_BG"
  fi
fi

TARGET_DIRS=(
  "$HOME/Library/Application Support/Google/Chrome/NativeMessagingHosts"
)
for PARENT in \
  "$HOME/Library/Application Support/Chromium" \
  "$HOME/Library/Application Support/BraveSoftware/Brave-Browser" \
  "$HOME/Library/Application Support/Microsoft Edge"; do
  if [[ -d "$PARENT" ]]; then
    TARGET_DIRS+=("$PARENT/NativeMessagingHosts")
  fi
done

for DIR in "${TARGET_DIRS[@]}"; do
  mkdir -p "$DIR"
  cat > "$DIR/$HOST_NAME.json" <<EOF
{
  "name": "$HOST_NAME",
  "description": "DragImage macOS Native Drag Helper",
  "path": "$BIN_PATH",
  "type": "stdio",
  "allowed_origins": [
    "chrome-extension://$EXTENSION_ID/"
  ]
}
EOF
done

echo ""
echo "Asistente nativo de macOS instalado correctamente."
echo "  Ejecutable : $BIN_PATH"
echo "  Manifiesto : $MANIFEST_PATH"
if command -v python3 >/dev/null 2>&1 && [[ -f "$LOCAL_BG" ]]; then
  PY_CHECK="$(python3 "$LOCAL_BG" --check 2>/dev/null || echo '{"ok":false}')"
  echo "  Python IA  : $(command -v python3) ($PY_CHECK)"
fi
echo ""
echo "Ya puedes recargar tus pestanas en Chrome y arrastrar imagenes directamente a Photoshop o Finder."
