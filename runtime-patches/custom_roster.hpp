// SPDX-License-Identifier: GPL-2.0-or-later
#pragma once
#include "mods.hpp"
#include "training_hooks.hpp"
#include "training_runtime.hpp"
#include "stage_trace.hpp"
#include "destroyed_stage.hpp"
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace JStarsCustomRoster {

namespace fs = std::filesystem;

inline constexpr int CustomCharBaseId = 1000;
inline constexpr int CustomMapBaseId  = 100;
inline constexpr int MaxGridCols      = 128;
// Merged UI texture numbering written by the Mod Loader (see AddonUiMerger.cs):
//   Character Select portrait  : _rgb8_256_chara_ico_{CustomCharTextureBase + ui_slot}.png  (progress_character_img_ALL)
//   Stage Select preview/logo  : 512_256_map_ico_{CustomMapTextureBase + ui_slot}.png,
//                                _rgb8_512_256_map_ico_tx_{CustomMapTextureBase + ui_slot}.png (progress_scene_map_select_*)
inline constexpr int CustomCharTextureBase = 1000;
inline constexpr int CustomMapTextureBase  = 100;

struct CustomCharacter {
    std::string id;
    std::string name;
    std::u16string name_u16;
    std::string author;
    int base_character_id{0};
    int ui_slot{0};
    std::unordered_map<std::string, fs::path> files; // normalized rel under data/PS4/ -> host path
};

struct CustomMap {
    std::string id;
    std::string name;
    std::u16string name_u16;
    std::string author;
    int base_map_id{0};
    int ui_slot{0};
    std::unordered_map<std::string, fs::path> files; // normalized rel under data/PS4/ -> host path
};

inline std::recursive_mutex gate;
inline uintptr_t base{};
inline bool loaded{};
inline std::vector<CustomCharacter> characters;
inline std::vector<CustomMap> maps;

// Extended native Character Select grid buffers (4 rows per column)
inline int grid_custom[MaxGridCols][4]{};
inline int grid_base[MaxGridCols][4]{};
inline int grid_icon[MaxGridCols][4]{};   // grid_base, but custom cells use their merged portrait id when present
inline bool grid_ready{false};

// Live selection state across all 6 battle seats (0..3 playable, 4..5 support)
inline std::array<int, 6> seat_custom_char{-1, -1, -1, -1, -1, -1};
inline int selected_map_index{-1};  // -1 = vanilla, 0..M-1 = custom map
inline int active_map_index{-1};    // committed map for current/next battle

// Menu visibility tracking (timestamps for optional L2/R2 quick-cycle fallback)
inline std::atomic<int64_t> last_css_tick_ms{0};
inline std::atomic<int64_t> last_stage_tick_ms{0};
inline std::atomic<int> stage_panel_state{0};
inline std::atomic<int> stage_preview_map{-1};

// Pad edge detection per controller
inline std::array<uint32_t, 2> prev_pad{0, 0};
inline constexpr uint32_t PadL2 = 0x100u;
inline constexpr uint32_t PadR2 = 0x200u;

// Active per-match file override table (normalized lowercase rel path under data/PS4/ -> host file path)
// Used for active Custom Map overrides (Custom Characters load per-seat via isolated custom_char/<idx>/ paths!)
inline std::unordered_map<std::string, fs::path> active_overrides;

// Thread-local custom character index active during BattleResourceManager::LoadSeat (0x97a40)
inline thread_local int tl_loading_custom_char{-1};

// Hooks
inline JStarsTraining::EntryHook css_hook;
inline JStarsTraining::EntryHook binder_find_hook;
inline JStarsTraining::EntryHook binder_size_hook;
inline JStarsTraining::EntryHook fallback_confirm_hook;
inline JStarsTraining::EntryHook fallback_render_hook;

// Native Character Select grid & name hooks
inline JStarsTraining::EntryHook build_grid_hook;
inline JStarsTraining::EntryHook confirm_slot_hook;
inline JStarsTraining::EntryHook portrait_icon_hook;
inline JStarsTraining::EntryHook series_logo_hook;
inline JStarsTraining::EntryHook chara_name_hook;
inline JStarsTraining::EntryHook seat_portrait_hook;

// Per-seat independent battle character loading & Battle HUD name hooks
inline JStarsTraining::EntryHook load_seat_hook;
inline JStarsTraining::EntryHook set_file_path_hook;
inline JStarsTraining::EntryHook battle_hud_names_hook;

// Native Stage Select carousel hooks
inline JStarsTraining::EntryHook stage_dispatch_hook;
inline JStarsTraining::EntryHook stage_thumb_hook;
inline JStarsTraining::EntryHook stage_label_static_hook;
inline JStarsTraining::EntryHook stage_label_slide_hook;

// Expanded Geometry / VRAM / Main / Dynamic Packet memory limit hooks (always active!)
inline JStarsTraining::EntryHook subheap_init_hook;
inline JStarsTraining::EntryHook dynamic_packet_init_hook;
inline JStarsTraining::EntryHook alloc_slot_block_hook;

inline void __attribute__((sysv_abi)) SubHeapInitHook(
    void* self, int heap_idx, uint32_t size, uint32_t align, int flags) {
    using Native = void(__attribute__((sysv_abi))*)(void*, int, uint32_t, uint32_t, int);
    uint32_t expanded = size;
    if (size > 0) {
        if (heap_idx == 2) {
            // IORAM (_i.pak geometry buffers, 1,024 MB master heap):
            // Vanilla Battle/CSS fighters are choked to 0x87000 (540 KB), Map to 0x1a3000 (1.64 MB), Common to 0x2c6000 (2.77 MB).
            // Permanent pools are 0x1e0000 (1.88 MB x6). Keep total well below 400 MB / 1,024 MB!
            if (size == 0x87000u || size == 0x1a3000u || size == 0x2c6000u) {
                expanded = 24u * 1024u * 1024u; // 24 MB Geometry pool per fighter/map (45x vanilla!)
            } else if (size >= 0x400000u) {
                expanded = std::min<uint32_t>(size * 2u, 32u * 1024u * 1024u);
            } else if (size >= 0x100000u) {
                expanded = 8u * 1024u * 1024u; // 8 MB for permanent 1.88 MB pools
            }
        } else if (heap_idx == 3) {
            // VRAM (_v.pak textures & vertex buffers, 3,072 MB master heap):
            // Only expand large Character/Map pools (>= 16 MB) to 64 MB - 128 MB; leave small UI/permanent pools untouched.
            if (size >= 0x1000000u) {
                const uint64_t scaled = static_cast<uint64_t>(size) * 2ull;
                expanded = static_cast<uint32_t>(std::min<uint64_t>(
                    std::max<uint64_t>(scaled, 64ull * 1024ull * 1024ull),
                    128ull * 1024ull * 1024ull));
            }
        } else if (heap_idx == 0) {
            // Main RAM (_m.pak models/skeletons) ONLY has a 240 MB (0x0f000000) master heap!
            // NEVER expand small permanent/UI pools (< 3 MB). Only expand Character/Map pools (>= 3 MB) to 12 MB
            // so total Battle Main usage stays ~126 MB / 240 MB (>110 MB free!).
            if (size >= 0x300000u && size < 0xC00000u) {
                expanded = 12u * 1024u * 1024u;
            }
        }
        if (expanded != size) {
            std::printf("JSTARS_MEM_EXPAND subheap heap=%d orig=0x%x (%.2f MB) -> expanded=0x%x (%.2f MB)\n",
                        heap_idx, size, size / 1048576.0, expanded, expanded / 1048576.0);
            std::fflush(stdout);
        }
    }
    reinterpret_cast<Native>(subheap_init_hook.Original())(self, heap_idx, expanded, align, flags);
}

inline void __attribute__((sysv_abi)) DynamicPacketInitHook(void* app, void* cfg) {
    using Native = void(__attribute__((sysv_abi))*)(void*, void*);
    if (cfg) {
        auto* pkt_size = reinterpret_cast<uint32_t*>(reinterpret_cast<uintptr_t>(cfg) + 0x40);
        auto* vid_size = reinterpret_cast<uint32_t*>(reinterpret_cast<uintptr_t>(cfg) + 0x48);
        const uint32_t orig_pkt = *pkt_size;
        const uint32_t orig_vid = *vid_size;
        if (orig_pkt > 0 && orig_pkt < 0x1000000u) *pkt_size = 0x1000000u; // 6 MB -> 16 MB (x3 = 48 MB)
        if (orig_vid > 0 && orig_vid < 0x800000u)  *vid_size = 0x800000u;  // 256 KB -> 8 MB (x2 = 16 MB)
        std::printf("JSTARS_MEM_EXPAND dynamic_packet pkt=0x%x->0x%x vid=0x%x->0x%x\n",
                    orig_pkt, *pkt_size, orig_vid, *vid_size);
        std::fflush(stdout);
    }
    reinterpret_cast<Native>(dynamic_packet_init_hook.Original())(app, cfg);
}

// Shared UI packs are loaded (decompressed) into fixed slot buffers sized exactly for the vanilla files.
// The Mod Loader appends Add-on textures to some of them, so grow exactly those buffers to fit the deployed file.
struct PackBuffer {
    int mem_type;
    int slot;
    uint32_t vanilla_size;
    uint32_t align;
    const char* rel; // under data/PS4/
    uint32_t needed{0};
};
inline PackBuffer pack_buffers[] = {
    {1, 1, 0xd36000u, 0x1000u, "progress/character_img/progress_character_img_ALL_v.pak"},
    {0, 0, 0x2800u,   0x40u,   "progress/character_img/progress_character_img_ALL_m.pak"},
    {0, 0, 0x8000u,   0x40u,   "progress/character_img/progress_character_img_ALL_m.pak"},
};

// Decompressed size of a deployed pack ($CMP header) or its raw size; 0 when absent.
inline uint32_t DeployedPackSize(const fs::path& file) {
    std::error_code ec;
    if (!fs::is_regular_file(file, ec)) return 0;
    std::ifstream f(file, std::ios::binary);
    unsigned char h[0x20]{};
    if (!f.read(reinterpret_cast<char*>(h), sizeof(h))) return static_cast<uint32_t>(fs::file_size(file, ec));
    if (std::memcmp(h, "$CMP", 4) == 0) {
        return (uint32_t{h[16]} << 24) | (uint32_t{h[17]} << 16) | (uint32_t{h[18]} << 8) | uint32_t{h[19]};
    }
    return static_cast<uint32_t>(fs::file_size(file, ec));
}

inline void ScanPackBuffers(const fs::path& game_folder) {
    for (auto& b : pack_buffers) {
        b.needed = DeployedPackSize(game_folder / "data" / "PS4" / fs::u8path(b.rel));
        if (b.needed > b.vanilla_size) {
            std::printf("JSTARS_CUSTOM_ROSTER pack_buffer '%s' needs 0x%x (vanilla buffer 0x%x)\n",
                        b.rel, b.needed, b.vanilla_size);
            std::fflush(stdout);
        }
    }
}

inline void __attribute__((sysv_abi)) AllocSlotBlockHook(
    void* loader, int mem_type, int slot_idx, uint32_t size, uint32_t align) {
    using Native = void(__attribute__((sysv_abi))*)(void*, int, int, uint32_t, uint32_t);
    uint32_t expanded = size;
    for (const auto& b : pack_buffers) {
        if (b.mem_type == mem_type && b.slot == slot_idx && b.vanilla_size == size && b.align == align &&
            b.needed > size) {
            expanded = (b.needed + 0x1000u + 0xfffu) & ~0xfffu;
            std::printf("JSTARS_MEM_EXPAND pack_buffer '%s' type=%d slot=%d 0x%x -> 0x%x\n",
                        b.rel, mem_type, slot_idx, size, expanded);
            std::fflush(stdout);
            reinterpret_cast<void(__attribute__((sysv_abi))*)(void*, int, int, uint32_t, uint32_t)>(
                alloc_slot_block_hook.Original())(loader, mem_type, slot_idx, expanded, align);
            return;
        }
    }
    if (loader && size > 0) {
        const int pool_id = JStarsMotionProbe::Field<int>(loader, 0x20);
        if (pool_id >= 16 && pool_id <= 21) {
            // Battle Character Slots 1..6 (0x28a780 calls 0x293e70 with hardcoded 0x5b0800 / 0x1004000 / 0x87000!)
            if (mem_type == 2 && size >= 0x40000u) {
                expanded = std::max<uint32_t>(size, 20u * 1024u * 1024u); // Geometry (_i.pak): 540 KB -> 20 MB (inside 24 MB SubHeap)
            } else if (mem_type == 1 && size >= 0x800000u) {
                expanded = std::max<uint32_t>(size, 48u * 1024u * 1024u); // Textures (_v.pak): 16 MB -> 48 MB (inside 64 MB SubHeap)
            } else if (mem_type == 0 && size >= 0x100000u) {
                expanded = std::max<uint32_t>(size, 9u * 1024u * 1024u);  // Metadata (_m.pak): 5.7/1.4 MB -> 9 MB (inside 12 MB SubHeap)
            }
        } else if (pool_id == 15) {
            // Battle Map / Stage pool
            if (mem_type == 2 && size >= 0x80000u) {
                expanded = std::min<uint32_t>(size * 6u, 20u * 1024u * 1024u);
            } else if (mem_type == 1 && size >= 0x800000u) {
                expanded = std::min<uint32_t>(size * 2u, 64u * 1024u * 1024u);
            } else if (mem_type == 0 && size >= 0x100000u) {
                expanded = std::min<uint32_t>(size, 9u * 1024u * 1024u);
            }
        }
        if (expanded != size) {
            std::printf("JSTARS_MEM_EXPAND slot_block pool=%d type=%d slot=%d orig=0x%x -> expanded=0x%x\n",
                        pool_id, mem_type, slot_idx, size, expanded);
            std::fflush(stdout);
        }
    }
    reinterpret_cast<Native>(alloc_slot_block_hook.Original())(loader, mem_type, slot_idx, expanded, align);
}

inline int64_t NowMs() {
    using namespace std::chrono;
    return duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count();
}

inline std::u16string Utf8ToU16(std::string_view s) {
    std::u16string out;
    out.reserve(s.size());
    size_t i = 0;
    while (i < s.size()) {
        unsigned char c = static_cast<unsigned char>(s[i]);
        uint32_t cp = 0;
        if (c < 0x80) {
            cp = c;
            i += 1;
        } else if ((c & 0xE0) == 0xC0 && i + 1 < s.size()) {
            cp = ((c & 0x1F) << 6) | (static_cast<unsigned char>(s[i + 1]) & 0x3F);
            i += 2;
        } else if ((c & 0xF0) == 0xE0 && i + 2 < s.size()) {
            cp = ((c & 0x0F) << 12) | ((static_cast<unsigned char>(s[i + 1]) & 0x3F) << 6) |
                 (static_cast<unsigned char>(s[i + 2]) & 0x3F);
            i += 3;
        } else if ((c & 0xF8) == 0xF0 && i + 3 < s.size()) {
            cp = ((c & 0x07) << 18) | ((static_cast<unsigned char>(s[i + 1]) & 0x3F) << 12) |
                 ((static_cast<unsigned char>(s[i + 2]) & 0x3F) << 6) |
                 (static_cast<unsigned char>(s[i + 3]) & 0x3F);
            i += 4;
        } else {
            cp = '?';
            i += 1;
        }
        if (cp <= 0xFFFF) {
            out.push_back(static_cast<char16_t>(cp));
        } else {
            cp -= 0x10000;
            out.push_back(static_cast<char16_t>(0xD800 | (cp >> 10)));
            out.push_back(static_cast<char16_t>(0xDC00 | (cp & 0x3FF)));
        }
    }
    return out;
}

inline std::string NormalizeRel(std::string_view input) {
    std::string s;
    s.reserve(input.size());
    for (char c : input) {
        if (c == '\\') c = '/';
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        s.push_back(c);
    }
    while (!s.empty() && s.front() == '/') s.erase(s.begin());
    const std::string_view prefixes[] = {"app0/", "data/ps4/", "ps4/"};
    bool stripped = true;
    while (stripped) {
        stripped = false;
        for (auto p : prefixes) {
            if (s.size() > p.size() && std::string_view(s).starts_with(p)) {
                s.erase(0, p.size());
                stripped = true;
            }
        }
    }
    return s;
}

inline void RebuildActiveOverridesLocked() {
    active_overrides.clear();
    // Apply active custom map (only 1 stage is active per match).
    // Custom characters load per-seat via isolated virtual paths (custom_char/<idx>/...)
    // so vanilla fighters and multiple custom fighters can fight in the exact same match!
    if (active_map_index >= 0 && static_cast<size_t>(active_map_index) < maps.size()) {
        for (const auto& [rel, host] : maps[active_map_index].files) {
            active_overrides[rel] = host;
        }
    }
}

inline bool HasActiveOverride(std::string_view cri_path) {
    if (!loaded) return false;
    std::lock_guard lock(gate);
    if (active_overrides.empty()) return false;
    return active_overrides.find(NormalizeRel(cri_path)) != active_overrides.end();
}

inline std::optional<fs::path> ResolveDynamicHostPath(std::string_view mount_rel_path) {
    if (!loaded) return std::nullopt;
    std::lock_guard lock(gate);
    const std::string key = NormalizeRel(mount_rel_path);

    // 1. Check per-seat isolated custom character path: "custom_char/<idx>/<rel>"
    static constexpr std::string_view kCharPrefix = "custom_char/";
    if (key.size() > kCharPrefix.size() && std::string_view(key).starts_with(kCharPrefix)) {
        const size_t slash = key.find('/', kCharPrefix.size());
        if (slash != std::string::npos && slash > kCharPrefix.size()) {
            try {
                const size_t idx = static_cast<size_t>(std::stoul(key.substr(kCharPrefix.size(), slash - kCharPrefix.size())));
                const std::string inner = key.substr(slash + 1);
                if (idx < characters.size()) {
                    auto it = characters[idx].files.find(inner);
                    if (it != characters[idx].files.end()) {
                        std::error_code ec;
                        if (fs::is_regular_file(it->second, ec)) {
                            return it->second;
                        }
                    }
                }
            } catch (...) {
            }
        }
        return std::nullopt;
    }

    // 2. Check active custom map global overrides
    if (active_overrides.empty()) return std::nullopt;
    auto it = active_overrides.find(key);
    if (it == active_overrides.end()) return std::nullopt;
    std::error_code ec;
    if (!fs::is_regular_file(it->second, ec)) return std::nullopt;
    return it->second;
}

inline bool Load(const fs::path& game_folder) {
    std::lock_guard lock(gate);
    characters.clear();
    maps.clear();
    active_overrides.clear();
    seat_custom_char.fill(-1);
    selected_map_index = -1;
    active_map_index = -1;
    grid_ready = false;
    loaded = false;

    const fs::path manifest_path = game_folder / "custom-roster.json";
    std::error_code ec;
    if (!fs::is_regular_file(manifest_path, ec)) return false;

    try {
        std::ifstream f(manifest_path);
        if (!f) return false;
        const auto doc = JStarsMods::Json::parse(f);
        if (doc.value("version", 0) != 1) return false;

        if (doc.contains("characters") && doc["characters"].is_array()) {
            for (const auto& item : doc["characters"]) {
                CustomCharacter c;
                c.id = item.value("id", "");
                c.name = item.value("name", c.id);
                c.name_u16 = Utf8ToU16(c.name);
                c.author = item.value("author", "");
                c.base_character_id = item.value("base_character_id", 0);
                c.ui_slot = item.value("ui_slot", static_cast<int>(characters.size()));
                if (item.contains("files") && item["files"].is_object()) {
                    for (auto it = item["files"].begin(); it != item["files"].end(); ++it) {
                        if (!it.value().is_string()) continue;
                        const fs::path hp = fs::u8path(it.value().get<std::string>());
                        if (fs::is_regular_file(hp, ec)) {
                            c.files[NormalizeRel(it.key())] = hp;
                        }
                    }
                }
                if (!c.name.empty() && !c.files.empty()) {
                    characters.push_back(std::move(c));
                }
            }
        }

        if (doc.contains("maps") && doc["maps"].is_array()) {
            for (const auto& item : doc["maps"]) {
                CustomMap m;
                m.id = item.value("id", "");
                m.name = item.value("name", m.id);
                m.name_u16 = Utf8ToU16(m.name);
                m.author = item.value("author", "");
                m.base_map_id = item.value("base_map_id", 0);
                m.ui_slot = item.value("ui_slot", static_cast<int>(maps.size()));
                if (item.contains("files") && item["files"].is_object()) {
                    for (auto it = item["files"].begin(); it != item["files"].end(); ++it) {
                        if (!it.value().is_string()) continue;
                        const fs::path hp = fs::u8path(it.value().get<std::string>());
                        if (fs::is_regular_file(hp, ec)) {
                            m.files[NormalizeRel(it.key())] = hp;
                        }
                    }
                }
                if (!m.name.empty() && !m.files.empty()) {
                    maps.push_back(std::move(m));
                }
            }
        }

        loaded = !characters.empty() || !maps.empty();
        ScanPackBuffers(game_folder);
        std::printf("JSTARS_CUSTOM_ROSTER loaded characters=%zu maps=%zu path=%s\n",
                    characters.size(), maps.size(), manifest_path.string().c_str());
        std::fflush(stdout);
        return loaded;
    } catch (const std::exception& ex) {
        std::fprintf(stderr, "JSTARS_CUSTOM_ROSTER error: %s\n", ex.what());
        return false;
    }
}

// ---------------------------------------------------------------------------
// Native UI helpers (texture registry lookup & widget texture assignment)
// ---------------------------------------------------------------------------

using UiGetFn          = void*(__attribute__((sysv_abi))*)(void*);
using FindWidgetFn     = void*(__attribute__((sysv_abi))*)(void*, int);
using FindTextureFn    = void*(__attribute__((sysv_abi))*)(void*, const char*);
using SetWidgetTexFn   = void(__attribute__((sysv_abi))*)(void*, void*);

inline void* PanelUi(void* panel) {
    if (!panel) return nullptr;
    const auto vtbl = *reinterpret_cast<uintptr_t*>(panel);
    return (*reinterpret_cast<UiGetFn*>(vtbl + 0xa8))(panel);
}

// 0x3376a0: resource set -> texture by name (hash lookup, returns nullptr when missing)
inline void* FindUiTexture(void* container, const char* name) {
    if (!base || !container || !name) return nullptr;
    return reinterpret_cast<FindTextureFn>(base + 0x3376a0)(container, name);
}

// Texture set over the resident progress_character_img_ALL pack (where the Mod Loader merges every Add-on UI
// texture, including Stage Select previews). Built once, the same way Character Select builds its portrait set
// (0x109d4c): loader = progress_manager(0x7f2b98)->loaders[8] (+0x90), SRD = slot 0 entry 0, SRDV = slot 1 entry 0.
inline void* resident_ui_set = nullptr;

inline void* ResidentUiSet() {
    if (resident_ui_set || !base) return resident_ui_set;
    void* mgr = *reinterpret_cast<void**>(base + 0x7f2b98);
    if (!mgr) return nullptr;
    void* loader = *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(mgr) + 0x90);
    if (!loader) return nullptr;
    using SlotDataFn = void*(__attribute__((sysv_abi))*)(void*, int, int);
    void* srd = reinterpret_cast<SlotDataFn>(base + 0x2940b0)(loader, 0, 0);
    void* srdv = reinterpret_cast<SlotDataFn>(base + 0x2940b0)(loader, 1, 0);
    if (!srd || !srdv || std::memcmp(srd, "$CFH", 4) != 0) return nullptr;
    using NewFn = void*(__attribute__((sysv_abi))*)(size_t);
    using CtorFn = void(__attribute__((sysv_abi))*)(void*);
    using AllocatorFn = void*(__attribute__((sysv_abi))*)();
    using BuildFn = void(__attribute__((sysv_abi))*)(void*, void*, void*, void*, void*);
    void* set = reinterpret_cast<NewFn>(base + 0x3e8fb0)(0x58);
    if (!set) return nullptr;
    reinterpret_cast<CtorFn>(base + 0x336560)(set);
    void* alloc = reinterpret_cast<AllocatorFn>(base + 0x336180)();
    reinterpret_cast<BuildFn>(base + 0x336730)(set, srd, nullptr, srdv, alloc);
    resident_ui_set = set;
    std::printf("JSTARS_CUSTOM_ROSTER resident_ui_set built %p\n", set);
    std::fflush(stdout);
    return resident_ui_set;
}

