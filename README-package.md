# Sharper Item Icons 4.0.6

Client test build for SPT 5.0.1, client 48982, Unity 6000.5.7f1 and BepInEx 6 IL2CPP. Created by ahav4ik. MIT license. Development and documentation used substantial AI assistance from OpenAI Codex.

Plugin ID `local.codex.spt.sharperitemicons`  
Configuration Manager entry `ahav4ik-SharperItemIcons`  
[Source repository](https://github.com/ahav4ik/sharper-item-icons)

## Install

1. Close the client. Use version 3.0.0 on SPT 4.1.6. Keep only one copy of the plugin in an SPT installation.
2. Extract **SharperItemIcons-4.0.6.zip** into the SPT 5.0.1 directory containing EscapeFromTarkov.exe. The plugin goes in `BepInEx/plugins/Codex.SharperItemIcons.dll`. Replace an old copy at that path if necessary.
3. Start SPT and wait for the main menu. Open Configuration Manager using its assigned key (usually F1 or F12). Open **ahav4ik-SharperItemIcons → Inventory**.
4. Run **Check**. Choose a resolution and use **Apply now**. Verify the stash and a trader before preparing the full cache.

## Controls

- **Check** reads item templates, presets and saved builds, then checks references against the client's bundle manifest. Repeat after changing item mods. Check creates no thumbnail PNGs.
- **Apply now** saves the active scale and schedules visible thumbnails for refresh. Newly requested icons follow that scale. 1.0x restores stock resolution. Values from 1.1x through 2.0x request higher resolution in 0.1x steps.
- **Sampling** switches immediately between Classic (3.0) and Extra. Classic uses the original scale and framing with the SPT 5 camera. Extra starts enabled. It takes a larger intermediate capture when the old pixel budget allows it and averages the covered samples once. At 1.0x both use stock resolution. Switching modes keeps existing files, but only matching thumbnails are reused.
- **Update** optionally renders the checked catalog at the selected scale. **Update changes** reuses verified entries at the saved scale. These operations can be slow. Run them in the main menu. **Cancel** leaves the last published generation available. Individual items can be skipped or fail without stopping the rest.
- **Update** and **Apply now** are separate. Selecting a value alone does not change the active resolution.

## Switching screens

Once a thumbnail is ready, returning to the stash or a trader reuses the image in memory. Hidden images have no time limit. Applying the same resolution keeps them. A new resolution, sampling mode, visual variant or client session may require new images. Raid and menu images use separate keys.

The session cache grows on demand. Its target is one twelfth of reported video memory, between 256 and 1536 MiB. The oldest inactive images are released first under pressure. Visible images are kept. The reported size is an estimate of texture storage. The optional Update creates a separate disk cache. It is not required for switching menus.

The BepInEx log shows cumulative active hits, restored images, disk reads, camera requests and pressure evictions under "Session icons totals".

## Rendering and limits

3D items use the original cell dimensions for camera framing and a larger camera image for capture. No contrast, sharpening or color pass is applied. The log reports the framing dimensions, camera readback and output dimensions. The readback is already resolved by the game. Separate sprites and packed atlases use a resampled copy. This cannot restore detail missing from the original image. Display resolution affects item thumbnails, excluding HUD and navigation. At 2.0x the output contains four times the stock pixels. Extra can multiply the intermediate pixel count by up to four again, increasing processing time and memory usage. Very large requests are limited. The plugin stores its own enhanced thumbnails separately from the game's normal disk cache.

When moving from 3.x, run a fresh Check and rebuild the cache. The disk format is unchanged from 4.0.4 and 4.0.5. A change in installed plugins or SPT version can invalidate older sets. Test the live view first. Use Update once if you want to replace your saved set. Update changes becomes available for a compatible set at the selected scale. Dedicated 4.1 renderer patches for Weapon Camo and Stickers, transMOGGED and Tactical Services Control Fulton relied on Mono. This build handles their icons only when supplied through the shared item pipeline. Fika, custom renderers, other builds and live visual results are unverified.

## Reports and removal

Check `BepInEx/LogOutput.log` for the plugin load, hooks and first item dimensions. Catalog results are under `BepInEx/config/SharperItemIcons` in `check-report.json`, `update-report.json` and `checked-catalog.json`. Saved PNGs are in `BepInEx/cache/SharperItemIcons`.

Close SPT and remove `BepInEx/plugins/Codex.SharperItemIcons.dll` to uninstall. The documentation folder `BepInEx/plugins/SharperItemIcons`, its configuration file `BepInEx/config/local.codex.spt.sharperitemicons.cfg` and the two plugin-specific directories above may be removed separately.

## Build from source

Use a .NET 10 SDK, PowerShell 7 and an SPT 5.0.1 install with generated interop assemblies. Start that installation once first. From the repository root, run

```powershell
.\build.ps1 -GamePath 'D:\Games\SPT5'
.\package.ps1
```

The DLL is written to `bin/Release/net10.0` and the installable ZIP to `artifacts/release`. The project references local assemblies without redistributing them. To repeat the analyzer pass, add `-AnalyzerPath 'path\to\SPTushonka.Analyzers.IL2CPP.dll'` to the build command. The test build used [SPT's analyzer](https://wiki.sp-tushonka.com/en/modding/NuGet_Packages) version `1.3.5.1-48982.8`.
