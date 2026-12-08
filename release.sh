#!/usr/bin/env bash
# Releases the mod: runs the integration tests, builds the zip, tags and pushes the release to GitHub,
# and uploads the zip to the Vintage Story ModDB (https://mods.vintagestory.at/trapdoorladders).
#
# Usage: ./release.sh -m "Changelog text" [--skip-tests] [--no-upload]
#
# The version comes from modinfo.json; bump it there and commit before releasing.
# Every step can be rerun: a tag already on HEAD and a version already on the ModDB are left alone.
#
# The ModDB has no upload API, so this submits the site's own "add release" form with your login:
#   VSMODDB_SESSION  value of the vs_websessionkey cookie for mods.vintagestory.at (browser dev tools > Storage/
#                    Application > Cookies, while logged in). Sessions last 14 days.
#   GAME_VERSIONS    optional, space-separated game versions to tag the release with. Default: every stable
#                    version the ModDB lists from modinfo.json's "game" dependency upwards.
#   VINTAGE_STORY    game install folder, if not at the platform default (used by the build and tests).
set -euo pipefail

root="$(cd "$(dirname "$0")" && pwd)"
moddb="https://mods.vintagestory.at"
changelog="" skip_tests=0 upload=1

while (($#)); do
    case "$1" in
        -m) changelog="${2:?-m needs a changelog}"; shift 2 ;;
        --skip-tests) skip_tests=1; shift ;;
        --no-upload) upload=0; shift ;;
        -h|--help) sed -n '2,16p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Unknown argument: $1 (see --help)" >&2; exit 64 ;;
    esac
done

die() { echo "release: $*" >&2; exit 1; }
step() { printf '\n==> %s\n' "$*"; }
json() { python3 -I -c "import json,sys; d=json.load(open(sys.argv[1])); print($1)" "${@:2}"; }

[[ -n "$changelog" ]] || die 'a changelog is required: -m "What changed"'
command -v dotnet >/dev/null || die "dotnet not found on PATH (the .NET 10 SDK is needed)"

cd "$root"
modid="$(json 'd["modid"]' modinfo.json)"
version="$(json 'd["version"]' modinfo.json)"
game_dep="$(json 'd["dependencies"]["game"]' modinfo.json)"
tag="v$version"
zip="$root/dist/$modid-$tag.zip"
echo "Releasing $modid $version (needs game $game_dep)"

# --- Preconditions -------------------------------------------------------------------------------

[[ "$(git rev-parse --abbrev-ref HEAD)" == main ]] || die "not on main"
[[ -z "$(git status --porcelain)" ]] || die "working tree has uncommitted changes; commit them first"
git fetch -q origin main
git merge-base --is-ancestor origin/main HEAD || die "origin/main has commits you don't have; pull first"
if git rev-parse -q --verify "refs/tags/$tag" >/dev/null; then
    [[ "$(git rev-parse "$tag^{commit}")" == "$(git rev-parse HEAD)" ]] || die "tag $tag already exists on another commit"
fi

work="$(mktemp -d "${TMPDIR:-/tmp}/$modid-release.XXXXXX")"
trap 'rm -rf "$work"' EXIT

# Look up the mod on the ModDB and decide whether this version still needs uploading.
if ((upload)); then
    curl -fsS "$moddb/api/mod/$modid" -o "$work/mod.json" || die "could not read $moddb/api/mod/$modid"
    moddb_id="$(json 'd["mod"]["modid"]' "$work/mod.json")"
    released="$(json '"yes" if any(r["modversion"] == sys.argv[2] for r in d["mod"]["releases"]) else ""' "$work/mod.json" "$version")"
    if [[ -n "$released" ]]; then
        echo "ModDB already has $version; skipping the upload."
        upload=0
    fi
fi

