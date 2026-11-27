#!/usr/bin/env bash
set -euo pipefail

# Build and deploy the API and the Worker on the server (Ubuntu, systemd).
#
# Order of work, so a failed step never leaves production down:
#   1. git pull (fast-forward only) and re-run the updated script,
#   2. dotnet publish into a staging directory while the services keep running,
#   3. stop the services, carry the runtime data over into the staging directory,
#   4. swap: publish -> .publish-previous (kept for --rollback), staging -> publish,
#   5. refresh the systemd units, start the API, wait until it answers, start the Worker.
#
# Runtime data lives in publish/ next to the two application directories (worker-schedule.json,
# importer.db, import-history.db, auth.db, keys/ ...) and is carried over as a whole. Per application only
# logs/ and the legacy worker-run-state.json are carried over; appsettings*.json always come from the repo.

SERVICES=(multicountryfx-api.service multicountryfx-worker.service)
API_SERVICE="multicountryfx-api.service"
WORKER_SERVICE="multicountryfx-worker.service"
API_PROJECT_DIR="MultiCountryFxImporter.Api"
WORKER_PROJECT_DIR="MultiCountryFxImporter.Worker"
API_HEALTH_URL="http://127.0.0.1:5999/"
API_START_TIMEOUT_SECONDS=90

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT_PATH="${ROOT_DIR}/$(basename "${BASH_SOURCE[0]}")"
PUBLISH_DIR="${ROOT_DIR}/publish"
STAGING_DIR="${ROOT_DIR}/.publish-staging"
PREVIOUS_DIR="${ROOT_DIR}/.publish-previous"
FAILED_DIR="${ROOT_DIR}/.publish-failed"
REPO_BACKUP_DIR="${ROOT_DIR}/.deploy-config-backup"
SETUP_SCRIPT="${ROOT_DIR}/scripts/setup-services.sh"
# The tracked worker-schedule.json in the repo root is only a sample; the live one is publish/worker-schedule.json.
TRACKED_SCHEDULE="worker-schedule.json"
# Kept from the previous deployment inside each application directory.
APP_CARRY_OVER=(logs worker-run-state.json)

show_help() {
  cat <<'EOF'
Build and deploy all services (API + Worker). Run as root (sudo).

Usage:
  sudo ./build_all.sh             pull, publish, swap and restart
  sudo ./build_all.sh --skip-pull publish the current checkout without pulling
  sudo ./build_all.sh --rollback  restore the previous deployment (.publish-previous)
  ./build_all.sh -h

Useful commands:
  systemctl status multicountryfx-api.service
  systemctl status multicountryfx-worker.service
  journalctl -u multicountryfx-api.service -f
  journalctl -u multicountryfx-worker.service -f
  systemctl restart multicountryfx-api.service
  systemctl restart multicountryfx-worker.service
EOF
}

git_repo() {
  git -c "safe.directory=${ROOT_DIR}" -C "${ROOT_DIR}" "$@"
}

stop_services() {
  echo "Stopping services..."
  local service
  for service in "${SERVICES[@]}"; do
    systemctl stop "${service}" || true
  done
}

wait_for_api() {
  local waited=0
  echo "Waiting for the API (${API_HEALTH_URL})..."
  while (( waited < API_START_TIMEOUT_SECONDS )); do
    if ! systemctl is-active --quiet "${API_SERVICE}" && (( waited > 10 )); then
      echo "The API service is not running."
      return 1
    fi
    if curl -fsS -o /dev/null --max-time 5 "${API_HEALTH_URL}" 2>/dev/null; then
      echo "The API answers after ${waited}s."
      return 0
    fi
    sleep 3
    waited=$(( waited + 3 ))
  done
  echo "The API did not answer within ${API_START_TIMEOUT_SECONDS}s."
  return 1
}

start_services() {
  echo "Starting services..."
  systemctl start "${API_SERVICE}"
  # The API imports the legacy configuration into importer.db on its first start; let it finish first.
  if ! wait_for_api; then
    journalctl -u "${API_SERVICE}" -n 40 --no-pager || true
    echo ""
    echo "Deployment finished, but the API is not healthy. The Worker was not started."
    echo "Roll back with: sudo ${SCRIPT_PATH} --rollback"
    exit 1
  fi
  systemctl start "${WORKER_SERVICE}"
  sleep 5
  if ! systemctl is-active --quiet "${WORKER_SERVICE}"; then
    journalctl -u "${WORKER_SERVICE}" -n 40 --no-pager || true
    echo ""
    echo "The Worker is not running. Roll back with: sudo ${SCRIPT_PATH} --rollback"
    exit 1
  fi
}

print_status() {
  echo ""
  echo "Service status:"
  local service
  for service in "${SERVICES[@]}"; do
    systemctl status --no-pager --lines=5 "${service}" || true
  done
}

pull_latest() {
  if ! git_repo diff --quiet -- "${TRACKED_SCHEDULE}"; then
    # Older versions of this script copied the live schedule into the repo, which blocks the pull.
    mkdir -p "${REPO_BACKUP_DIR}"
    local backup="${REPO_BACKUP_DIR}/worker-schedule.repo-local.$(date +%Y%m%d%H%M%S).json"
    cp -a "${ROOT_DIR}/${TRACKED_SCHEDULE}" "${backup}"
    echo "Local changes in ${TRACKED_SCHEDULE} saved to ${backup} and discarded."
    git_repo checkout -- "${TRACKED_SCHEDULE}"
  fi
  if [[ -n "$(git_repo status --porcelain --untracked-files=no)" ]]; then
    echo "The checkout has local changes; commit or discard them first:"
    git_repo status --short --untracked-files=no
    exit 1
  fi
  echo "Pulling latest changes..."
  git_repo pull --ff-only
  git_repo log --oneline -1
}

