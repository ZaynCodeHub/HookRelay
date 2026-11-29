#!/usr/bin/env bash
set -Eeuo pipefail
cd "$(dirname "$0")/.."
umask 077
destination=${1:-backups}
mkdir -p "$destination"
stamp=$(date -u +%Y%m%dT%H%M%SZ)
compose=(docker compose)
if [[ "${HOOKRELAY_COMPOSE_MODE:-development}" == production ]]; then
  if [[ -z "${RELEASE_SHA:-}" && -s .deployment/current ]]; then
    export RELEASE_SHA="$(<.deployment/current)"
  fi
  compose+=(--env-file .env.production -f docker-compose.production.yml)
fi
scratch=$(mktemp "$destination/.hookrelay-$stamp.XXXXXXXX")
trap 'rm -f "$scratch"' EXIT
"${compose[@]}" exec -T postgres pg_dump -U hookrelay --format=custom --no-owner --no-privileges hookrelay > "$scratch"
"${compose[@]}" exec -T postgres pg_restore --list < "$scratch" >/dev/null
out="$destination/hookrelay-$stamp.dump"
[[ ! -e "$out" ]] || { printf 'Backup already exists for %s\n' "$stamp" >&2; exit 1; }
mv "$scratch" "$out"
(cd "$destination"; sha256sum "hookrelay-$stamp.dump" > "hookrelay-$stamp.dump.sha256")
archives=("$out" "$out.sha256")
if [[ "${HOOKRELAY_COMPOSE_MODE:-development}" == production ]]; then
  keyring_dir=$("${compose[@]}" config --format json | jq -er '.services.api.volumes[] | select(.target == "/var/lib/hookrelay/keys").source')
  keyring_archive="$destination/hookrelay-$stamp.keys.tgz"
  # The API encrypts these key files with the separately escrowed PKCS#12 certificate.
  tar -C "$keyring_dir" -czf "$keyring_archive" .
  (cd "$destination"; sha256sum "hookrelay-$stamp.keys.tgz" > "hookrelay-$stamp.keys.tgz.sha256")
  archives+=("$keyring_archive" "$keyring_archive.sha256")
fi
if [[ -n "${HOOKRELAY_BACKUP_AZURE_ACCOUNT:-}" ]]; then
  # Azure VM system-assigned identity needs Storage Blob Data Contributor on the container.
  az login --identity --allow-no-subscriptions >/dev/null
  for file in "${archives[@]}"; do
    az storage blob upload --auth-mode login --account-name "$HOOKRELAY_BACKUP_AZURE_ACCOUNT" \
      --container-name "${HOOKRELAY_BACKUP_AZURE_CONTAINER:-backups}" \
      --name "$(basename "$file")" --file "$file" --overwrite false --only-show-errors >/dev/null
  done
fi
printf 'Created %s\n' "$out"
