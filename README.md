# Sharper Item Icons

Render inventory, trader and flea market item thumbnails at up to **2.0×** their original resolution. The game camera keeps the same framing and the item occupies the same slots. There is no sharpening or contrast filter.

| Your SPT version | Download | Client build |
| --- | --- | --- |
| **5.0.1** | [Sharper Item Icons 4.0.6](https://github.com/ahav4ik/sharper-item-icons/releases/tag/v4.0.6) | 48982 |
| 4.1.6 | [Sharper Item Icons 3.0.0](https://github.com/ahav4ik/sharper-item-icons/releases/tag/v3.0.0) | 40743 |

## Install and try it

1. Close the game. Download **SharperItemIcons-4.0.6.zip** from the release assets.
2. Extract it into the folder containing `EscapeFromTarkov.exe`. Replace `BepInEx/plugins/Codex.SharperItemIcons.dll` if prompted. Keep a single copy.
3. Start SPT and wait for the main menu. Open **F12 → ahav4ik-SharperItemIcons → Inventory**. If you changed the Configuration Manager shortcut, use that key.
4. Run **Check**. Choose a resolution, for example **1.9×**, and click **Apply now**. Open your stash to compare. To restore the original resolution, apply **1.0 (Off)**.

**You can start playing after Apply now.** The optional **Update** button prepares thousands of thumbnails on disk and can take a long time. It does not increase image quality.

## Classic or Extra?

**Classic (3.0)** renders at the selected resolution. **Extra** is enabled by default. When the texture budget allows, it captures a larger intermediate image and averages samples down to the same output size. This can smooth jagged edges at the cost of more work during generation. Switching modes takes effect immediately.

Ready-made 2D sprites and packed atlases are resampled from the supplied image. This cannot restore detail missing from the source. The plugin only changes item thumbnails.

## Cache and catalog

- **Check** scans loaded templates, presets and saved builds. Repeat it after changing item mods or migrating from 3.0.0. A missing item resource can be reported while other items remain usable.
- **Apply now** saves the selected resolution and refreshes visible items first. Other icons are generated as needed. Choose from 1.0× to 2.0× in 0.1× steps.
- **Session cache** reuses finished icons when you return to a trader or your stash. The oldest inactive images can be evicted when memory is tight. Changes to scale, sampling, item appearance or game session may require new images. Raid and menu icons are tracked separately.
- **Update** prepares a full disk cache for future launches. Stay in the main menu. **Update changes** reuses compatible thumbnails at the saved scale. **Cancel** stops preparation before publication and retains the last completed set.

At 2.0× the output can contain four times as many pixels. Large textures are capped. For diagnostics see `BepInEx/LogOutput.log` and the reports in `BepInEx/config/SharperItemIcons`.

## Compatibility

The author tested Check, applying resolutions and both sampling modes on SPT 5.0.1, client 48982. One deprecated container lacked a bundle during the catalog check. Full disk preparation, Fika and third-party custom renderers have not been verified on this release. The plugin uses SPT's bundled BepInEx 6 and Configuration Manager. No server mod is required.

## Uninstall

Close the game and remove `BepInEx/plugins/Codex.SharperItemIcons.dll`. To remove saved settings, reports, documentation and prepared images, also remove these plugin-specific paths.

- `BepInEx/config/local.codex.spt.sharperitemicons.cfg`
- `BepInEx/config/SharperItemIcons`
- `BepInEx/plugins/SharperItemIcons`
- `BepInEx/cache/SharperItemIcons`

## Build from source

Use Windows, .NET SDK 10, PowerShell 7 and a local SPT 5.0.1 installation. Start the client once to generate its interop assemblies.

```powershell
.\build.ps1 -GamePath 'D:\Games\SPT5'
.\verify-catalog.ps1 -GamePath 'D:\Games\SPT5'
.\package.ps1
```

The build outputs `bin/Release/net10.0/Codex.SharperItemIcons.dll` and `artifacts/release/SharperItemIcons-4.0.6.zip`. The packaged guide is preserved in `README-package.md` from the tested build. Game libraries are not redistributed.

**Plugin GUID** `local.codex.spt.sharperitemicons`

**Author** ahav4ik · [MIT license](LICENSE) · [Changelog](CHANGELOG.md)

Developed with OpenAI Codex assistance, including substantial AI-generated code and documentation. The two comparison images in this repository are AI-generated concept illustrations. They do not show measured results from this release.