inline int CustomCharTextureId(int custom_idx) {
    if (custom_idx < 0 || static_cast<size_t>(custom_idx) >= characters.size()) return -1;
    return CustomCharTextureBase + characters[static_cast<size_t>(custom_idx)].ui_slot;
}

// Returns the merged portrait id for a custom character if its texture exists in this container, else -1.
inline int ResolveCustomPortraitId(void* container, int custom_idx) {
    const int tid = CustomCharTextureId(custom_idx);
    if (tid < 0 || !container) return -1;
    char name[64];
    std::snprintf(name, sizeof(name), "_rgb8_256_chara_ico_%03d.png", tid);
    const bool found = FindUiTexture(container, name) != nullptr;
    // Log once per (container, texture, result) change so a test run shows whether the merged portrait exists.
    static void* last_container = nullptr;
    static int last_tid = -1;
    static int last_found = -1;
    if (container != last_container || tid != last_tid || static_cast<int>(found) != last_found) {
        last_container = container;
        last_tid = tid;
        last_found = found;
        std::printf("JSTARS_CUSTOM_ROSTER portrait lookup '%s' container=%p found=%d\n", name, container, found ? 1 : 0);
        std::fflush(stdout);
    }
    return found ? tid : -1;
}

// ---------------------------------------------------------------------------
// Native Character Select Grid Integration (page 07/07 empty slots + 08/08+!)
// ---------------------------------------------------------------------------

