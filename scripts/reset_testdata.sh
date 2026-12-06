#!/bin/sh
# Controlled restore of the test data (non-Windows / CI equivalent
# of scripts/reset_testdata.ps1). Re-runs the idempotent seed script.
set -e
DIR="$(cd "$(dirname "$0")/.." && pwd)"
docker compose -f "$DIR/docker-compose.yml" exec -T postgres \
    psql --single-transaction -v ON_ERROR_STOP=1 -U shop_admin -d shopdb -f - < "$DIR/db/init/03_seed.sql"
echo "Test data restored to the initial seed state."
