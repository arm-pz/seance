#!/usr/bin/env bash
# One-command deploy of Seance to AWS (Lambda + HTTP API + DynamoDB, via AWS SAM).
#
#   ./deploy/deploy.sh
#   STACK=seance-demo REGION=eu-west-1 GITHUB_TOKEN=ghp_xxx ./deploy/deploy.sh
#
# Requires: .NET 9 SDK, AWS SAM CLI, AWS credentials (aws configure / SSO).
# Why not App Runner: AWS closed App Runner to new customers on 2026-04-30. Accounts that already
# use it can deploy the container image instead with deploy/apprunner.yaml (see README).
set -euo pipefail

STACK="${STACK:-seance}"
REGION="${REGION:-$(aws configure get region 2>/dev/null || echo us-east-1)}"
cd "$(dirname "$0")/.."

echo "==> Publishing self-contained linux-x64 build"
rm -rf artifacts/lambda
dotnet publish src/Seance.Api/Seance.Api.csproj -c Release -r linux-x64 --self-contained true \
  -p:PublishReadyToRun=true -p:InvariantGlobalization=true -o artifacts/lambda
# provided.al2023 starts the executable named "bootstrap".
mv artifacts/lambda/Seance.Api artifacts/lambda/bootstrap
chmod +x artifacts/lambda/bootstrap

echo "==> sam deploy (stack ${STACK}, region ${REGION})"
PARAMS=()
if [[ -n "${GITHUB_TOKEN:-}" ]]; then PARAMS+=(--parameter-overrides "GitHubToken=${GITHUB_TOKEN}"); fi
sam deploy \
  --template-file deploy/template.yaml \
  --stack-name "$STACK" \
  --region "$REGION" \
  --resolve-s3 \
  --capabilities CAPABILITY_IAM \
  --no-fail-on-empty-changeset \
  "${PARAMS[@]}"

URL="$(aws cloudformation describe-stacks --region "$REGION" --stack-name "$STACK" \
        --query "Stacks[0].Outputs[?OutputKey=='SeanceUrl'].OutputValue" --output text)"
echo "==> Seance is live at ${URL}"
