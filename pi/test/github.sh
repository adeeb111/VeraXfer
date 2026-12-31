#!/usr/bin/env bash
# The program fetches its own release from the real GitHub: hidden (a draft) without and with a token, then public.
#   github.sh pi-v1.0.0 the.tar.gz [publish]      GH_TOKEN and GITHUB_REPOSITORY as in a workflow
set -euo pipefail
tag=$1; archive=$(realpath "$2"); publish=${3:-}
dir=$(mktemp -d); cd "$dir"; umask 077
mkdir p; tar -xzf "$archive" -C p --strip-components=1
printf '%s' "$GH_TOKEN" > token; unset GH_TOKEN
export VERAXFER_PI_STATE="$dir/state"
gh_() { GH_TOKEN=$(cat token) gh "$@"; }
file=$(basename "$archive")
release=$(gh_ api "repos/$GITHUB_REPOSITORY/releases" --jq "[.[]|select(.tag_name==\"$tag\")][0]|\"\(.draft) \(.assets[]|select(.name==\"$file\").id)\"")
read -r draft id <<< "$release"
if [ "$draft" = true ]; then
  code=0; echo "{\"github\":{\"repo\":\"$GITHUB_REPOSITORY\",\"asset\":$id},\"path\":\"$dir/hidden\"}" | p/veraxfer-pi fetch > a.txt || code=$?
  tail -1 a.txt; [ "$code" = 32 ]
  echo "{\"github\":{\"repo\":\"$GITHUB_REPOSITORY\",\"asset\":$id},\"path\":\"$dir/hidden\",\"tokenFile\":\"$dir/token\"}" | p/veraxfer-pi fetch > b.txt
  tail -1 b.txt; grep -q '"expectedFrom":"github"' b.txt; cmp hidden "$archive"
  if grep -qF "$(cat token)" a.txt b.txt; then echo "the token was shown"; exit 1; fi
  echo "hidden: refused without a token, fetched and checked with one"
  if [ "$publish" = publish ]; then gh_ release edit "$tag" -R "$GITHUB_REPOSITORY" --draft=false --latest=false; sleep 10; draft=false; fi
fi
if [ "$draft" = false ]; then
  echo "{\"github\":{\"repo\":\"$GITHUB_REPOSITORY\",\"tag\":\"$tag\",\"file\":\"$file\"},\"path\":\"$dir/public\"}" | p/veraxfer-pi fetch > c.txt
  tail -1 c.txt; cmp public "$archive"; echo "public: fetched and checked without a token"
fi
rm token