# Check the login and choose game versions now, so a bad session fails before anything is pushed.
if ((upload)); then
    [[ -n "${VSMODDB_SESSION:-}" ]] || die "set VSMODDB_SESSION to your vs_websessionkey cookie (see --help)"
    form_url="$moddb/edit/release/?modid=$moddb_id"
    code="$(curl -sS -o "$work/form.html" -w '%{http_code}' --cookie "vs_websessionkey=$VSMODDB_SESSION" "$form_url")"
    [[ "$code" == 200 ]] || die "ModDB returned HTTP $code for the release form; is VSMODDB_SESSION current?"
    action_token="$(grep -o 'name="at" value="[0-9A-Fa-f]*"' "$work/form.html" | head -1 | sed 's/.*value="\(.*\)"/\1/')"
    [[ -n "$action_token" ]] || die "not logged in on the ModDB (no action token on the form); refresh VSMODDB_SESSION"

    if [[ -n "${GAME_VERSIONS:-}" ]]; then
        read -r -a game_versions <<<"$GAME_VERSIONS"
    else
        curl -fsS "$moddb/api/gameversions" -o "$work/gameversions.json"
        read -r -a game_versions <<<"$(python3 -I - "$work/gameversions.json" "$game_dep" <<'EOF'
import json, sys
key = lambda v: tuple(int(p) for p in v.split("."))
names = [g["name"] for g in json.load(open(sys.argv[1]))["gameversions"]]
print(" ".join(v for v in names if "-" not in v and key(v) >= key(sys.argv[2])))
EOF
)"
    fi
    ((${#game_versions[@]})) || die "the ModDB lists no game version >= $game_dep yet; set GAME_VERSIONS"
    echo "ModDB game versions: ${game_versions[*]}"
fi

# --- Test and build ------------------------------------------------------------------------------

if ((skip_tests)); then
    step "Skipping tests"
else
    step "Running integration tests"
    "$root/tests/run.sh" > "$work/tests.txt" 2>&1 || { tail -40 "$work/tests.txt"; die "tests failed"; }
    grep -E '^[0-9]+ passed|^RESULT' "$work/tests.txt"
fi

step "Building $zip"
dotnet build "$root/trapdoorladders.csproj" -c Release --no-incremental -v quiet -nologo
mkdir -p "$work/pkg" "$root/dist"
cp "$root/bin/Release/$modid.dll" "$root/modinfo.json" "$work/pkg/"
[[ -f "$root/modicon.png" ]] && cp "$root/modicon.png" "$work/pkg/"
[[ -d "$root/assets" ]] && cp -R "$root/assets" "$work/pkg/"
rm -f "$zip"
(cd "$work/pkg" && zip -qrX "$zip" .)
unzip -l "$zip"

# --- GitHub --------------------------------------------------------------------------------------

step "Tagging $tag and pushing to origin"
git rev-parse -q --verify "refs/tags/$tag" >/dev/null || git tag -a "$tag" -m "$changelog"
git push origin main "$tag"

# --- ModDB ---------------------------------------------------------------------------------------

if ((upload)); then
    step "Uploading to the ModDB"
    changelog_html="$(python3 -I -c 'import html,sys; print("".join("<p>%s</p>" % html.escape(l) for l in sys.argv[1].splitlines() if l.strip()))' "$changelog")"
    args=(--cookie "vs_websessionkey=$VSMODDB_SESSION"
          --form-string "at=$action_token" --form-string "save=1" --form-string "saveandback=0"
          --form-string "text=$changelog_html" -F "newfile=@$zip;type=application/zip")
    for v in "${game_versions[@]}"; do args+=(--form-string "cgvs[]=$v"); done

    result="$(curl -sS -o "$work/result.html" -w '%{http_code} %{redirect_url}' "${args[@]}" "$form_url")"
    if [[ "$result" != 303\ * ]]; then
        # The form re-renders with its error messages on failure.
        python3 -I - "$work/result.html" <<'EOF' >&2
import html, re, sys
page = open(sys.argv[1], encoding="utf-8", errors="replace").read()
for m in re.findall(r'<div class="[^"]*bg-error[^"]*">(.*?)<span class="dismiss">', page, re.S):
    print("ModDB:", html.unescape(re.sub(r"<[^>]+>", "", m)).strip())
EOF
        die "upload rejected (HTTP ${result%% *}). If the ModDB says a file is already attached, delete it at $form_url"
    fi
    echo "Release created: ${result#* }"

    curl -fsS "$moddb/api/mod/$modid" -o "$work/mod.json"
    json '"\n".join("  %s  %s  %s" % (r["modversion"], r["filename"], ", ".join(r["tags"])) for r in d["mod"]["releases"][:3])' "$work/mod.json"
fi

step "Released $modid $version"