inline void __attribute__((sysv_abi)) BuildCharacterGridHook(void* save_data) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (!base) {
        reinterpret_cast<Native>(build_grid_hook.Original())(save_data);
        return;
    }
    auto* grid_ptr_slot = reinterpret_cast<void**>(base + 0x7e3df8);
    auto* num_cols_slot = reinterpret_cast<int*>(base + 0x7e7d7c);
    void* const vanilla_buf = reinterpret_cast<void*>(base + 0x7e7d80);

    // Ensure original builder writes 0x1f4 (?) into vanilla_buf cleanly
    *grid_ptr_slot = vanilla_buf;
    reinterpret_cast<Native>(build_grid_hook.Original())(save_data);

    std::lock_guard lock(gate);
    // Preserve selected custom characters when returning from Stage Select / Battle!
    // Only clear a seat if the game emptied it (status == 2) or changed its char_id away from base_character_id.
    for (int s = 0; s < 6; ++s) {
        const int idx = seat_custom_char[s];
        if (idx < 0 || static_cast<size_t>(idx) >= characters.size()) {
            seat_custom_char[s] = -1;
            continue;
        }
        const uintptr_t seat_addr = base + 0x7e7c70 + static_cast<size_t>(s) * 0x2c;
        if (!JStarsTraining::Live::Writable(seat_addr, 12)) {
            seat_custom_char[s] = -1;
            continue;
        }
        int status = 0;
        int cur_id = -1;
        std::memcpy(&status, reinterpret_cast<const void*>(seat_addr + 4), sizeof(int));
        std::memcpy(&cur_id, reinterpret_cast<const void*>(seat_addr + 8), sizeof(int));
        if (status == 2 || cur_id != characters[static_cast<size_t>(idx)].base_character_id) {
            seat_custom_char[s] = -1;
        } else {
            std::printf("JSTARS_CUSTOM_ROSTER preserved seat=%d custom='%s' on return to Character Select\n",
                        s, characters[static_cast<size_t>(idx)].name.c_str());
            std::fflush(stdout);
        }
    }
    RebuildActiveOverridesLocked();

    if (characters.empty()) {
        grid_ready = false;
        return;
    }

    int orig_cols = *num_cols_slot;
    if (orig_cols < 0) orig_cols = 0;
    if (orig_cols > 16) orig_cols = 16;

    std::memset(grid_custom, 0xFF, sizeof(grid_custom));
    std::memset(grid_base, 0xFF, sizeof(grid_base));
    if (orig_cols > 0) {
        std::memcpy(grid_custom, vanilla_buf, static_cast<size_t>(orig_cols) * 4 * sizeof(int));
        std::memcpy(grid_base, vanilla_buf, static_cast<size_t>(orig_cols) * 4 * sizeof(int));
    }

    // Locate the first free slot immediately after '?' (0x1f4) on the last page (e.g. 07/07 rows 1..3)
    int ins_col = orig_cols;
    int ins_row = 0;
    bool found_random = false;
    for (int c = orig_cols - 1; c >= 0 && !found_random; --c) {
        for (int r = 3; r >= 0; --r) {
            if (grid_custom[c][r] == 0x1f4) {
                ins_col = c;
                ins_row = r + 1;
                if (ins_row >= 4) {
                    ins_col = c + 1;
                    ins_row = 0;
                }
                found_random = true;
                break;
            }
        }
    }

    int max_col_used = orig_cols - 1;
    for (size_t i = 0; i < characters.size(); ++i) {
        if (ins_col >= MaxGridCols) break;
        grid_custom[ins_col][ins_row] = CustomCharBaseId + static_cast<int>(i);
        grid_base[ins_col][ins_row]   = characters[i].base_character_id;
        if (ins_col > max_col_used) max_col_used = ins_col;
        ++ins_row;
        if (ins_row >= 4) {
            ins_row = 0;
            ++ins_col;
        }
    }

    int new_cols = max_col_used + 1;
    if (new_cols < orig_cols) new_cols = orig_cols;
    // Match vanilla 2-column-per-page alignment in 1P mode (when de310()+0x10 != 1)
    using GetGameModeFn = void*(__attribute__((sysv_abi))*)();
    void* gm = reinterpret_cast<GetGameModeFn>(base + 0xde310)();
    if (gm && JStarsMotionProbe::Field<int>(gm, 0x10) != 1 && (new_cols & 1)) {
        if (new_cols + 1 <= MaxGridCols) ++new_cols;
    }

    *grid_ptr_slot = grid_custom;
    *num_cols_slot = new_cols;
    grid_ready = true;
    std::printf("JSTARS_CUSTOM_ROSTER grid built orig_cols=%d new_cols=%d custom_chars=%zu\n",
                orig_cols, new_cols, characters.size());
    std::fflush(stdout);
}

