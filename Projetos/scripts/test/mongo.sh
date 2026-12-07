#!/usr/bin/env bash
# Runs the MongoDB log destination tests against a real server (e.g. the local "mongo" compose profile).
# FINANCEIRO_TEST_MONGO_CONNECTION needs a user allowed to create and drop the financeiro_logs_test_* databases;
# each run uses a disposable database that is dropped at the end.
set -euo pipefail
project_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
: "${FINANCEIRO_TEST_MONGO_CONNECTION:?Set FINANCEIRO_TEST_MONGO_CONNECTION to a MongoDB connection string}"
cd "$project_root"
dotnet test tests/Financeiro.Logging.IntegrationTests --no-restore --configuration Release
