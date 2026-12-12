#!/bin/sh
set -eu

cd "$(dirname "$0")/.."

if ! docker compose version >/dev/null 2>&1 || ! docker info >/dev/null 2>&1; then
  printf '%s\n' 'Start Docker with Compose support, then run this command again.' >&2
  exit 1
fi

if [ ! -f .env ]; then
  password=$(openssl rand -hex 32)
  (umask 077; set -C; cat > .env <<ENV
BIND_HOST=127.0.0.1
PORT=4317
POSTGRES_PORT=55432
POSTGRES_PASSWORD=$password
DATABASE_URL=postgresql://ai_studio:$password@127.0.0.1:55432/ai_studio
ENV
  )
fi

docker compose up -d --wait postgres
if [ "${1:-}" = '--database-only' ]; then
  exit 0
fi

exec dotnet run --project Studio/Studio.csproj -- "$@"
