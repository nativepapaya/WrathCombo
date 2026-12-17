#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

die() { echo "::error::$1" >&2; exit 1; }

# Compare fixed-width decimal keys, never the dotted strings or a packed integer.
version_key() {
    local n='(0|[1-9][0-9]{0,4})'
    [[ $1 =~ ^$n\.$n\.$n\.$n$ ]] || die 'Expected a canonical four-part upstream version.'
    set -- "${BASH_REMATCH[@]:1}"
    (( $1 <= 65534 && $2 <= 65534 && $3 <= 65534 && $4 <= 655 )) ||
        die 'Mapped version would exceed assembly version limits.'
    printf '%05d%05d%05d%03d' "$@"
}

# Inspect the tracked XML, without evaluating upstream MSBuild targets.
project_version() {
    git cat-file blob "$1:WrathCombo/WrathCombo.csproj" | python -I -c '
import sys, xml.etree.ElementTree as ET
root = ET.parse(sys.stdin.buffer).getroot()
versions = [v for v in root.iter() if v.tag.lower() == "version"]
if len(versions) != 1 or versions[0].attrib or len(versions[0]) or not any(
    versions[0] in group and "Condition" not in group.attrib for group in root.findall("PropertyGroup")
):
    sys.exit("Expected one unconditional project Version.")
sys.stdout.write((versions[0].text or "").strip())'
}

protect_automation() {
    git diff --quiet --no-ext-diff --no-textconv --ignore-submodules=none "$1" "$2" -- ':(top,icase).github' ||
        die 'Upstream changes .github; review and merge manually.'
}

bot_git() {
    git -c core.hooksPath=/dev/null -c user.name='github-actions[bot]' \
        -c user.email='41898282+github-actions[bot]@users.noreply.github.com' "$@"
}

: "${GITHUB_OUTPUT:?}"
tag=${1:?Expected an upstream release tag}
remote=${2:-https://github.com/PunishXIV/WrathCombo.git}
key=$(version_key "$tag")
fork_build=$(git cat-file blob HEAD:Directory.Build.targets | python -I -c '
import sys, xml.etree.ElementTree as ET
sys.stdout.write(ET.parse(sys.stdin.buffer).findtext("PropertyGroup/ForkBuild", ""))')
[[ $fork_build =~ ^[1-9][0-9]?$ ]] || die 'Expected a fork build number between 1 and 99.'
revision=$(( ${tag##*.} * 100 + fork_build ))
(( revision <= 65534 )) || die 'Mapped version would exceed assembly version limits.'
version=${tag%.*}.$revision
head=$(git rev-parse --verify HEAD)
if branch=$(git symbolic-ref -q HEAD); then
    [[ $branch == refs/heads/main ]] || die 'Expected a checkout of main.'
fi
[[ $head == "$(git rev-parse --verify refs/remotes/origin/main)" ]] || die 'HEAD is not origin/main.'
git diff --quiet HEAD -- || die 'Expected a clean checkout.'
current=$(project_version "$head")
current_key=$(version_key "$current")

refs=refs/wrath-sync
git fetch --no-tags --no-recurse-submodules --no-write-fetch-head -- "$remote" \
    "+refs/heads/main:$refs/main" "+refs/tags/$tag:$refs/release"
upstream=$(git rev-parse --verify "$refs/release^{commit}")
git merge-base --is-ancestor "$upstream" "$refs/main" || die 'Release is not on upstream main.'
[[ $(project_version "$upstream") == "$tag" ]] || die 'Upstream project version does not match the tag.'
base=$(git merge-base --all "$head" "$upstream") || die 'Unrelated upstream history.'
[[ $base =~ ^[0-9a-f]{40}$ ]] || die 'Ambiguous upstream merge base.'

changed=false
if [[ $base == "$upstream" ]]; then
    [[ $current == "$tag" ]] || die 'Already merged tag does not match the current version; refusing rollback.'
else
    [[ $base != "$head" ]] || die 'Refusing to replace the fork with upstream.'
    [[ $key > $current_key ]] || die 'Refusing a rewritten tag or version rollback.'
    [[ $(project_version "$base") == "$current" ]] || die 'Upstream history diverged before the current release.'
    protect_automation "$base" "$upstream"
    bot_git merge --no-ff --no-commit "$upstream" ||
        die 'Merge failed. Resolve any conflicts manually on the fork; no automatic conflict resolution was applied.'
    merged=$(git write-tree)
    protect_automation "$head" "$merged"
    [[ $(project_version "$merged") == "$tag" ]] || die 'Merged project version does not match the tag.'
    bot_git commit -m "Merge PunishXIV/WrathCombo release $tag"
    changed=true
fi

tree=$(git rev-parse --verify 'HEAD^{tree}')
printf 'changed=%s\nupstream=%s\ntree=%s\nversion=%s\n' "$changed" "$upstream" "$tree" "$version" >> "$GITHUB_OUTPUT"