inline void __attribute__((sysv_abi)) PortraitIconLoadHook(void* panel) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (base && grid_ready && panel) {
        // Tiles look up "_rgb8_256_chara_ico_%03d.png" by grid id in the portrait registry (panel+0x80).
        // Custom tiles use their merged portrait (_rgb8_256_chara_ico_1000+.png) when the Mod Loader added one,
        // otherwise they fall back to the base character's portrait.
        void* container = JStarsMotionProbe::Field<void*>(panel, 0x80);
        {
            std::lock_guard lock(gate);
            std::memcpy(grid_icon, grid_base, sizeof(grid_icon));
            for (int c = 0; c < MaxGridCols; ++c) {
                for (int r = 0; r < 4; ++r) {
                    const int v = grid_custom[c][r];
                    if (v < CustomCharBaseId) continue;
                    const int tid = ResolveCustomPortraitId(container, v - CustomCharBaseId);
                    if (tid >= 0) grid_icon[c][r] = tid;
                }
            }
        }
        auto* grid_ptr_slot = reinterpret_cast<void**>(base + 0x7e3df8);
        void* prev = *grid_ptr_slot;
        *grid_ptr_slot = grid_icon;
        reinterpret_cast<Native>(portrait_icon_hook.Original())(panel);
        *grid_ptr_slot = prev;
        return;
    }
    reinterpret_cast<Native>(portrait_icon_hook.Original())(panel);
}

