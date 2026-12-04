#!/usr/bin/env bash
set -euo pipefail

HOST_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SWIFT_SRC="$HOST_DIR/DragImageHelper.swift"
BIN_PATH="$HOST_DIR/DragImageHelper"
PARENT_BG="$HOST_DIR/../bg_worker.py"
LOCAL_BG="$HOST_DIR/bg_worker.py"
PARENT_REQ="$HOST_DIR/../requirements.txt"
LOCAL_REQ="$HOST_DIR/requirements.txt"
HOST_NAME="com.dragimage.helper"
DRAG_HOME="$HOME/.dragimage"
VENV_DIR="$DRAG_HOME/venv"
VENV_PY="$VENV_DIR/bin/python3"

CHROME_HOSTS_DIR="$HOME/Library/Application Support/Google/Chrome/NativeMessagingHosts"
MANIFEST_PATH="$CHROME_HOSTS_DIR/$HOST_NAME.json"

AI_ONLY=0
AUTO_YES=0
EXTENSION_ID=""

for ARG in "$@"; do
  case "$ARG" in
    --ai-only) AI_ONLY=1 ;;
    -y|--yes) AUTO_YES=1 ;;
    *)
      if [[ -z "$EXTENSION_ID" ]]; then
        EXTENSION_ID="$ARG"
      fi
      ;;
  esac
done

is_valid_python() {
  local PY_BIN="$1"
  [[ -x "$PY_BIN" ]] || return 1
  "$PY_BIN" -c "import sys; sys.exit(0 if (3, 10) <= sys.version_info[:2] <= (3, 13) else 1)" >/dev/null 2>&1
}

find_system_python() {
  if is_valid_python "$VENV_PY"; then
    echo "$VENV_PY"
    return 0
  fi
  # onnxruntime only ships wheels up to 3.13, so prefer versioned binaries over the default python3
  for CAND in /opt/homebrew/bin/python3.{13,12,11,10} /usr/local/bin/python3.{13,12,11,10} /opt/homebrew/bin/python3 /usr/local/bin/python3 "$(command -v python3 2>/dev/null || true)"; do
    if [[ -n "$CAND" ]] && is_valid_python "$CAND"; then
      echo "$CAND"
      return 0
    fi
  done
  return 1
}

install_latest_python_macos() {
  echo "" >&2
  echo "No se detecto Python 3.10-3.13 en este Mac (onnxruntime aun no soporta versiones mas nuevas)." >&2
  if [[ "$AUTO_YES" -eq 0 ]]; then
    read -r -p "Deseas instalar la ultima version de Python ahora? [S/n]: " ANS
    ANS_LOW="$(echo "$ANS" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
    if [[ -n "$ANS_LOW" && "$ANS_LOW" != "s" && "$ANS_LOW" != "si" && "$ANS_LOW" != "y" && "$ANS_LOW" != "yes" ]]; then
      return 1
    fi
  fi

  if command -v brew >/dev/null 2>&1; then
    echo "Instalando Python oficial via Homebrew..." >&2
    brew install python@3.13 >&2 || true
    if find_system_python >/dev/null; then
      find_system_python
      return 0
    fi
  fi

  echo "Abriendo pagina oficial de descarga de Python para macOS..." >&2
  open "https://www.python.org/downloads/macos/" >/dev/null 2>&1 || true
  echo "1. Descarga e instala Python .pkg desde python.org." >&2
  read -r -p "2. Cuando termine, presiona Enter aqui para continuar..." _ </dev/tty || true
  find_system_python || return 1
}

install_ai_dependencies() {
  echo ""
  echo "=== Configurando IA local (rembg + Super-Resolucion GPU) ==="
  local BG_SCRIPT="$LOCAL_BG"
  [[ -f "$BG_SCRIPT" ]] || BG_SCRIPT="$PARENT_BG"
  [[ -f "$BG_SCRIPT" ]] || return 0

  local REQ_FILE="$LOCAL_REQ"
  [[ -f "$REQ_FILE" ]] || REQ_FILE="$PARENT_REQ"

  local PY_BIN=""
  PY_BIN="$(find_system_python || true)"
  if [[ -z "$PY_BIN" ]]; then
    PY_BIN="$(install_latest_python_macos || true)"
  fi
  if [[ -z "$PY_BIN" ]]; then
    echo "Python no disponible. El estante funcionara en modo Original."
    return 0
  fi

  echo "Python detectado: $PY_BIN"
  local TARGET_PY="$PY_BIN"
  if [[ "$PY_BIN" != "$VENV_PY" ]]; then
    mkdir -p "$DRAG_HOME"
    if ! is_valid_python "$VENV_PY"; then
      echo "Creando entorno aislado de IA en $VENV_DIR..."
      "$PY_BIN" -m venv --clear "$VENV_DIR" || true
    fi
    if is_valid_python "$VENV_PY"; then
      TARGET_PY="$VENV_PY"
    fi
  fi

  if ! "$TARGET_PY" "$BG_SCRIPT" --check >/dev/null 2>&1; then
    echo "Instalando paquetes IA (rembg, onnxruntime, pillow, numpy, scipy)..."
    "$TARGET_PY" -m pip install --upgrade pip || true
    if [[ -f "$REQ_FILE" ]]; then
      "$TARGET_PY" -m pip install -r "$REQ_FILE"
    else
      "$TARGET_PY" -m pip install rembg onnxruntime pillow numpy scipy
    fi
  fi

  if "$TARGET_PY" "$BG_SCRIPT" --check >/dev/null 2>&1; then
    echo "Descargando/verificando modelos IA (isnet-general-use + upscayl-ncnn)..."
    "$TARGET_PY" "$BG_SCRIPT" --warmup >/dev/null 2>&1 || true
    echo "IA local lista en: $TARGET_PY"
  else
    echo "Aviso: no se pudieron verificar los paquetes IA."
  fi
}

if [[ -f "$PARENT_BG" ]] && [[ ! -f "$LOCAL_BG" || "$PARENT_BG" -nt "$LOCAL_BG" ]]; then
  cp "$PARENT_BG" "$LOCAL_BG"
fi
if [[ -f "$PARENT_REQ" ]] && [[ ! -f "$LOCAL_REQ" || "$PARENT_REQ" -nt "$LOCAL_REQ" ]]; then
  cp "$PARENT_REQ" "$LOCAL_REQ"
fi

if [[ "$AI_ONLY" -eq 0 ]]; then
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
fi

install_ai_dependencies

echo ""
echo "Ya puedes recargar tus pestanas en Chrome y arrastrar imagenes directamente a Photoshop o Finder."
