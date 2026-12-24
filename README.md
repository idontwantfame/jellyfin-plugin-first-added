<img src="assets/logo.png" alt="First Added logo: a calendar marked 1 with a play badge" width="160" height="160">

# First Added for Jellyfin

Preserve the original date a movie or episode entered your library when a quality upgrade replaces its file. A genuinely new title keeps its current date. No Sonarr or Radarr connection or credentials are needed.

Version **0.1.2.0**, targeting **Jellyfin 12 / .NET 10**. Built against Jellyfin 12.0.0 APIs and verified on Jellyfin 12.4.0. Automated tests cover replacement matching, manual edits, locks, durable journals, rollback and event delivery using actual Jellyfin assemblies with a simulated repository.

Download a ZIP from [Releases](https://github.com/idontwantfame/jellyfin-plugin-first-added/releases). To install through Jellyfin, add this plugin repository URL under Dashboard → Plugins → Repositories, then install First Added from the catalogue and restart:

```text
https://raw.githubusercontent.com/idontwantfame/jellyfin-plugin-first-added/main/manifest.json
```

## Setup

1. Install the plugin from the catalogue as described above, or build a package using the commands below. For your own package, extract its DLL into a dedicated folder beneath Jellyfin's plugin directory and restart Jellyfin.
2. Open Dashboard → Plugins → First Added. Leave preservation disabled initially.
3. Select libraries and item types, then save settings.
4. Initialize selected libraries. This records their **current Jellyfin dates** without changing media metadata.
5. Enable preservation and save. Preview lists the items that need attention, with the reason for skipped and conflicting ones, and counts the rest. It looks at each item on its own, so copies of the same new title are all listed as new; Preserve dates now runs a reconciliation immediately.

Library events handle subsequent imports and updates. An hourly scheduled task catches missed updates. Newly selected libraries or item types require initialization. Settings changes take effect after saving; action buttons use the saved selection.

## Matching and dates

Movies use TMDb, TVDb or IMDb IDs. Episodes use their own provider IDs and/or their series provider IDs plus season and episode numbers, including season zero specials. A combined multi-episode file is matched by its series provider IDs, season and exact episode range only, so split, merged and changed files count as new. Episodes can share an IMDb ID, so an episode's IMDb ID counts only together with its season and episode number, and is recorded only if there is no better ID. Matching works across changes to filenames, paths and Jellyfin item IDs. Conflicting provider IDs, reidentified items, virtual items, unidentified titles and combined files without series provider IDs are skipped conservatively. After you correct the match of a title, initialize again to accept it. Preview shows the reason, and the server log names each conflicting item once.

The ledger groups the same identity across selected libraries and versions. Initializing multiple existing versions records their earliest current date, and so does a sweep that finds several copies of a new title. Later initialization preserves existing recorded baselines. Records survive deletions, so reacquiring the same title still uses its recorded date. Different cuts sharing the same provider identity share a baseline.

Live manual edits to Date added become the baseline by default, also while preservation is disabled or the item is locked. An edit of a copy in a library that is not selected does not change the other copies. Other metadata edits that leave the date unchanged do not change the baseline. Disable that setting to enforce stored dates instead. The plugin never changes the date of an item whose metadata is fully locked. Offline edits made while the plugin is stopped cannot be distinguished from refreshes. If the server crashes right after a file was replaced, use Preserve dates now before you edit that title: until the next sweep, the first edit after such a restart can turn the replacement date into the baseline.

The plugin itself changes only the movie or episode's `DateCreated` and saves the item through Jellyfin's repository API. Titles, watched state, media files and filesystem timestamps are untouched. Like any other metadata save in Jellyfin, this one also copies the movie's metadata to its local alternate versions, including locked ones, and updates the NFO file if the library has the NFO saver enabled. Rollback does not undo these two effects. The dates of alternate versions are not changed. Jellyfin's standard latest-items query sorts movies/episodes by this field before grouping them ([Jellyfin source](https://github.com/jellyfin/jellyfin/blob/master/Emby.Server.Implementations/Library/UserViewManager.cs)). Clients using other sort fields or caching may behave differently; event-based repair can briefly expose a replacement before it is processed. Series/season creation dates are not rewritten.

**Already lost dates cannot be inferred from a replacement file.** Initialize before future upgrades; this version does not import historic Sonarr/Radarr acquisition dates.

## Recovery and storage

The private `first-added` folder under Jellyfin's data directory contains `ledger.json` and a previous-state backup. It stores provider identities, Jellyfin item IDs, timestamps, initialized scopes and a recovery journal; no media names, paths or external credentials. Include this folder in your server backups. Runtime state is never part of a release archive.

Each metadata change is journaled and flushed to disk before writing to Jellyfin. Failed writes remain retryable after restart. After a power failure, a file system can bring back the ledger from just before the last save; the next sweep repairs the dates, but the rollback entry of that last change can be lost. Invalid state fails closed, and so does a missing `ledger.json` while `ledger.previous.json` exists; inspect the server log, stop Jellyfin and restore a known-good ledger backup before restarting. The previous-state file is a convenience, not a substitute for independent backups.

Rollback revokes **all** initialized scopes before restoring dates still owned by the plugin. It skips locks, changed identities and later manual edits, and retains incomplete journal entries for retry. Each item returns to the date it had before the plugin's first change, also if its file was replaced again later. Only items still present under their recorded Jellyfin IDs can be restored; the rollback entry of an item that has been missing for 30 days is removed, while its recorded date stays. Preservation stays inactive until you explicitly initialize scopes again, even if Enable preservation remains checked. Reinitializing retains stored baselines; it is not a history reset. To start over, stop Jellyfin, back up the `first-added` folder and remove both `ledger.json` and `ledger.previous.json`.

All plugin HTTP endpoints require an elevated Jellyfin administrator. The plugin makes no direct database edits and no remote lookups.

## Build and test

Prerequisites: .NET 10 SDK, Python 3 and Node.js 20 or later for the settings page test. No additional testing framework is required.

```sh
dotnet build Jellyfin.Plugin.FirstAdded.Tests -c Release --warnaserror
dotnet run --project Jellyfin.Plugin.FirstAdded.Tests -c Release --no-build
node --test tests/config-page.test.js
python3 -m unittest discover -s tests
python3 scripts/package.py
```

The ZIP, SHA-256/MD5 checksums, release metadata and catalogue entry are written to `dist/`. Only the plugin DLL and license are included in the ZIP; debug symbols and machine-specific build outputs are excluded. Source paths are mapped to a neutral path when compiling. NuGet packages are locked in `packages.lock.json`; after changing a package version, build once and commit the updated files. The build workflow runs safety tests and uploads the package as an artifact. Pushing a four-part version tag such as `v0.1.1.0` runs the release workflow, which repeats those checks and publishes the ZIP, checksums and catalogue metadata to GitHub Releases. The tag must be annotated: its text becomes the release notes and its date the release date in the catalogue. The catalogue text comes from the matching section of `CHANGELOG.md`, so rename "Unreleased" to the new version first.

`dist/manifest.json` contains the new version and the ones already published in `manifest.json`. For a fork, pass `--repository owner/repository` when packaging; the versions of the original repository are then left out. Publish the ZIP and checksums under the matching four-part version tag, then copy `dist/manifest.json` into the repository root only after the download exists and its checksum has been verified. Do not replace the assets of an existing version with different bytes.

## License

MIT; see [LICENSE](LICENSE). This is an independent plugin, not an official Jellyfin component.