// 0x110ca0: per-seat selected-fighter portraits on Character Select (6 seats, two id arrays in the scene,
// portrait registry at scene+0x430). Confirmed custom seats hold the base id, hovered custom tiles hold 1000+idx;
// temporarily swap both to the merged portrait id so Goku Black shows Goku Black instead of Goku/blank.
inline void __attribute__((sysv_abi)) SeatPortraitHook(void* scene) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (!base || !scene || characters.empty()) {
        reinterpret_cast<Native>(seat_portrait_hook.Original())(scene);
        return;
    }
    void* container = JStarsMotionProbe::Field<void*>(scene, 0x430);
    struct Saved { int* field; int value; };
    std::array<Saved, 12> saved{};
    size_t n = 0;
    {
        std::lock_guard lock(gate);
        for (int s = 0; s < 6; ++s) {
            for (const uintptr_t off : {uintptr_t{0x60}, uintptr_t{0x2c0}}) {
                auto* field = reinterpret_cast<int*>(reinterpret_cast<uintptr_t>(scene) + off + static_cast<uintptr_t>(s) * 0x2c);
                const int v = *field;
                int idx = -1;
                if (v >= CustomCharBaseId) {
                    idx = v - CustomCharBaseId;
                } else if (seat_custom_char[s] >= 0 && static_cast<size_t>(seat_custom_char[s]) < characters.size() &&
                           characters[static_cast<size_t>(seat_custom_char[s])].base_character_id == v) {
                    idx = seat_custom_char[s];
                }
                if (idx < 0) continue;
                const int tid = ResolveCustomPortraitId(container, idx);
                if (tid < 0 || tid == v) continue;
                saved[n++] = {field, v};
                *field = tid;
            }
        }
    }
    reinterpret_cast<Native>(seat_portrait_hook.Original())(scene);
    for (size_t i = 0; i < n; ++i) *saved[i].field = saved[i].value;
}

inline void __attribute__((sysv_abi)) SeriesLogoLoadHook(void* panel) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (base && grid_ready) {
        auto* grid_ptr_slot = reinterpret_cast<void**>(base + 0x7e3df8);
        void* prev = *grid_ptr_slot;
        *grid_ptr_slot = grid_base;
        reinterpret_cast<Native>(series_logo_hook.Original())(panel);
        *grid_ptr_slot = prev;
        return;
    }
    reinterpret_cast<Native>(series_logo_hook.Original())(panel);
}

inline const char16_t* __attribute__((sysv_abi)) GetCharacterNameHook(void* table, int char_id) {
    using Native = const char16_t*(__attribute__((sysv_abi))*)(void*, int);
    if (char_id >= CustomCharBaseId) {
        std::lock_guard lock(gate);
        const size_t idx = static_cast<size_t>(char_id - CustomCharBaseId);
        if (idx < characters.size()) {
            return characters[idx].name_u16.c_str();
        }
    }
    return reinterpret_cast<Native>(chara_name_hook.Original())(table, char_id);
}

inline int __attribute__((sysv_abi)) ConfirmGridSlotHook(void* scene, int seat, int slot_in_page, int flag) {
    using Native = int(__attribute__((sysv_abi))*)(void*, int, int, int);
    const int ok = reinterpret_cast<Native>(confirm_slot_hook.Original())(scene, seat, slot_in_page, flag);
    if (!ok || !base) return ok;

    std::lock_guard lock(gate);
    bool changed = false;
    for (int s = 0; s < 6; ++s) {
        const uintptr_t char_addr = base + 0x7e7c70 + static_cast<size_t>(s) * 0x2c + 8;
        if (!JStarsTraining::Live::Writable(char_addr, sizeof(int))) continue;
        int id = 0;
        std::memcpy(&id, reinterpret_cast<const void*>(char_addr), sizeof(int));
        if (id >= CustomCharBaseId) {
            const size_t idx = static_cast<size_t>(id - CustomCharBaseId);
            if (idx < characters.size()) {
                seat_custom_char[s] = static_cast<int>(idx);
                const int base_id = characters[idx].base_character_id;
                std::memcpy(reinterpret_cast<void*>(char_addr), &base_id, sizeof(int));
                std::printf("JSTARS_CUSTOM_ROSTER grid_confirm seat=%d custom='%s' -> base_id=%d\n",
                            s, characters[idx].name.c_str(), base_id);
                std::fflush(stdout);
                changed = true;
            }
        } else if (s == seat && seat_custom_char[s] != -1) {
            seat_custom_char[s] = -1;
            std::printf("JSTARS_CUSTOM_ROSTER grid_confirm seat=%d vanilla id=%d\n", s, id);
            std::fflush(stdout);
            changed = true;
        }
    }
    if (changed) {
        RebuildActiveOverridesLocked();
    }
    return ok;
}

// ---------------------------------------------------------------------------
// Per-Seat Independent Battle Character Loading (0x97a40, 0x287730, 0xbae20)
// Allows Vanilla Goku vs. Cyber Blue Goku vs. other custom Gokus in the SAME match!
// ---------------------------------------------------------------------------

inline void __attribute__((sysv_abi)) LoadSeatHook(void* mgr, int seat, const uint64_t* key_ptr) {
    using Native = void(__attribute__((sysv_abi))*)(void*, int, const uint64_t*);
    if (!loaded || !key_ptr || seat < 0 || seat >= 6) {
        reinterpret_cast<Native>(load_seat_hook.Original())(mgr, seat, key_ptr);
        return;
    }

    int custom_idx = -1;
    const int16_t requested_char_id = static_cast<int16_t>(*key_ptr & 0xFFFFu);
    {
        std::lock_guard lock(gate);
        const int candidate = seat_custom_char[seat];
        if (candidate >= 0 && static_cast<size_t>(candidate) < characters.size() &&
            characters[static_cast<size_t>(candidate)].base_character_id == requested_char_id) {
            custom_idx = candidate;
        }
    }

    if (custom_idx >= 0) {
        // Put unique non-zero tag (custom_idx + 1) in bits 16..31 of key so CharacterModelLoader (0x28cdb0)
        // and BattleCharacterLoader (0x28ac00) allocate a completely separate slot & VRAM buffer from vanilla,
        // while still formatting filenames using only low 16 bits (movsx word)!
        const uint64_t tagged_key = (*key_ptr & 0xFFFFFFFF0000FFFFull) |
                                    (static_cast<uint64_t>(static_cast<uint16_t>(custom_idx + 1)) << 16);
        std::printf("JSTARS_CUSTOM_ROSTER load_seat seat=%d custom='%s' base_id=%d tag=%d\n",
                    seat, characters[static_cast<size_t>(custom_idx)].name.c_str(),
                    static_cast<int>(requested_char_id), custom_idx + 1);
        std::fflush(stdout);
        const int prev_tl = tl_loading_custom_char;
        tl_loading_custom_char = custom_idx;
        reinterpret_cast<Native>(load_seat_hook.Original())(mgr, seat, &tagged_key);
        tl_loading_custom_char = prev_tl;
        return;
    }

    reinterpret_cast<Native>(load_seat_hook.Original())(mgr, seat, key_ptr);
}

inline void __attribute__((sysv_abi)) SetFilePathHook(void* file_obj, const char* path) {
    using Native = void(__attribute__((sysv_abi))*)(void*, const char*);
    if (tl_loading_custom_char >= 0 && path && path[0]) {
        std::string redirected;
        {
            std::lock_guard lock(gate);
            const size_t idx = static_cast<size_t>(tl_loading_custom_char);
            if (idx < characters.size()) {
                const std::string norm = NormalizeRel(path);
                if (characters[idx].files.find(norm) != characters[idx].files.end()) {
                    redirected = "custom_char/" + std::to_string(idx) + "/" + norm;
                }
            }
        }
        if (!redirected.empty()) {
            std::printf("JSTARS_CUSTOM_ROSTER seat_file '%s' -> '%s'\n", path, redirected.c_str());
            std::fflush(stdout);
            reinterpret_cast<Native>(set_file_path_hook.Original())(file_obj, redirected.c_str());
            return;
        }
    }
    reinterpret_cast<Native>(set_file_path_hook.Original())(file_obj, path);
}

