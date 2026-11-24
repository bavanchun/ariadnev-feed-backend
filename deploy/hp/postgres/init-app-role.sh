#!/usr/bin/env bash
set -euo pipefail
umask 077

secret_file="/run/secrets/postgres_app_password"
if [[ ! -r "${secret_file}" ]]; then
  echo "Missing readable secret file: ${secret_file}" >&2
  exit 1
fi

app_password="$(tr -d '\r\n' < "${secret_file}")"
if [[ -z "${app_password}" ]]; then
  echo "Secret file is empty: ${secret_file}" >&2
  exit 1
fi
escaped_password="${app_password//\'/\'\'}"

{
  cat <<'EOSQL'
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ariadnev_app') THEN
    CREATE ROLE ariadnev_app WITH LOGIN;
  END IF;
END
$$;
EOSQL
  printf "ALTER ROLE ariadnev_app WITH NOSUPERUSER NOCREATEDB NOCREATEROLE LOGIN PASSWORD '%s';\n" "${escaped_password}"
  printf 'ALTER DATABASE :"target_db" OWNER TO ariadnev_app;\n'
  printf 'CREATE EXTENSION IF NOT EXISTS vector;\n'
} | psql -v ON_ERROR_STOP=1 \
  --username "${POSTGRES_USER}" \
  --dbname "${POSTGRES_DB}" \
  --set=target_db="${POSTGRES_DB}"
