# Changelog

## 4.0.6

- Port the client plugin to SPT 5.0.1, build 48982, with BepInEx 6 IL2CPP and .NET 10.
- Add Classic and Extra sampling for 3D thumbnails. Preserve inventory slot dimensions.
- Reuse finished icons across menu changes with a memory budget and separate menu and raid entries.
- Keep Check, Apply now, optional disk preparation, incremental updates and cancellation. Run a fresh Check when upgrading.
- Use the shared item icon path for 2D sprites and packed atlases. Dedicated Mono integrations from 3.0.0 do not carry over.

## 3.0.0

- Public release candidate based on the local 2.5.0 build. Increase the major version because interface-icon features from public 2.1.2 have been removed.
- Add catalog checks for loaded item templates, presets and saved builds, with per-entry reports.
- Add Apply now for immediate resolution selection and gradual thumbnail refresh.
- Add optional Update and Update changes for preparing thumbnails on disk.
- Show checking, resolution application and preparation in separate F12 panels.
- Protect the saved cache when preparation is cancelled or fails.
- Handle separate 2D item sprites, packed atlases, bundle aliases and optional renderer integrations.
- Keep SPT 4.1.6 / EFT 40743 as the client target. Clean-install and full rendering validation remain pending.

## 2.5.0

- Add Apply now to switch resolution and refresh visible items before generating other item thumbnails on demand.
- Keep optional disk preparation independent of the resolution currently in use.
- Show the catalog check, display controls and prepared cache in separate F12 panels.
- Validate preset and build roots with no containing item.
- Keep the prepared cache available when applying a different scale or switching off.

## 2.4.0

- Show one resolution control in F12 and lock the selected setting during Check and Update.
- Detect added, changed and removed catalog entries before rendering. Skip known service templates with no inventory icon.
- Verify prepared thumbnail files before activating a cache. Keep the last active cache on cancellation or write failure.
- Reuse matching prepared 2D sprites in item views and add **Update changes** at the active resolution.
- Report prepared, reused and applied counts for each Update.

## 2.3.0

- Split the resource check from thumbnail generation. Save a resolution-independent catalog and separate reports.
- Apply the selected resolution on Update. Publish the new cache before cleaning up the previous plugin-owned cache.
- Lock catalog controls while an operation runs and preserve the previous catalog or cache on cancellation.
- Support trimmed and rotated item sprites. Reuse the game's override sprite and handle models with no preview pivot.
- Use registered bundle aliases during thumbnail rendering. Encode PNGs and write them in a bounded background queue.

## 2.2.0

- Add **Check** and **Update** for every loaded item template, preset, saved weapon build and available cached variant.
- Save thumbnails by resolution and publish the catalog with per-entry results and failure reasons.
- Bound catalog rendering to one active entry at a time. Skip failures and preserve existing files if regeneration fails.
- Support separately provided item sprites in the standard item views and render the Fulton kit from its source PNG at the selected scale.

## 2.1.3

- Add **Update status** to re-render inventory thumbnails on demand at the selected resolution, including when the multiplier has not changed.
- Refresh visible thumbnails in place and process other thumbnails when requested. Start the next launch with a fresh plugin cache after a manual refresh.
- Scale the Weapon Camo and Stickers renderer and route transMOGGED refreshes through its own appearance selection.
- Remove the Interface icons settings and rendering patches.

## 2.1.2

- Set the BepInEx display name to `ahav4ik-SharperItemIcons` for publication.
- Provide portable source build and release packaging scripts.
- Add installation, configuration, performance and compatibility documentation.
- Keep the existing plugin GUID and configuration format.

## 2.1.1

- Development build with item-thumbnail multipliers from 1.0x to 2.0x.
- Separate controls for HUD, bottom-bar, hideout-marker and main-menu-hover icons.
- Optional live application and alpha-aware interface resampling.
