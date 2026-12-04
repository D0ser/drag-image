#!/usr/bin/env bash
# macOS: doble clic en Finder abre Terminal y corre el instalador completo (asistente + Python + IA).
cd "$(dirname "$0")" || exit 1
bash ./native-host/macos/install-macos.sh "$@"
echo
read -r -p "Listo. Pulsa Enter para cerrar..." _
