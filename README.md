# trapdoorladders

Vintage Story Mod - Makes open trapdoors climbable when placed above or below a ladder, just like in Minecraft.

https://mods.vintagestory.at/trapdoorladders

## Testing

`tests/run.sh` builds the mod and an in-game test harness, starts a throwaway Vintage Story server with both
loaded, and prints a report (exit code 0 on success). Set `VINTAGE_STORY` if the game isn't at the platform default.

The harness finds every trapdoor the game registers, places each one in every orientation through vanilla
placement code, checks when it counts as climbable, then has player-shaped bots climb a ladder shaft for every
trapdoor type and wall it can open against, with the trapdoor both above and below the ladder. It then removes the
mod's patch and runs it all again as a control: without the mod, every bot must get stuck.

## Releasing

Bump `version` in `modinfo.json`, commit, then run `./release.sh -m "What changed"`. It runs the tests, builds
`dist/trapdoorladders-v<version>.zip`, tags and pushes `v<version>`, and uploads the zip to the ModDB. The ModDB has
no upload API, so the script submits the site's release form with your login: set `VSMODDB_SESSION` to the
`vs_websessionkey` cookie from a logged-in browser. `./release.sh --help` lists the options.
