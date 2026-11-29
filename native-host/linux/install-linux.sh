#!/usr/bin/env bash
set -euo pipefail

HOST_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
C_SRC="$HOST_DIR/dragimage-helper.c"
BIN_PATH="$HOST_DIR/dragimage-helper"
PARENT_BG="$HOST_DIR/../bg_worker.py"
LOCAL_BG="$HOST_DIR/bg_worker.py"
PARENT_REQ="$HOST_DIR/../requirements.txt"
LOCAL_REQ="$HOST_DIR/requirements.txt"
HOST_NAME="com.dragimage.helper"
DRAG_HOME="$HOME/.dragimage"
VENV_DIR="$DRAG_HOME/venv"
VENV_PY="$VENV_DIR/bin/python3"

CHROME_HOSTS_DIR="$HOME/.config/google-chrome/NativeMessagingHosts"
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
  "$PY_BIN" -c "import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)" >/dev/null 2>&1
}

find_system_python() {
  if is_valid_python "$VENV_PY"; then
    echo "$VENV_PY"
    return 0
  fi
  for CAND in "$(command -v python3 2>/dev/null || true)" /usr/bin/python3 /usr/local/bin/python3; do
    if [[ -n "$CAND" ]] && is_valid_python "$CAND"; then
      echo "$CAND"
      return 0
    fi
  done
  return 1
}

install_latest_python_linux() {
  echo "" >&2
  echo "No se detecto Python >= 3.10 (o falta python3-venv) en este sistema." >&2
  if [[ "$AUTO_YES" -eq 0 ]]; then
    read -r -p "Deseas instalar Python 3 + venv/pip con el gestor de tu distro? [S/n]: " ANS
    ANS_LOW="$(echo "$ANS" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
    if [[ -n "$ANS_LOW" && "$ANS_LOW" != "s" && "$ANS_LOW" != "si" && "$ANS_LOW" != "y" && "$ANS_LOW" != "yes" ]]; then
      return 1
    fi
  fi

  if command -v apt-get >/dev/null 2>&1; then
    sudo apt-get update >&2 && sudo apt-get install -y python3 python3-venv python3-pip >&2 || true
  elif command -v dnf >/dev/null 2>&1; then
    sudo dnf install -y python3 python3-pip >&2 || true
  elif command -v pacman >/dev/null 2>&1; then
    sudo pacman -Sy --noconfirm python python-pip >&2 || true
  elif command -v zypper >/dev/null 2>&1; then
    sudo zypper install -y python3 python3-pip >&2 || true
  else
    xdg-open "https://www.python.org/downloads/source/" >/dev/null 2>&1 || true
    read -r -p "Instala Python 3.10+ y presiona Enter para continuar..." _ </dev/tty || true
  fi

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
    PY_BIN="$(install_latest_python_linux || true)"
  fi
  if [[ -z "$PY_BIN" ]]; then
    echo "Python no disponible. El estante funcionara en modo Original."
    return 0
  fi

  echo "Python detectado: $PY_BIN"
  local TARGET_PY="$PY_BIN"
  if [[ "$PY_BIN" != "$VENV_PY" ]]; then
    mkdir -p "$DRAG_HOME"
    if [[ ! -x "$VENV_PY" ]]; then
      echo "Creando entorno aislado de IA en $VENV_DIR..."
      "$PY_BIN" -m venv "$VENV_DIR" || true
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
fi

install_ai_dependencies

echo ""
echo "Ya puedes recargar tus pestanas en Chrome y arrastrar imagenes directamente a GIMP, Krita o tu gestor de archivos."
