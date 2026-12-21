#!/usr/bin/env bash
# Downloads the official BIAN v14 Current Account contracts at a pinned commit and regenerates contracts/bian/SOURCE.
#   bian-fetch.sh <commit-sha>
# The compilation never downloads anything: run this script on purpose, review the diff and run the tests.
set -euo pipefail
readonly REPO="bian-official/public"
readonly RELEASE="release14.0.0"
commit="${1:?usage: $0 <commit-sha>}"
[[ "$commit" =~ ^[0-9a-f]{40}$ ]] || { echo "the commit must be a full 40-character sha" >&2; exit 2; }
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
target="$root/contracts/bian"
mkdir -p "$target/asyncapi"
declare -a files=(
  "$RELEASE/apis-iso20022_ext-ddd/oas3/yamls/CurrentAccount.yaml|CurrentAccount.yaml"
  "$RELEASE/apis-iso20022_ext-ddd/asyncapi-3.x/yamls/CurrentAccount.yaml|asyncapi/CurrentAccount.yaml"
)
sha256_of() { if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }
{
  echo "repository: https://github.com/$REPO"
  echo "license: Apache-2.0"
  echo "release: 14.0.0"
  echo "commit: $commit"
  echo "files:"
} > "$target/SOURCE.new"
for entry in "${files[@]}"; do
  remote="${entry%%|*}"
  local_path="${entry##*|}"
  curl --proto '=https' --tlsv1.2 -sSfL "https://raw.githubusercontent.com/$REPO/$commit/$remote" -o "$target/$local_path"
  {
    echo "  - path: $remote"
    echo "    local: $local_path"
    echo "    sha256: $(sha256_of "$target/$local_path")"
  } >> "$target/SOURCE.new"
done
mv "$target/SOURCE.new" "$target/SOURCE"
echo "contracts/bian updated to $commit"
