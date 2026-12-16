# Changelog

## 1.2.0

### New widgets
- **REAPER loudness** – the master's loudness as a scrolling graph with the current value: integrated, short-term or momentary (LUFS-I / LUFS-S / LUFS-M), 10, 30 or 60 seconds shown, adjustable scale, optional target line (−14, −16, −18, −23 EBU R128, −24 ATSC A/85). With a target, the graph is yellow above it, green up to it and blue more than 12 LU below it. The other values and LRA can be shown small below (e.g. "M −20.1 · S −21.3 · LRA 6.2").
- **REAPER loudness radar** *(preview)* – a loudness radar: short-term loudness (LUFS-S) drawn around a circle with a rotating pointer (1, 2, 4, 8, 15 or 30 minutes or 1 hour per turn), color bands around the target, momentary loudness (LUFS-M) as a ring on the outside and integrated loudness (LUFS-I) in the center. Best on a square tile (e.g. 2×2).
- **REAPER region ring** – up to 8 rings in the region's color that fill while a region plays, with elapsed time and region name inside. Follows the current region (newest or longest of overlapping ones) or a fixed region. Ring or arc style.

### New actions and variables
- **Loudness: Reset meter** – resets REAPER's loudness meter, e.g. as Short or Long Press on a loudness widget (REAPER 7.82 or later).
- **Loudness variables:** `reaper_lufs_m`, `reaper_lufs_s`, `reaper_lufs_i`, `reaper_lra`, `reaper_loudness_status` – available while a loudness widget is open.
- **REAPER regions** variable catalog: elapsed time and name per region, e.g. for Macro Deck's Gauges widget (style Ring, Max 0 = automatic).

### Platforms
- **Linux (x64)** is now supported.

### Improvements
- The REAPER resource path is now recognized by `reaper.ini`, so a fresh REAPER installation without custom actions is accepted. Linux hint added (`~/.config/REAPER`).

### Requirements for the loudness widgets
- Put REAPER's stock **JS: Loudness Meter Peak/RMS/LUFS (Cockos)** on the master track (master FX or monitoring FX). The meter needs no special settings.
- After updating: in the plugin settings tick **Install/update REAPER scripts**, save, and run `ReaperDeck_Setup.lua` in REAPER once more – it adds the new script `ReaperDeck_Loudness.lua`. ReaperDeck starts and stops the script by itself.

### Compatibility
- Existing buttons, widgets and settings keep working; nothing to change after updating.

## 1.1.0

Second release.

## 1.0.0

First release.
