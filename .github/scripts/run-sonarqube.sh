#!/usr/bin/env bash
set -euo pipefail

container_name="${SONARQUBE_CONTAINER_NAME:-surrealdb-operator-sonarqube}"
image="${SONARQUBE_DOCKER_IMAGE:-sonarqube:lts-community}"
started_local_sonar=false

cleanup() {
  local status=$?
  if [[ "$started_local_sonar" == "true" ]]; then
    if (( status != 0 )); then
      docker logs "$container_name" --tail=200 || true
    fi
    docker rm -f "$container_name" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

json_field() {
  local field="$1"
  python3 -c 'import json, sys; print(json.load(sys.stdin).get(sys.argv[1], ""))' "$field"
}

sonar_status() {
  local body
  body="$(curl -fsS "${SONAR_HOST_URL}/api/system/status" 2>/dev/null || true)"
  if [[ -z "$body" ]]; then
    return 0
  fi
  json_field status <<<"$body" 2>/dev/null || true
}

generate_token() {
  local password="$1"
  local token_name="${SONAR_LOCAL_TOKEN_NAME:-github-actions-${GITHUB_RUN_ID:-local}-$(date +%s)}"
  curl -fsS -u "admin:${password}" \
    -X POST "${SONAR_HOST_URL}/api/user_tokens/generate" \
    --data-urlencode "name=${token_name}"
}

wait_for_sonarqube() {
  local timeout="${SONARQUBE_STARTUP_TIMEOUT_SECONDS:-300}"
  local deadline=$((SECONDS + timeout))
  local status=""

  until [[ "$status" == "UP" ]]; do
    if (( SECONDS >= deadline )); then
      echo "::error::Timed out waiting for local SonarQube to become UP. Last status: ${status:-unreachable}"
      return 1
    fi

    status="$(sonar_status)"
    echo "SonarQube status: ${status:-starting}"
    sleep 5
  done
}

start_local_sonarqube() {
  if ! command -v docker >/dev/null 2>&1 || ! docker info >/dev/null 2>&1; then
    echo "::error::Docker is required to start the local SonarQube fallback."
    exit 1
  fi

  local port="${SONAR_LOCAL_PORT:-9000}"
  SONAR_HOST_URL="${SONAR_LOCAL_HOST_URL:-http://localhost:${port}}"
  export SONAR_HOST_URL

  docker rm -f "$container_name" >/dev/null 2>&1 || true
  docker run -d \
    --name "$container_name" \
    -p "127.0.0.1:${port}:9000" \
    -e SONAR_ES_BOOTSTRAP_CHECKS_DISABLE=true \
    "$image" >/dev/null
  started_local_sonar=true

  wait_for_sonarqube

  local token_json
  token_json="$(generate_token admin 2>/dev/null || true)"
  if [[ -z "$token_json" ]]; then
    local admin_password="Admin-${GITHUB_RUN_ID:-local}-${RANDOM}!"
    curl -fsS -u admin:admin \
      -X POST "${SONAR_HOST_URL}/api/users/change_password" \
      --data-urlencode "login=admin" \
      --data-urlencode "previousPassword=admin" \
      --data-urlencode "password=${admin_password}" >/dev/null
    token_json="$(generate_token "$admin_password")"
  fi

  SONAR_TOKEN="$(json_field token <<<"$token_json")"
  if [[ -z "$SONAR_TOKEN" ]]; then
    echo "::error::Local SonarQube did not return an analysis token."
    exit 1
  fi
  export SONAR_TOKEN
}

if [[ -z "${SONAR_TOKEN:-}" || -z "${SONAR_HOST_URL:-}" ]]; then
  if [[ "${ACT:-}" == "true" ]]; then
    echo "::notice::Skipping SonarQube under act because SONAR_HOST_URL or SONAR_TOKEN was not supplied."
    exit 0
  fi

  if [[ "${SONAR_LOCAL_FALLBACK:-false}" == "true" ]]; then
    echo "::notice::Starting disposable local SonarQube because repository secrets are not configured."
    start_local_sonarqube
  else
    echo "::notice::Skipping SonarQube because SONAR_HOST_URL or SONAR_TOKEN is not configured."
    exit 0
  fi
fi

just sonar
