![J-Stars Victory VS+ Mod Loader](JStars-ModLoader-Discord-Banner.jpg)

# J-Stars Victory VS+ Mod Loader (v1.3.0)
**For PS4 `CUSA01593` v01.02 + J-Project Re:+ v1.0.1re-b (offline play), and the PS3 port J-Stars Victory VS-EX: Fan Revival (`BLUS31519`)**

> **Download the latest ready-to-run build:** [GitHub Releases](https://github.com/MohammedHero7/J-Stars-Mod-Loader/releases/latest) (`J-Stars-ModLoader-v1.3.0.zip`)

---

## Features
- **Expanded Geometry, VRAM, Main & Dynamic Packet Memory Limits (High-Poly Model Support!):** Automatically expands J-Stars' hardcoded PS3-era per-character/map memory ceilings in memory (`eboot.bin` is never modified on disk):
  - **Geometry (`_i.pak` IORAM):** `540 KB` → **`24 MB – 64 MB`** per fighter/map (**45×** increase!)
  - **VRAM (`_v.pak` Textures & Vertex Buffers):** `17.8 MB` → **`64 MB – 192 MB`** per fighter/map (**3.6×** increase!)
  - **Main RAM (`_m.pak` Skeleton/Model):** `6.7 MB` (`3.3 MB` supports) → **`32 MB – 96 MB`** (**5×–10×** increase!)
  - **`SpDynamicPacket` & `SpDynamicPacket Video`:** `6 MB` → **`32 MB (×3)`** and `256 KB` → **`16 MB (×2)`** (prevents high-poly frame vertex/skinning buffer overflows on Character Select and in Battle!)
- **Asset Replacement Mods (Zero-Corruption CPK TOC Masking):** Replace any of the 22,564 files across all 7 `.cpk` archives (models, textures, BGM/voices, UI, stages, effects) with **unlimited file size**, without breaking `eboot.bin` size/count verification or `Prepare-HUD.exe`.
- **Add-on Characters & Add-on Maps (True Independent Slots — Directly in the Game's Native Menus!):**
  - **Add-on Characters** appear as **real selectable character tiles right inside the native Character Select grid** (filling the empty grey slots after `?` on page **`07 / 07`** and automatically expanding to **`08 / 08`**, **`09 / 09`**, ... as you add more!), with their own name in the Character Select bubble **and** Battle HUD HP bar / overhead nameplate.
  - **True Per-Seat Isolation (No Mirror Conflict):** Each Add-on Character loads into its own independent model/texture/moveset/voice slot per battle seat — you can fight **Cyber Blue Goku vs. Vanilla Goku** (or multiple custom Goku variations) in the **exact same match** simultaneously!
  - **Add-on Maps** appear **directly inside the native Stage Select `< Stage Name >` carousel** — just press Left/Right past the vanilla stages to pick your custom map with its own name and preview!
  - Powered by the bundled **Mod-Enabled `jstars_runtime.exe`** (`runtime\jstars_runtime_modded.exe`), keeping all 39 vanilla characters and 12 vanilla maps 100% intact.
- **Mod Media:** Supports separate square **Mod Logo** (`logo.png`) and widescreen **Banner Bar** (`banner.png`).
- **Built-In Auto-Updater (GitHub Releases):** Automatically checks GitHub Releases on startup and updates `JStarsModLoader.exe` + `runtime\jstars_runtime_modded.exe` in 1 click without ever touching your `mods\`, `backups\`, `config.json`, or profiles. Also supports offline updates via **Install Update from Local ZIP…**.
- **Offline only:** the port matches online players only with identical program and game files. To play online, turn your mods off, deploy, and restore the stock runtime.
- **One-Click Vanilla Restore:** Restore every `.cpk` bit-for-bit and revert to the stock J-Project Re:+ runtime at any time from Settings.

---

## Quick Start
1. Install [J-Project Re:+ v1.0.1re-b](https://github.com/2ndstatus/JProjectRePlus/releases) or newer, then extract `J-Stars-ModLoader-v1.3.0.zip` anywhere on your PC and run **`JStarsModLoader.exe`**.
2. In **Settings**, confirm your **Game Folder** (`CUSA01593-patch`) and **Launcher** (`J-Project-REplus-Launcher.exe`).
3. Drag & drop any mod `.zip` (or click **+ Install Mod**):
   - **Replacement mods** work with both the stock and mod-enabled runtime.
   - **Add-on Character / Add-on Map mods** automatically activate the bundled Mod-Enabled Runtime (backing up your stock runtime to `backups\runtime\`).
4. Toggle your mods ON and click **Deploy & Launch Re:+**.
5. **In-Game Selection:**
   - **Add-on Characters:** Open **Character Select**, tab to page **`07 / 07`** (or **`08 / 08`+** with `L1 / R1`), move the cursor onto your custom fighter's tile right below `?`, and press **X**!
   - **Add-on Maps:** Open **Stage Select**, press **Left / Right** on `< Stage Select >` to cycle past the vanilla stages directly to your custom map (e.g. `< Crimson Namek >`), and press **X**!

---

## PS3 Port (J-Stars Victory VS-EX: Fan Revival)
The Mod Loader can also deploy to the PS3 port (`BLUS31519` US 1.00, built on your PC by the port's `run.cmd`).

1. Build the port once: run `run.cmd` in the port folder (it asks for your disc folder that holds `PS3_GAME` and your decrypted `EBOOT.elf`; RPCS3's *Decrypt PS3 Binaries* makes one from `PS3_GAME\USRDIR\EBOOT.BIN`).
2. In **Settings → Game Target**, click **PS3 — JSP Fan Revival port**. The port folder (the one with `jsp-launcher.exe`) is detected automatically or picked with **Browse…**.
3. Enable your mods and click **Deploy & Launch PS3 Port**.

How it works: the port has its own mod framework. Deploy writes each loadable mod to `<port>\mods\<id>\` (`files\…` + a `mod.json` with the SHA-256 of every file) and lists it in `<port>\mods.txt`; the port serves the replaced archive entries itself, so the disc files are never modified. **Restore Vanilla** removes only the folders and `mods.txt` lines the Mod Loader wrote (mods you added to the port by hand stay). **Verify Game & CPK Integrity** (Activity Log) shows the port's own `[mods]` report from its last start (`game\run\play_stderr.txt`).

**Convert to PS3** (mod details panel, or `--convert-ps3 <mod folder>`): makes a PS3 copy (`<mod>-PS3`, marked `"platform": "ps3"`) of a PS4 mod; an Add-on stays an Add-on. Needs both game folders (the vanilla PS4 files say where the mod's data is). It converts:
- **Textures**: re-laid-out from the PS4 tiling to the PS3 layout (DXT1/DXT5 byte-exact, BC5 normal maps → PS3 DXT5-style, uncompressed textures linear or RSX-swizzled as the PS3 record is); unchanged ones keep the PS3 disc's bytes, another size is resized to the PS3 one.
- **Fighter models** (`_m`/`_i`): meshes, materials and bone lists, against the PS3 disc's model.
- **Battle packs** (`battle_character`, nested effect packs): effect colors (Ki, dashes, auras) and the battle HUD images.
- **Stages** (`map/battle_map`): changed meshes (attributes learnt from the vanilla meshes on both discs), hidden objects (collapsed in place), collision, start positions and stage parameters.

PS3 copies are never deployed to the PS4 game.

**Larger files on the PS3 port** (`runtime-patches/ps3-port/grown-archives.patch`, applied to the port's `port\` sources, then `run.cmd` rebuilds): the PS3 EBOOT checks every archive's size against a table (`0x0094FCB0`); the patch sets that row to the new size at start-up and puts a replacement that does not fit its slot after the archive's end. The Mod Loader detects a port built with it and then allows larger files (US disc only).

PS3 limits (the port's rules, checked before deploying so a refused mod is skipped with the reason in the log):
- Files must be **PS3-format** (big-endian `STPK` packs). PS4 mods (little-endian `KPTS`) cannot load on the PS3 port; sound banks (`.acb` / `.awb`) are the same on both.
- Without the patch above, a replacement may be at most its original size rounded up to 2 KB (the port writes it in place).
- **Add-on Characters** become new fighters on the select screen (ids 19, 20, 21, after their base fighter) with their own name, select card (cut from the mod's standing art, as on PS4) and model; their other files come from the base fighter. The port must be built with the patch above (it adds the select screen and name hooks).
- **Add-on Maps** become new stages in Stage Select after the stock ones, with their own name and preview (two preview slots); the port serves the add-on's files for its base stage only while it is the chosen stage, so the stock stage stays untouched. The game gives a battle stage fixed memory (graphics 42 MiB, scene 5.72 MiB): Deploy warns when an add-on stage is larger.
- Mods that change gameplay files turn the port's online play off for that session.
- Use the **CPK Asset Browser** (it lists the PS3 disc's archives while the PS3 target is active) to extract PS3 assets as a starting point for PS3 mods.

CLI: `JStarsModLoader.exe --target ps3 [port-folder]`, `--deploy`, `--restore`, `--launch`, `--ps3-log`, `--status`.

---

## Creating an Add-on Character or Add-on Map Mod
Include a `mod.json` at the root of your mod `.zip`:
```json
{
  "id": "my-custom-fighter",
  "name": "Cyber Blue Goku",
  "version": "1.0.0",
  "author": "YourName",
  "category": "Character",
  "mod_type": "character",
  "base_character_id": 7,
  "logo": "logo.png",
  "banner": "banner.png",
  "files": {
    "character/model/character_model_007_v.pak": "character/model/character_model_007_v.pak"
  }
}
```
For an Add-on Map, set `"mod_type": "map"` and `"base_map_id": 0` (0 = Planet Namek, etc.). You can also create and configure Add-on Characters/Maps visually using **+ New** or **Edit Info** inside the Mod Loader!

**Several maps in one mod:** keep `"mod_type": "map"` and list the maps; each one has its own folder inside the mod, laid out like a single-map mod, and becomes its own stage in Stage Select:

```json
"maps": [
  { "id": "matterhorn-a", "name": "Matterhorn", "folder": "matterhorn-a", "base_map_id": 0 },
  { "id": "leaf-a", "name": "Hidden Leaf Village", "folder": "leaf-a", "base_map_id": 0 }
]
```

---

## Runtime source
`runtime\jstars_runtime_modded.exe` is J-Project Re:+ v1.0.1re-b (GPL-2.0-or-later, based on shadPS4) with the changes in [`runtime-patches/port-v1.0.1re-b.patch`](runtime-patches/port-v1.0.1re-b.patch). To rebuild it, download `J-Project-REplus-v1.0.1re-b-Source.zip` from the [port's releases](https://github.com/2ndstatus/JProjectRePlus/releases/tag/v1.0.1re-b), run `patch -p1 --binary < port-v1.0.1re-b.patch` in its folder, then `BUILD.ps1`.

---

## Automatic Updates (GitHub Releases)
- **For Players:** Built-in auto-updates are pre-configured for **[MohammedHero7/J-Stars-Mod-Loader](https://github.com/MohammedHero7/J-Stars-Mod-Loader/releases)**. Whenever a new release is published, the top-right **↻ Updates** button turns green (**⬆ Update vX.Y.Z**) — click it to view release notes and update both the Mod Loader and Mod-Enabled runtime in 1 click. Your `mods\`, `backups\`, and `config.json` are never touched.
- **For Maintainers (Publishing a New Release):**
  1. Run `.\pack-release.ps1 -Version 1.2.0` to bump the version, rebuild `JStarsModLoader.exe`, and generate `J-Stars-ModLoader-v1.2.0.zip`.
  2. Go to **[Releases → Draft a new release](https://github.com/MohammedHero7/J-Stars-Mod-Loader/releases/new)**, set the tag to `v1.2.0`, paste your changelog, attach `J-Stars-ModLoader-v1.2.0.zip`, and click **Publish release**.
  3. Everyone's Mod Loader will automatically detect the release and update in 1 click!
