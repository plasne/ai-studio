#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

if [ "$(uname -s)" = Darwin ] && launchctl list local.ai-studio >/dev/null 2>&1; then
  launchctl remove local.ai-studio
fi

docker compose stop postgres
