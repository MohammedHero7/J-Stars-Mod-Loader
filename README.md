![J-Stars Victory VS+ Mod Loader](JStars-ModLoader-Discord-Banner.jpg)

# J-Stars Victory VS+ Mod Loader (v1.2.0)
**For PS4 `CUSA01593` v01.02 + J-Project Re:+ (Offline)**

> **Download the latest ready-to-run build:** [GitHub Releases](https://github.com/MohammedHero7/J-Stars-Mod-Loader/releases/latest) (`J-Stars-ModLoader-v1.2.0.zip`)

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
- **One-Click Vanilla Restore:** Restore every `.cpk` bit-for-bit and revert to the stock J-Project Re:+ runtime at any time from Settings.

---

## Quick Start
1. Extract `J-Stars-ModLoader-v1.1.0.zip` anywhere on your PC and run **`JStarsModLoader.exe`**.
2. In **Settings**, confirm your **Game Folder** (`CUSA01593-patch`) and **Launcher** (`J-Project-REplus-Launcher.exe`).
3. Drag & drop any mod `.zip` (or click **+ Install Mod**):
   - **Replacement mods** work with both the stock and mod-enabled runtime.
   - **Add-on Character / Add-on Map mods** automatically activate the bundled Mod-Enabled Runtime (backing up your stock runtime to `backups\runtime\`).
4. Toggle your mods ON and click **Deploy & Launch Re:+**.
5. **In-Game Selection:**
   - **Add-on Characters:** Open **Character Select**, tab to page **`07 / 07`** (or **`08 / 08`+** with `L1 / R1`), move the cursor onto your custom fighter's tile right below `?`, and press **X**!
   - **Add-on Maps:** Open **Stage Select**, press **Left / Right** on `< Stage Select >` to cycle past the vanilla stages directly to your custom map (e.g. `< Crimson Namek >`), and press **X**!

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

---

## Automatic Updates (GitHub Releases)
- **For Players:** Built-in auto-updates are pre-configured for **[MohammedHero7/J-Stars-Mod-Loader](https://github.com/MohammedHero7/J-Stars-Mod-Loader/releases)**. Whenever a new release is published, the top-right **↻ Updates** button turns green (**⬆ Update vX.Y.Z**) — click it to view release notes and update both the Mod Loader and Mod-Enabled runtime in 1 click. Your `mods\`, `backups\`, and `config.json` are never touched.
- **For Maintainers (Publishing a New Release):**
  1. Run `.\pack-release.ps1 -Version 1.2.0` to bump the version, rebuild `JStarsModLoader.exe`, and generate `J-Stars-ModLoader-v1.2.0.zip`.
  2. Go to **[Releases → Draft a new release](https://github.com/MohammedHero7/J-Stars-Mod-Loader/releases/new)**, set the tag to `v1.2.0`, paste your changelog, attach `J-Stars-ModLoader-v1.2.0.zip`, and click **Publish release**.
  3. Everyone's Mod Loader will automatically detect the release and update in 1 click!
