# Sharper Item Icons

Adjustable item-thumbnail resolution for SPT 4.1.6.

Author: ahav4ik

Version: 3.0.0

Plugin GUID: `local.codex.spt.sharperitemicons`

## Install

1. Close SPT.
2. Extract the ZIP into the folder containing `EscapeFromTarkov.exe`. Replace `BepInEx/plugins/Codex.SharperItemIcons.dll` if it already exists.
3. Start SPT and reach the main menu. Open **F12 → ahav4ik-SharperItemIcons → Inventory**.
4. Run **Check** once for the current mod set. Choose a resolution and click **Apply now**. Use **Update** when you want to prepare thumbnails on disk.

The existing configuration and saved cache can be used after upgrading. Run **Check** once after installing 3.0.0 to replace an older catalog. The plugin targets EFT build 40743 and verifies the client assembly ID before applying its patches.

## Changes from 2.1.2

Version 3.0.0 focuses on item thumbnails. The HUD, bottom-bar, hideout-marker and main-menu-hover settings from 2.1.2 have been removed. Apply now and optional catalog preparation replace the previous live-update setting. The plugin GUID and DLL filename stay the same.

## Check, apply and prepare

| Control | What it does |
| --- | --- |
| **Check** | Read the loaded item templates, presets and saved weapon builds. Verify the model references against the client bundle manifest and save a catalog independent of the resolution. This pass reads metadata and creates zero PNGs. |
| **Resolution** | Select 1.0x (Off) or 1.1x through 2.0x. F12 shows the selection, the resolution in use and the scale saved on disk. |
| **Apply now** | Switch to the selected scale immediately. Visible thumbnails refresh first and other thumbnails load as you encounter them. Matching prepared files are reused. The resolution in use is saved for the next launch. |
| **Update** | Prepare the checked catalog on disk at the selected scale. The resolution in use is set separately with Apply now. |
| **Update changes** | At the last saved cache scale, reuse valid thumbnails and regenerate new, changed or missing ones. Available with a compatible saved cache. |
| **Cancel** | Stop the current operation and keep the last completed Check or saved cache. |

Update compares the checked catalog with the loaded templates, presets and registered bundles. If the catalog changed, F12 asks for a new Check and reports how many entries were added, changed or removed. Changing the resolution uses the same Check. While an operation runs, the resolution and catalog controls are locked. Cancel stays available until the operation starts publishing its results.

The F12 panel reports processed, successful, skipped, failed and remaining entries. Update also shows how many thumbnails were prepared, reused and saved. See `check-report.json` and `update-report.json` under `BepInEx/config/SharperItemIcons` for item names, IDs and reasons. The last complete Check is stored in `checked-catalog.json`.

## Rendering and cache

The catalog covers concrete templates from the game and server mods, including items used in the inventory, trader and flea market views, predefined presets and saved weapon builds. Other equipment combinations use the active scale when gameplay requests their thumbnails. Update omits known service templates without inventory icons. It asks the normal icon provider about other templates, including mod items that supply a sprite independently of their model.

Update prepares a new cache under `BepInEx/cache/SharperItemIcons`. It verifies the staged PNGs and index before publishing the new cache and removing the previous plugin-owned generation. If encoding, disk writes or verification fail, the last saved set stays available. Individual item failures are listed in the report. Applying Off restores the stock resolution and retains the saved set for reuse.

Normal 3D thumbnails render through the game camera. Item views can reuse prepared 2D thumbnails when the supplied sprite matches the saved image source. Packed sprites retain their original padding, orientation and layout. Tactical Services Control Fulton still uses its high-resolution PNG directly. The number of loaded items and the chosen scale affect Update duration.

## Uninstall

Close the game and remove `BepInEx/plugins/Codex.SharperItemIcons.dll`. To remove the plugin settings, reports and thumbnail cache, you can also remove the following.

- `BepInEx/config/local.codex.spt.sharperitemicons.cfg`
- `BepInEx/config/SharperItemIcons`
- `BepInEx/cache/SharperItemIcons`

## Build from source

Build using Windows with .NET Framework 4.8 and a local SPT 4.1.6 installation.

```powershell
.\build.ps1 -GamePath 'D:\Games\SPT'
.\package.ps1
```

The DLL is written to `artifacts/bin/`. The installable ZIP is written to `artifacts/release/`.

Offline verification uses the Mono runtime and game assemblies from SPT 4.1.6. Catalog checks have also been exercised in the author's modded installation. Full rendering, cache preparation and installation on a clean SPT copy still need live-client validation before a public release. Fika compatibility has not been verified.

Development used OpenAI Codex for substantial code generation and release documentation. Created by ahav4ik with OpenAI Codex assistance.
