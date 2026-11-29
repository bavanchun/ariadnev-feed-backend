#!/usr/bin/env bash
set -euo pipefail
umask 077

secret_file="/run/secrets/rabbitmq_password"
conf_file="/etc/rabbitmq/conf.d/20-secrets.conf"

if [[ ! -r "${secret_file}" ]]; then
  echo "Missing readable secret file: ${secret_file}" >&2
  exit 1
fi

rmq_password="$(tr -d '\r\n' < "${secret_file}")"
if [[ -z "${rmq_password}" ]]; then
  echo "Secret file is empty: ${secret_file}" >&2
  exit 1
fi

{
  printf 'default_user = ariadnev\n'
  printf 'default_pass = %s\n' "${rmq_password}"
  printf 'vm_memory_high_watermark.absolute = 256MiB\n'
} > "${conf_file}"

chmod 600 "${conf_file}"
chown rabbitmq:rabbitmq "${conf_file}"

if [[ $# -eq 0 ]]; then
  set -- rabbitmq-server
fi

exec /usr/local/bin/docker-entrypoint.sh "$@"
