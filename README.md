# Sharper Item Icons

Configurable item-thumbnail resolution for SPT, with separate controls for selected interface icons.

Author: ahav4ik

Plugin version: 2.1.2

Plugin GUID: `local.codex.spt.sharperitemicons`

## Features

- Re-render item thumbnails at 1.0x (Off), 1.1x, 1.2x, and every 0.1x step up to 2.0x per axis.
- Independently upscale four groups of existing interface textures: character stat icons, the bottom navigation bar, hideout map markers, and main-menu hover icons.
- Optionally apply settings in the current session. Visible item thumbnails refresh through a queue.
- Separate startup caches by resolution multiplier.
- Cap texture dimensions and allocation budgets for large images.

The item-thumbnail setting increases the resolution used to render the item's 3D model. Interface settings resample existing sprite textures with alpha-aware cubic interpolation. The interface settings can smooth edges, with the available detail determined by the original texture.

All resolution settings default to Off. Live application defaults to disabled.

## Compatibility

The current build targets the SPT 4.1.6 client based on EFT build 40743. It checks the client assembly ID `cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7` and disables its patches on a different assembly.

The development installation and offline checks use that exact client assembly. Validation on a fresh SPT installation is pending. Other SPT versions and Fika compatibility have not been verified.

## Installation

1. Close the SPT client.
2. Extract the release ZIP into the SPT game directory containing `EscapeFromTarkov.exe`.
3. Confirm that `BepInEx/plugins/Codex.SharperItemIcons.dll` exists.
4. Start the game and open the F12 configuration menu.
5. Find `ahav4ik-SharperItemIcons` and select your resolution settings.

The plugin needs the BepInEx 5 and Harmony installation supplied with the supported SPT client. The F12 settings window uses SPT's Configuration Manager. Additional dependencies are required only for building from source.

For an upgrade from an earlier development version, replace the old `Codex.SharperItemIcons.dll`. Use a single copy of the plugin DLL. The existing configuration continues to use the same GUID and file path.

## Settings

| Section | Setting | Function |
| --- | --- | --- |
| Inventory | Icon resolution | Resolution multiplier for item thumbnails. |
| Inventory | Apply changes without restarting | Enable application in the current session. When disabled, settings take effect on the next launch. |
| Interface icons | HUD resolution | Weight, health, hydration and energy symbols in the character stats row. |
| Interface icons | Bottom bar resolution | Navigation symbols in the bottom menu bar. |
| Interface icons | Hideout markers resolution | Module symbols on the hideout overview map. |
| Interface icons | Main menu hover resolution | Character, trade, hideout and exit symbols shown on hover. |

The configuration file is `BepInEx/config/local.codex.spt.sharperitemicons.cfg`.

## Performance

A 2.0x multiplier requests twice the width and height, approximately four times the pixels of the original item thumbnail before allocation caps. Creating and refreshing images consumes CPU/GPU time and memory. The effect depends on the number and size of icons visible. Live refresh is queued, so updating a large inventory can take time.

The plugin limits item thumbnails to 4096 pixels per edge and approximately 8 million pixels per image. Selected interface groups each have a 16-million-pixel texture budget and a 128-texture cap.

## Uninstallation

1. Close the game.
2. Remove `BepInEx/plugins/Codex.SharperItemIcons.dll`.
3. Optionally remove `BepInEx/config/local.codex.spt.sharperitemicons.cfg`.

The extra item-cache folders use names starting with `Codex-SharperItemIcons-x` under the game's item cache. They can be removed while the game is closed to reclaim their disk space.

## Build from source

Use Windows with .NET Framework 4.8 and a local SPT 4.1.6 installation that has already reached the main menu once. The script uses that installation's BepInEx and client assemblies as local references.

From PowerShell in this repository:

```powershell
.\build.ps1 -GamePath 'D:\Games\SPT'
.\package.ps1
```

The DLL is written to `artifacts/bin/`. The installable ZIP is written to `artifacts/release/`. Build outputs are ignored by Git.

Game assemblies, BepInEx assemblies and game textures are obtained from the user's installation at build time or runtime. The repository contains the plugin's C# source and build scripts.

## Support

Report problems through the repository's Issues page. Include the plugin version, SPT version, selected resolution settings, whether live application is enabled, relevant excerpts from `BepInEx/LogOutput.log`, and steps to reproduce the problem. Remove personal information from logs before sharing.

## License and credits

The plugin code is provided under the MIT license. See `LICENSE`.

The plugin was developed with OpenAI Codex assistance. SPT, BepInEx, Harmony and Escape from Tarkov belong to their respective contributors and rights holders and retain their own licenses.
