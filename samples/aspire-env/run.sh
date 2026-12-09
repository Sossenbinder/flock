#!/usr/bin/env bash
# Runs this sample end to end with `flock test --host local` (docs/warm-env.md).
#
# The sample is copied into a git repository of its own first: flock snapshots the repository it is started in, and
# the Flock repository's global.json switches `dotnet test` to Microsoft.Testing.Platform, while flock (like NEXT)
# drives VSTest. Run it twice: the first run starts the AppHost and its Postgres, the second reuses them.
#
#   samples/aspire-env/run.sh            # flock test
#   samples/aspire-env/run.sh env status # any other flock command, with this sample's hosts.json
#
# FLOCK_SAMPLE_NAME=Other runs a copy as another repository (repoName Other, container other-postgres), to keep two
# environments warm on one host at once.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
flock_repo="$(cd "$here/../.." && pwd)"
name="${FLOCK_SAMPLE_NAME:-}"
work="${FLOCK_SAMPLE_DIR:-${XDG_CACHE_HOME:-$HOME/.cache}/flock-samples/${name:-aspire-env}}"

dotnet build "$flock_repo/src/Flock" -c Release -v quiet -nologo >/dev/null
flock() { dotnet "$flock_repo/src/Flock/bin/Release/net10.0/Flock.dll" "$@"; }

mkdir -p "$work"
rsync -a --delete --exclude bin/ --exclude obj/ --exclude .git/ --exclude .flock/ --exclude run.sh "$here/" "$work/"
cd "$work"
if [ -n "$name" ]; then
  sed -i "s/\"repoName\": \"FlockAspireEnv\"/\"repoName\": \"$name\"/" plan.json
  sed -i "s/flock-sample-postgres/$(echo "$name" | tr '[:upper:]' '[:lower:]')-postgres/" AppHost/Program.cs
fi
[ -d .git ] || git init -q
# flock snapshots uncommitted changes too; committing just keeps `git log` readable.
git add -A
git -c user.name=flock -c user.email=flock@localhost commit -qm "sample" >/dev/null 2>&1 || true

if [ $# -gt 0 ]; then
  flock "$@" --hosts-file "$work/hosts.json"
else
  flock test --plan plan.json --host local --hosts-file "$work/hosts.json"
fi
