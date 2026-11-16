#!/usr/bin/env bash
# Configures the public intake repo's labels, variables, environment and Actions settings (ADR-0035).
# Idempotent, and it never reads or writes a secret: the owner stores REPO_ACCESS_TOKEN by hand.
#
#   INTAKE_REPO=llevintza/credit-desk-analytics-access \
#   TARGET_REPO=llevintza/credit-desk-analytics \
#   APPROVER=llevintza scripts/access-intake-setup.sh
#
# It lives here, not in tools/access-intake/, so the public intake repo carries only what a requester
# needs. Owner steps: docs/runbooks/access-intake.md.
set -euo pipefail

INTAKE_REPO="${INTAKE_REPO:-llevintza/credit-desk-analytics-access}"
TARGET_REPO="${TARGET_REPO:-llevintza/credit-desk-analytics}"
APPROVER="${APPROVER:-llevintza}"

label() {
  gh label create "$1" --color "$2" --description "$3" --force -R "$INTAKE_REPO"
}

# The ADR-0035 state machine, plus the form's own label.
label "access-request" "0e8a16" "A request for access to the private repo (set by the form)"
label "status:pending" "fbca04" "Waiting for the owner (set by the form)"
label "status:approved" "1d76db" "Approved by the owner; the grant job waits for its environment approval"
label "status:granted" "0e8a16" "Invitation sent (by the grant job, or by the owner by hand); final"
label "status:declined" "b60205" "Declined by the owner; final"

