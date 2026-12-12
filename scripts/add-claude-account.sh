#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

case "${1:-}" in
  ''|*[!a-zA-Z0-9_-]*)
    printf '%s\n' 'Usage: ./scripts/add-claude-account.sh <account-id> [display name]' >&2
    exit 1 ;;
esac

if [ "${#1}" -gt 57 ]; then
  printf '%s\n' 'The account ID must use at most 57 characters.' >&2
  exit 1
fi

command -v claude >/dev/null
profile_id="claude-$1"
profile_home="$PWD/.local/claude-profiles/$1"
config_file="${STUDIO_LOCAL_PROFILES:-relay.local.json}"
umask 077
mkdir -p "$profile_home"

# The browser may already be signed in. Check the account shown before you authorize.
env -u ANTHROPIC_API_KEY -u ANTHROPIC_AUTH_TOKEN -u CLAUDE_CODE_OAUTH_TOKEN \
  CLAUDE_CONFIG_DIR="$profile_home" claude auth login

exec dotnet run --project Studio/Studio.csproj -- --add-claude-profile "$profile_id" "${2:-Claude $1}" "$profile_home" "$config_file"
