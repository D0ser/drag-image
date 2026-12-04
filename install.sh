#!/usr/bin/env bash
# Linux: ./install.sh instala el asistente nativo + Python + IA en un paso.
cd "$(dirname "$0")" || exit 1
exec bash ./native-host/linux/install-linux.sh "$@"