inline void __attribute__((sysv_abi)) BattleHudNamesHook(void* hud, void* param) {
    using Native = void(__attribute__((sysv_abi))*)(void*, void*);
    reinterpret_cast<Native>(battle_hud_names_hook.Original())(hud, param);
    if (!loaded || !base || !hud) return;

    using GetBattleCfgFn = void*(__attribute__((sysv_abi))*)();
    using SetTextFn = void(__attribute__((sysv_abi))*)(void*, const char16_t*);
    void* battle_cfg = reinterpret_cast<GetBattleCfgFn>(base + 0x17220)();
    if (!battle_cfg) return;

    std::lock_guard lock(gate);
    for (int s = 0; s < 6; ++s) {
        const int idx = seat_custom_char[s];
        if (idx < 0 || static_cast<size_t>(idx) >= characters.size()) continue;
        const uint16_t cid = JStarsMotionProbe::Field<uint16_t>(battle_cfg, 0x60 + static_cast<size_t>(s) * 0x94);
        if (static_cast<int>(cid) == characters[static_cast<size_t>(idx)].base_character_id) {
            void* widget = reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(hud) + 0x50 + static_cast<size_t>(s) * 0x90);
            reinterpret_cast<SetTextFn>(base + 0x205790)(widget, characters[static_cast<size_t>(idx)].name_u16.c_str());
        }
    }
}

// ---------------------------------------------------------------------------
// Native Stage Select Carousel Integration (< Yoshiwara Paradise > -> < Crimson Namek >!)
// ---------------------------------------------------------------------------

inline std::vector<int> BuildExtendedStageListLocked(int vanilla_count) {
    static constexpr int kVanillaStages[13] = {11, 5, 10, 6, 3, 4, 0, 1, 7, 9, 8, 2, 12};
    const int n = (vanilla_count >= 1 && vanilla_count <= 13) ? vanilla_count : 13;
    std::vector<int> list;
    list.reserve(static_cast<size_t>(n) + maps.size());
    for (int i = 0; i < n; ++i) list.push_back(kVanillaStages[i]);
    for (size_t i = 0; i < maps.size(); ++i) list.push_back(CustomMapBaseId + static_cast<int>(i));
    return list;
}

inline const char16_t* ResolveStageNameU16Locked(int stage_id) {
    if (stage_id >= CustomMapBaseId) {
        const size_t idx = static_cast<size_t>(stage_id - CustomMapBaseId);
        if (idx < maps.size()) return maps[idx].name_u16.c_str();
    }
    using GetTableFn = void*(__attribute__((sysv_abi))*)();
    using GetStageStrFn = const char16_t*(__attribute__((sysv_abi))*)(void*, int);
    void* tbl = reinterpret_cast<GetTableFn>(base + 0x204200)();
    return reinterpret_cast<GetStageStrFn>(base + 0x204320)(tbl, stage_id);
}

inline void ApplyStageTextWidgetsLocked(void* panel, int cur_id, int prev_id) {
    using GetUiFn = void*(__attribute__((sysv_abi))*)(void*);
    using GetTextBoxFn = void*(__attribute__((sysv_abi))*)(void*, int);
    using SetTextFn = void(__attribute__((sysv_abi))*)(void*, const char16_t*);
    void* ui = (*reinterpret_cast<GetUiFn*>(*reinterpret_cast<uintptr_t*>(panel) + 0xa8))(panel);
    if (!ui) return;
    void* tb1 = reinterpret_cast<GetTextBoxFn>(base + 0x1fa950)(ui, 1);
    void* tb0 = reinterpret_cast<GetTextBoxFn>(base + 0x1fa950)(ui, 0);
    if (tb1) reinterpret_cast<SetTextFn>(base + 0x205790)(tb1, ResolveStageNameU16Locked(cur_id));
    if (tb0) reinterpret_cast<SetTextFn>(base + 0x205790)(tb0, ResolveStageNameU16Locked(prev_id));
}

inline void __attribute__((sysv_abi)) StageSelectDispatchHook(void* panel, int* msg) {
    using Native = void(__attribute__((sysv_abi))*)(void*, int*);
    if (!loaded || !panel || !msg || maps.empty()) {
        reinterpret_cast<Native>(stage_dispatch_hook.Original())(panel, msg);
        return;
    }

    const int cmd = msg[0];
    auto* cur_field  = reinterpret_cast<int*>(reinterpret_cast<uintptr_t>(panel) + 0x60);
    auto* prev_field = reinterpret_cast<int*>(reinterpret_cast<uintptr_t>(panel) + 0x68);
    const int vanilla_count = JStarsMotionProbe::Field<int>(panel, 0x5c);

    if (cmd == 6 || cmd == 7) { // 6 = Left, 7 = Right
        int old_id = *cur_field;
        int new_id = old_id;
        {
            std::lock_guard lock(gate);
            auto list = BuildExtendedStageListLocked(vanilla_count);
            int pos = 0;
            for (size_t i = 0; i < list.size(); ++i) {
                if (list[i] == old_id) { pos = static_cast<int>(i); break; }
            }
            const int total = static_cast<int>(list.size());
            const int next_pos = (cmd == 7) ? ((pos + 1) % total) : ((pos - 1 + total) % total);
            new_id = list[static_cast<size_t>(next_pos)];
            selected_map_index = (new_id >= CustomMapBaseId) ? (new_id - CustomMapBaseId) : -1;
            active_map_index = selected_map_index;
            RebuildActiveOverridesLocked();
            if (selected_map_index >= 0) {
                std::printf("JSTARS_CUSTOM_ROSTER stage_carousel custom='%s' (base=%d)\n",
                            maps[static_cast<size_t>(selected_map_index)].name.c_str(),
                            maps[static_cast<size_t>(selected_map_index)].base_map_id);
                std::fflush(stdout);
            }
        }
        // Let native handler trigger the exact Left/Right arrow flash & slide animation safely
        if (old_id >= CustomMapBaseId) *cur_field = 0;
        reinterpret_cast<Native>(stage_dispatch_hook.Original())(panel, msg);
        *prev_field = old_id;
        *cur_field = new_id;
        return;
    }

    if (cmd == 9) { // Get selected stage
        reinterpret_cast<Native>(stage_dispatch_hook.Original())(panel, msg);
        std::lock_guard lock(gate);
        if (msg[1] >= CustomMapBaseId) {
            const size_t idx = static_cast<size_t>(msg[1] - CustomMapBaseId);
            if (idx < maps.size()) {
                selected_map_index = static_cast<int>(idx);
                active_map_index = selected_map_index;
                RebuildActiveOverridesLocked();
                msg[1] = maps[idx].base_map_id;
                return;
            }
        }
        // Vanilla stage selected -> clear custom map override
        selected_map_index = -1;
        active_map_index = -1;
        RebuildActiveOverridesLocked();
        return;
    }

    reinterpret_cast<Native>(stage_dispatch_hook.Original())(panel, msg);
}

// After the native thumbnail routine drew the base map's preview, swap in the add-on's own merged textures
// (512_256_map_ico_1NN.png / _rgb8_512_256_map_ico_tx_1NN.png) from the Stage Select pack when present.
inline void ApplyCustomStageThumb(void* panel, int map_idx) {
    int tex_id = -1;
    {
        std::lock_guard lock(gate);
        if (map_idx < 0 || static_cast<size_t>(map_idx) >= maps.size()) return;
        tex_id = CustomMapTextureBase + maps[static_cast<size_t>(map_idx)].ui_slot;
    }
    void* ui = PanelUi(panel);
    if (!ui) return;
    void* pack = *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(ui) + 0x18);
    void* layout = *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(ui) + 0x8);
    if (!pack || !layout) return;
    const struct { uintptr_t widget_id_rva; const char* fmt; } parts[] = {
        {0x7ed730, "512_256_map_ico_%03d.png"},
        {0x7ed734, "_rgb8_512_256_map_ico_tx_%03d.png"},
    };
    for (const auto& part : parts) {
        const int widget_id = *reinterpret_cast<const int*>(base + part.widget_id_rva);
        void* widget = reinterpret_cast<FindWidgetFn>(base + 0x1fc070)(layout, widget_id);
        if (!widget) continue;
        char name[64];
        std::snprintf(name, sizeof(name), part.fmt, tex_id);
        void* tex = FindUiTexture(pack, name);
        if (!tex) tex = FindUiTexture(ResidentUiSet(), name);
        if (tex) reinterpret_cast<SetWidgetTexFn>(base + 0x200880)(widget, tex);
        static int logged_found[2] = {-1, -1};
        const int part_idx = (&part == &parts[0]) ? 0 : 1;
        if (logged_found[part_idx] != (tex ? 1 : 0)) {
            logged_found[part_idx] = tex ? 1 : 0;
            std::printf("JSTARS_CUSTOM_ROSTER stage_thumb '%s' found=%d\n", name, tex ? 1 : 0);
            std::fflush(stdout);
        }
    }
}

