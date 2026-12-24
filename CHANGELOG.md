# Changelog

## 0.1.3.0

- Protect combined multi-episode files. The same series, season and episode range keeps its date; split and merged files stay new.
- Keep episodes apart that share an IMDb ID. Before, only one of them was protected, or a new episode got the date of another one.
- Use the date of the oldest copy when a sweep finds several copies of a new title.
- Show in Preview why an item is skipped or conflicts, including files without provider IDs.
- Thanks to elmakus, who found and proposed these changes.

## 0.1.2.0

- Keep the original date when another plugin or a metadata edit saves an item right after its file was replaced.
- Never overwrite metadata that was changed during a sweep. Keep manual date edits that are made during a sweep, before a restart, or while preservation is disabled.
- Repair and roll back the remaining items when one item fails, and support episodes without a series.
- Accept a corrected match when you initialize again, join split records of the same title, and end interrupted rollbacks.
- Work in batches: large sweeps save the ledger far less often, and settings can be saved while a sweep runs.
- Keep the library selection when the settings page could not load completely. Preview lists only the items that need attention.
- Log each changed date, each conflicting item and a summary of each sweep.
- Refuse to start over when `ledger.json` is missing but its backup exists. A single recorded date in the future no longer blocks the plugin.
- Remove the rollback data of items that have been missing for 30 days. Recorded dates stay.
- Keep older versions in the catalogue when packaging, and build releases with pinned actions and packages.

## 0.1.1.0

- Add the First Added calendar and play logo to the README and plugin catalogue.
- Keep catalogue image URLs correct when packaging forked repositories.
- Publish tested release packages automatically from annotated version tags.

## 0.1.0.0

- Record and preserve movie/episode first-added dates across file replacements.
- Match stable provider identities, including numbered episodes and specials.
- Select libraries and item types, initialize baselines, preview and reconcile.
- Process library events and run an hourly recovery sweep.
- Respect metadata locks and live manual date edits.
- Journal changes before writing, retain private recovery state and provide rollback.
- Build with anonymous source paths and package without private server state.
