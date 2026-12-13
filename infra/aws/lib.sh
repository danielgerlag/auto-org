#!/usr/bin/env bash
# Helpers sourced by the infra/aws scripts.
# Credentials and region come from the caller's AWS CLI configuration.
# Set AWS_PROFILE or AWS_REGION only when you want something other than those defaults.

aws_cli() {
  local cmd=(aws)
  if [[ -n "${AWS_PROFILE:-}" ]]; then
    cmd+=(--profile "$AWS_PROFILE")
  fi
  # Same order as resolve_region, so API calls and the ECR hostname cannot diverge.
  if [[ -n "${AWS_REGION:-}" ]]; then
    cmd+=(--region "$AWS_REGION")
  elif [[ -n "${AWS_DEFAULT_REGION:-}" ]]; then
    cmd+=(--region "$AWS_DEFAULT_REGION")
  fi
  "${cmd[@]}" "$@"
}

resolve_region() {
  if [[ -n "${AWS_REGION:-}" ]]; then
    printf '%s\n' "$AWS_REGION"
    return 0
  fi
  if [[ -n "${AWS_DEFAULT_REGION:-}" ]]; then
    printf '%s\n' "$AWS_DEFAULT_REGION"
    return 0
  fi
  local region
  region="$(aws_cli configure get region 2>/dev/null || true)"
  if [[ -z "$region" || "$region" == "None" ]]; then
    echo "Set AWS_REGION, AWS_DEFAULT_REGION, or configure a default AWS CLI region." >&2
    return 1
  fi
  printf '%s\n' "$region"
}

# Print the value of a Key=Value CloudFormation override, if one was passed.
parameter_override() {
  local key="$1"
  shift
  local arg
  for arg in "$@"; do
    if [[ "$arg" == "${key}="* ]]; then
      printf '%s\n' "${arg#"${key}="}"
      return 0
    fi
  done
  return 1
}

# Fail when the image tag is missing. An AccessDenied response is a warning:
# the deploy principal may be allowed to run the stack without ecr:DescribeImages.
require_ecr_image() {
  local repo="$1"
  local tag="$2"
  local out rc
  set +e
  out="$(aws_cli ecr describe-images --repository-name "$repo" --image-ids "imageTag=${tag}" 2>&1)"
  rc=$?
  set -e
  if [[ "$rc" -eq 0 ]]; then
    return 0
  fi
  if grep -q 'AccessDenied' <<<"$out"; then
    echo "Skipping the ECR image check for ${repo}:${tag} (ecr:DescribeImages was denied)." >&2
    return 0
  fi
  echo "ECR image ${repo}:${tag} was not found. Build and push with: PUSH=1 infra/aws/ecs/build.sh" >&2
  echo "$out" >&2
  return 1
}