inline void __attribute__((sysv_abi)) StageSelectThumbHook(void* panel) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (loaded && panel) {
        auto* cur_field = reinterpret_cast<int*>(reinterpret_cast<uintptr_t>(panel) + 0x60);
        const int cur_id = *cur_field;
        if (cur_id >= CustomMapBaseId) {
            int base_id = 0;
            {
                std::lock_guard lock(gate);
                const size_t idx = static_cast<size_t>(cur_id - CustomMapBaseId);
                if (idx < maps.size()) base_id = maps[idx].base_map_id;
            }
            *cur_field = base_id;
            reinterpret_cast<Native>(stage_thumb_hook.Original())(panel);
            *cur_field = cur_id;
            ApplyCustomStageThumb(panel, cur_id - CustomMapBaseId);
            return;
        }
    }
    reinterpret_cast<Native>(stage_thumb_hook.Original())(panel);
}

inline void __attribute__((sysv_abi)) StageLabelStaticHook(void* panel) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (loaded && panel) {
        auto* cur_field = reinterpret_cast<int*>(reinterpret_cast<uintptr_t>(panel) + 0x60);
        const int cur_id = *cur_field;
        if (cur_id >= CustomMapBaseId) {
            int base_id = 0;
            {
                std::lock_guard lock(gate);
                const size_t idx = static_cast<size_t>(cur_id - CustomMapBaseId);
                if (idx < maps.size()) base_id = maps[idx].base_map_id;
            }
            *cur_field = base_id;
            reinterpret_cast<Native>(stage_label_static_hook.Original())(panel);
            *cur_field = cur_id;
            std::lock_guard lock(gate);
            ApplyStageTextWidgetsLocked(panel, cur_id, cur_id);
            return;
        }
    }
    reinterpret_cast<Native>(stage_label_static_hook.Original())(panel);
}

inline void __attribute__((sysv_abi)) StageLabelSlideHook(void* panel) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (loaded && panel) {
        const int cur_id  = JStarsMotionProbe::Field<int>(panel, 0x60);
        const int prev_id = JStarsMotionProbe::Field<int>(panel, 0x68);
        if (cur_id >= CustomMapBaseId || prev_id >= CustomMapBaseId) {
            std::lock_guard lock(gate);
            ApplyStageTextWidgetsLocked(panel, cur_id, prev_id);
            return;
        }
    }
    reinterpret_cast<Native>(stage_label_slide_hook.Original())(panel);
}

// ---------------------------------------------------------------------------
// Supporting Observers & Dynamic CriFsBinder Redirection
// ---------------------------------------------------------------------------

inline bool IsCharacterSelectOpen() {
    const int64_t t = last_css_tick_ms.load(std::memory_order_relaxed);
    return t > 0 && (NowMs() - t) < 300;
}

inline bool IsStageSelectOpen() {
    const int64_t t = last_stage_tick_ms.load(std::memory_order_relaxed);
    const int st = stage_panel_state.load(std::memory_order_relaxed);
    return t > 0 && (NowMs() - t) < 400 && (st >= 1 && st <= 3);
}

inline void ObservePad(int player, uint32_t buttons) {
    if (!loaded || player < 0 || player > 1) return;
    prev_pad[player] = buttons;
}

inline void ObserveStagePreview(void* panel) {
    if (!loaded || !panel) return;
    const int st = JStarsMotionProbe::Field<int>(panel, 0x48);
    const int mp = JStarsMotionProbe::Field<int>(panel, 0x4c);
    stage_panel_state.store(st, std::memory_order_relaxed);
    stage_preview_map.store(mp, std::memory_order_relaxed);
    if (st >= 1 && st <= 3) {
        last_stage_tick_ms.store(NowMs(), std::memory_order_relaxed);
    }
}

inline void BeforeConfirmStage(void* menu) {
    if (!loaded || !menu) return;
    std::lock_guard lock(gate);
    const int row = JStarsMotionProbe::Field<int>(menu, 0x88);
    const auto* navigation = JStarsMotionProbe::Field<const unsigned char*>(menu, 0x80);
    const int item = row >= 0 && row < 100 && navigation ? navigation[row * 5 + 4] : -1;
    if (item != 0 && item != 3) return;
    if (active_map_index >= 0 && static_cast<size_t>(active_map_index) < maps.size()) {
        const int base_id = maps[static_cast<size_t>(active_map_index)].base_map_id;
        auto* map_field = reinterpret_cast<int*>(reinterpret_cast<uintptr_t>(menu) + 0xa8);
        *map_field = base_id;
        std::printf("JSTARS_CUSTOM_ROSTER confirm_stage custom='%s' -> base_map=%d\n",
                    maps[static_cast<size_t>(active_map_index)].name.c_str(), base_id);
        std::fflush(stdout);
    }
    RebuildActiveOverridesLocked();
}

inline void BeforeMapLoad(const void* request) {
    if (!loaded) return;
    std::lock_guard lock(gate);
    RebuildActiveOverridesLocked();
    if (active_map_index >= 0 && static_cast<size_t>(active_map_index) < maps.size()) {
        std::printf("JSTARS_CUSTOM_ROSTER map_load active_custom_map='%s' overrides=%zu\n",
                    maps[static_cast<size_t>(active_map_index)].name.c_str(), active_overrides.size());
        std::fflush(stdout);
    }
}

inline void Draw(void*, float) {
    // Selection is now 100% native inside the Character Select grid (page 07/07+)
    // and the Stage Select < Stage Name > carousel — no extra overlay text needed!
}

inline void __attribute__((sysv_abi)) CharaSelectUpdate(void* scene) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    if (scene && JStarsMotionProbe::Field<int>(scene, 0x70) == 3) {
        last_css_tick_ms.store(NowMs(), std::memory_order_relaxed);
    }
    reinterpret_cast<Native>(css_hook.Original())(scene);
    // Keep seat_custom_char synced if the player cancels/clears a seat (status == 2) or switches it to another fighter
    if (base && !characters.empty()) {
        std::lock_guard lock(gate);
        for (int s = 0; s < 6; ++s) {
            const int idx = seat_custom_char[s];
            if (idx < 0 || static_cast<size_t>(idx) >= characters.size()) continue;
            const uintptr_t seat_addr = base + 0x7e7c70 + static_cast<size_t>(s) * 0x2c;
            if (!JStarsTraining::Live::Writable(seat_addr, 12)) continue;
            int status = 0;
            int cur_id = -1;
            std::memcpy(&status, reinterpret_cast<const void*>(seat_addr + 4), sizeof(int));
            std::memcpy(&cur_id, reinterpret_cast<const void*>(seat_addr + 8), sizeof(int));
            if (status == 2 || (cur_id >= 0 && cur_id < CustomCharBaseId &&
                                cur_id != characters[static_cast<size_t>(idx)].base_character_id)) {
                seat_custom_char[s] = -1;
            }
        }
    }
}

inline void __attribute__((sysv_abi)) FallbackConfirmStage(void* menu) {
    using Native = void(__attribute__((sysv_abi))*)(void*);
    BeforeConfirmStage(menu);
    reinterpret_cast<Native>(fallback_confirm_hook.Original())(menu);
}

inline void __attribute__((sysv_abi)) FallbackRender(void* context, void* batch, float depth) {
    using Native = void(__attribute__((sysv_abi))*)(void*, void*, float);
    reinterpret_cast<Native>(fallback_render_hook.Original())(context, batch, depth);
    Draw(context, depth);
}

