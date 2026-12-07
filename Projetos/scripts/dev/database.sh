#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
provider="${1:?Usage: database.sh postgres|sqlserver|mongo}"
case "$provider" in postgres|sqlserver|mongo) ;; *) echo "Invalid provider" >&2; exit 2 ;; esac
cd "$project_root/infra"
if [ "$provider" = mongo ]; then
  # O compose aceita estas chaves vazias para não exigir MongoDB de quem usa só o banco relacional.
  for key in MONGO_ROOT_PASSWORD MONGO_LOG_WRITER_PASSWORD MONGO_LOG_READER_PASSWORD; do
    if ! grep -Eq "^${key}=.+" .env 2>/dev/null; then
      echo "Set ${key} in Projetos/infra/.env before starting the mongo profile." >&2
      exit 2
    fi
  done
fi
docker compose --env-file images.env --env-file .env --profile "$provider" up -d --wait "$provider"
