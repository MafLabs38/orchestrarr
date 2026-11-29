#!/usr/bin/env bash
# The events of the test-bed repositories, forwarded to a control plane that the forge cannot reach (a sandbox on a private network): GitHub's own tool (`gh webhook forward`, the extension cli/gh-webhook)
# opens an outgoing connection per repository and sends each event to the local route of the events, signed with the secret (ADR 0060). Nothing is opened to the internet. A development tool, not part of the product.
#
#   lab/forward-events.sh start <url of the control plane>   one forward per repository pinned in lab/seeds.json
#   lab/forward-events.sh stop
#
# Needs: LAB_ORG, GH_TOKEN (a token that may create the webhooks of the repositories), LAB_WEBHOOK_SECRET_FILE (the file of the secret, the GitHub:WebhookSecret of the control plane).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
ORG="${LAB_ORG:?set LAB_ORG to the test-bed organisation}"
RUN="${LAB_WORKDIR:-$HOME/.cache/orchestrarr-lab}/forward"
# the kinds that the control plane takes (GitHubForgeEvents.Kinds without the ones it ignores whole): a check run of a job is never sent
EVENTS="pull_request,check_suite,status,push,workflow_run,create,delete"
mkdir -p "$RUN"

case "${1:-}" in
  start)
    url="${2:?usage: forward-events.sh start <url of the control plane>}"
    secret_file="${LAB_WEBHOOK_SECRET_FILE:?set LAB_WEBHOOK_SECRET_FILE to the file of the secret}"
    for repo in $(jq -r '.[].repository' "$here/seeds.json"); do
      [ -f "$RUN/$repo.pid" ] && kill -0 "$(cat "$RUN/$repo.pid")" 2>/dev/null && { echo "$repo: already forwarded"; continue; }
      # the extension takes the secret on its command line only (its one way): a secret of the lab's sandbox, on the developer's machine, never one of a deployment
      (setsid gh webhook forward --repo="$ORG/$repo" --events="$EVENTS" --url="${url%/}/api/v1/forge/events" --secret="$(cat "$secret_file")" > "$RUN/$repo.log" 2>&1 & echo $! > "$RUN/$repo.pid")
      echo "$repo: forwarded"
    done ;;
  stop)
    for pid in "$RUN"/*.pid; do
      [ -f "$pid" ] || continue
      kill "$(cat "$pid")" 2>/dev/null || true
      rm -f "$pid"
    done
    echo "forwards stopped" ;;
  *) echo "usage: forward-events.sh start <url> | stop" >&2; exit 2 ;;
esac