publish_to_staging() {
  echo "Publishing projects into ${STAGING_DIR} (services keep running)..."
  rm -rf "${STAGING_DIR}"
  mkdir -p "${STAGING_DIR}"
  dotnet publish "${ROOT_DIR}/${API_PROJECT_DIR}/${API_PROJECT_DIR}.csproj" -c Release --nologo -o "${STAGING_DIR}/${API_PROJECT_DIR}"
  dotnet publish "${ROOT_DIR}/${WORKER_PROJECT_DIR}/${WORKER_PROJECT_DIR}.csproj" -c Release --nologo -o "${STAGING_DIR}/${WORKER_PROJECT_DIR}"
}

carry_over_runtime_data() {
  if [[ ! -d "${PUBLISH_DIR}" ]]; then
    echo "No previous deployment found; starting with empty runtime data."
    return
  fi
  echo "Carrying over runtime data (databases, key ring, schedule, logs)..."
  local entry name app item
  shopt -s dotglob nullglob
  for entry in "${PUBLISH_DIR}"/*; do
    name="$(basename "${entry}")"
    if [[ "${name}" == "${API_PROJECT_DIR}" || "${name}" == "${WORKER_PROJECT_DIR}" ]]; then
      continue
    fi
    cp -a "${entry}" "${STAGING_DIR}/"
  done
  shopt -u dotglob nullglob
  for app in "${API_PROJECT_DIR}" "${WORKER_PROJECT_DIR}"; do
    for item in "${APP_CARRY_OVER[@]}"; do
      if [[ -e "${PUBLISH_DIR}/${app}/${item}" ]]; then
        rm -rf "${STAGING_DIR}/${app}/${item}"
        cp -a "${PUBLISH_DIR}/${app}/${item}" "${STAGING_DIR}/${app}/${item}"
      fi
    done
  done
  local key_dir
  for key_dir in keys auth-keys; do
    if [[ -d "${STAGING_DIR}/${key_dir}" ]]; then
      chmod 700 "${STAGING_DIR}/${key_dir}"
    fi
  done
}

report_config_changes() {
  local app file
  for app in "${API_PROJECT_DIR}" "${WORKER_PROJECT_DIR}"; do
    for file in appsettings.json appsettings.Production.json; do
      if [[ -f "${PREVIOUS_DIR}/${app}/${file}" ]] && ! cmp -s "${PREVIOUS_DIR}/${app}/${file}" "${PUBLISH_DIR}/${app}/${file}"; then
        echo "Configuration changed: ${app}/${file} (previous copy in ${PREVIOUS_DIR}/${app}/${file})"
      fi
    done
  done
}

deploy() {
  if [[ "${1:-}" != "--skip-pull" ]]; then
    pull_latest
    # Re-run the script from the pulled revision so its own fixes apply to this deployment.
    exec bash "${SCRIPT_PATH}" --skip-pull
  fi

  publish_to_staging
  stop_services
  carry_over_runtime_data

  echo "Switching to the new build..."
  rm -rf "${PREVIOUS_DIR}"
  if [[ -d "${PUBLISH_DIR}" ]]; then
    mv "${PUBLISH_DIR}" "${PREVIOUS_DIR}"
  fi
  mv "${STAGING_DIR}" "${PUBLISH_DIR}"
  chown -R www-data:www-data "${PUBLISH_DIR}"
  report_config_changes

  echo "Refreshing systemd services..."
  bash "${SETUP_SCRIPT}" "${ROOT_DIR}" >/dev/null

  start_services
  print_status
  echo ""
  echo "Deployed $(git_repo log --oneline -1). Previous build kept in ${PREVIOUS_DIR}."
}

rollback() {
  if [[ ! -d "${PREVIOUS_DIR}" ]]; then
    echo "Nothing to roll back to: ${PREVIOUS_DIR} does not exist."
    exit 1
  fi
  stop_services
  echo "Restoring the previous deployment (including its databases)..."
  rm -rf "${FAILED_DIR}"
  if [[ -d "${PUBLISH_DIR}" ]]; then
    mv "${PUBLISH_DIR}" "${FAILED_DIR}"
  fi
  mv "${PREVIOUS_DIR}" "${PUBLISH_DIR}"
  echo "Failed deployment kept in ${FAILED_DIR}."
  start_services
  print_status
}

main() {
  case "${1:-}" in
    -h|--help)
      show_help
      return 0
      ;;
  esac
  if [[ ${EUID} -ne 0 ]]; then
    echo "Run as root: sudo ${SCRIPT_PATH} $*"
    exit 1
  fi
  case "${1:-}" in
    --rollback) rollback ;;
    ""|--skip-pull) deploy "${1:-}" ;;
    *)
      show_help
      exit 1
      ;;
  esac
}

# Everything runs from main so bash has read the whole file before git pull replaces it.
main "$@"