inline bool IsCpkLookupPath(const char* path) {
    if (!path || !path[0]) return false;
    // Loose files bound/queried after CPK fallback carry "/app0/", "/hostapp/", or "data/PS4/".
    // Only mask CPK-relative queries so bound loose files return their real size!
    std::string low;
    low.reserve(32);
    for (size_t i = 0; path[i] && i < 32; ++i) {
        char c = path[i];
        if (c == '\\') c = '/';
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        low.push_back(c);
    }
    if (low.starts_with("/app0/") || low.starts_with("app0/") ||
        low.starts_with("/hostapp/") || low.starts_with("hostapp/") ||
        low.starts_with("/data/ps4/") || low.starts_with("data/ps4/")) {
        return false;
    }
    return true;
}

// Intercepts criFsBinder_FindInternal (0x487810)
inline int __attribute__((sysv_abi)) BinderFindInternal(
    void* binder, const char* path, int mode, void* info, void* out_extra, int* out_found) {
    using Native = int(__attribute__((sysv_abi))*)(void*, const char*, int, void*, void*, int*);
    if (binder && IsCpkLookupPath(path) && HasActiveOverride(path)) {
        if (out_found) *out_found = 0;
        std::printf("JSTARS_CUSTOM_ROSTER mask_cpk_find path='%s'\n", path);
        std::fflush(stdout);
        return 0;
    }
    return reinterpret_cast<Native>(binder_find_hook.Original())(binder, path, mode, info, out_extra, out_found);
}

// Intercepts criFsBinder_GetFileSize (0x487e50)
inline int __attribute__((sysv_abi)) BinderGetFileSize(
    void* binder, const char* path, int64_t* out_size) {
    using Native = int(__attribute__((sysv_abi))*)(void*, const char*, int64_t*);
    if (binder && IsCpkLookupPath(path) && HasActiveOverride(path)) {
        if (out_size) *out_size = -1;
        std::printf("JSTARS_CUSTOM_ROSTER mask_cpk_size path='%s'\n", path);
        std::fflush(stdout);
        return 0;
    }
    return reinterpret_cast<Native>(binder_size_hook.Original())(binder, path, out_size);
}

inline void Prepare(uintptr_t address, size_t size, bool destroyed_stages_active, bool training_active) {
    base = address;
    JStarsStageTrace::base = address;

    const auto add = [&](auto& hook, size_t rva, const char* prefix, uintptr_t callback) {
        if (hook.Size()) return;
        auto patch = hook.Prepare(base, size, rva, JStarsMods::Hex(prefix), callback);
        patch.owner = "custom-roster";
        JStarsMods::plan.patches.push_back(std::move(patch));
    };

    // Always expand Geometry (_i.pak IORAM), VRAM (_v.pak), Main (_m.pak), Battle slot blocks, and SpDynamicPacket memory limits!
    // Works for ALL high-poly replacement mods AND Add-on Characters/Maps without modifying eboot.bin on disk.
    add(subheap_init_hook, 0x2a7fc0, "554889e553504189c989d14889fb",
        reinterpret_cast<uintptr_t>(&SubHeapInitHook));
    add(dynamic_packet_init_hook, 0x4386d0, "554889e54157415641554154534883ec384989f6",
        reinterpret_cast<uintptr_t>(&DynamicPacketInitHook));
    add(alloc_slot_block_hook, 0x293e70, "554889e541574156415541545350448945d4",
        reinterpret_cast<uintptr_t>(&AllocSlotBlockHook));

    if (!loaded) return;

    // Dynamic CriFsBinder redirects + Character Select observer
    add(binder_find_hook, 0x487810, "554889e54157415641554154534881eca8020000",
        reinterpret_cast<uintptr_t>(&BinderFindInternal));
    add(binder_size_hook, 0x487e50, "554889e5415741564154534881e4e0ffffff",
        reinterpret_cast<uintptr_t>(&BinderGetFileSize));
    add(css_hook, 0x106310, "554889e54157415653504989fe418b4670",
        reinterpret_cast<uintptr_t>(&CharaSelectUpdate));

    // Native Character Select grid slots (page 07/07 empty slots & 08/08+) + white name bubble
    if (!characters.empty()) {
        add(build_grid_hook, 0xfc620, "554889e5415741564154534989fc",
            reinterpret_cast<uintptr_t>(&BuildCharacterGridHook));
        add(confirm_slot_hook, 0xfd620, "554889e54157415641554154534883ec38",
            reinterpret_cast<uintptr_t>(&ConfirmGridSlotHook));
        add(portrait_icon_hook, 0x109a20, "554889e54157415641554154534881ec98000000",
            reinterpret_cast<uintptr_t>(&PortraitIconLoadHook));
        add(series_logo_hook, 0x109bc0, "554889e54157415641554154534881ec88000000",
            reinterpret_cast<uintptr_t>(&SeriesLogoLoadHook));
        add(seat_portrait_hook, 0x110ca0, "554889e54157415641554154534881eca8000000",
            reinterpret_cast<uintptr_t>(&SeatPortraitHook));
        add(chara_name_hook, 0x2042d0, "554889e541565389f34989fe41837e0800",
            reinterpret_cast<uintptr_t>(&GetCharacterNameHook));
        add(load_seat_hook, 0x97a40, "554889e541574156415541545350",
            reinterpret_cast<uintptr_t>(&LoadSeatHook));
        add(set_file_path_hook, 0x287730, "554889e54157415653504989f64889fb",
            reinterpret_cast<uintptr_t>(&SetFilePathHook));
        add(battle_hud_names_hook, 0xbae20, "554889e54157415641554154534883ec18",
            reinterpret_cast<uintptr_t>(&BattleHudNamesHook));
    }

    // Native Stage Select < Stage Name > carousel integration
    if (!maps.empty()) {
        add(stage_dispatch_hook, 0x195e10, "554889e54156534989f64889fb418b4608",
            reinterpret_cast<uintptr_t>(&StageSelectDispatchHook));
        add(stage_thumb_hook, 0x195900, "554889e54157415641554154534881ec88000000",
            reinterpret_cast<uintptr_t>(&StageSelectThumbHook));
        add(stage_label_static_hook, 0x195050, "554889e54157415653504889fb488b03",
            reinterpret_cast<uintptr_t>(&StageLabelStaticHook));
        add(stage_label_slide_hook, 0x195230, "554889e54157415653504889fb488b03",
            reinterpret_cast<uintptr_t>(&StageLabelSlideHook));
    }

    // StagePreview + MapLoad + ConfirmStage observers
    if (destroyed_stages_active) {
        JStarsDestroyedStage::custom_roster_before_confirm = &BeforeConfirmStage;
        JStarsDestroyedStage::custom_roster_preview = &ObserveStagePreview;
        JStarsDestroyedStage::custom_roster_map_load = &BeforeMapLoad;
        JStarsDestroyedStage::custom_roster_draw = &Draw;
    } else {
        JStarsStageTrace::observe_stage_preview = &ObserveStagePreview;
        JStarsStageTrace::observe_map_load = &BeforeMapLoad;
        add(JStarsStageTrace::stage_preview, 0x1dc330, "554889e54157415641554154534881ec88000000",
            reinterpret_cast<uintptr_t>(&JStarsStageTrace::StagePreview));
        add(JStarsStageTrace::map_load, 0x295110, "554889e54157415641554154534881ec281c0000",
            reinterpret_cast<uintptr_t>(&JStarsStageTrace::MapLoad));
        add(fallback_confirm_hook, 0x190a00, "554889e5415741564154534989fe",
            reinterpret_cast<uintptr_t>(&FallbackConfirmStage));
        if (training_active && JStarsTraining::Live::render_hook.Size()) {
            JStarsTraining::Live::observe_ui_draw = &Draw;
        } else {
            add(fallback_render_hook, 0x1fbbc0, "554889e54157415641554154534883ec48",
                reinterpret_cast<uintptr_t>(&FallbackRender));
        }
    }
}

} // namespace JStarsCustomRoster
