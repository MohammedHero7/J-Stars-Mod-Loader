// SPDX-License-Identifier: GPL-2.0-or-later
#pragma once
#include "custom_roster.hpp"
#include "core/file_sys/backends/host_fs.h"
#include <fstream>

namespace Core::FileSys {

class CustomRosterFsBackend final : public IBackend {
public:
    bool Exists(std::string_view rel_path) override {
        return JStarsCustomRoster::ResolveDynamicHostPath(rel_path).has_value();
    }

    bool IsDirectory(std::string_view) override {
        return false;
    }

    bool Stat(std::string_view rel_path, FileStat& out) override {
        const auto host = JStarsCustomRoster::ResolveDynamicHostPath(rel_path);
        if (!host) return false;
        HostFile file(*host, Common::FS::FileAccessMode::Read, true);
        if (!file.IsOpen()) return false;
        file.Stat(out);
        return true;
    }

    std::unique_ptr<IFile> Open(std::string_view rel_path,
                                Common::FS::FileAccessMode mode) override {
        if (mode != Common::FS::FileAccessMode::Read) return nullptr;
        const auto host = JStarsCustomRoster::ResolveDynamicHostPath(rel_path);
        if (!host) return nullptr;
        auto file = std::make_unique<HostFile>(*host, Common::FS::FileAccessMode::Read, true);
        if (file->IsOpen()) {
            std::printf("JSTARS_CUSTOM_ROSTER backend_open '%.*s' -> '%s'\n",
                        static_cast<int>(rel_path.size()), rel_path.data(), host->string().c_str());
            std::fflush(stdout);
            return std::move(file);
        }
        return nullptr;
    }

    std::unique_ptr<IDirectory> OpenDir(std::string_view) override {
        return nullptr;
    }

    bool IsReadOnly() const override {
        return true;
    }

    std::optional<std::filesystem::path> RootHostPath() const override {
        return std::nullopt;
    }

    std::filesystem::path RootPath() const override {
        return {};
    }

    std::optional<std::vector<u8>> ReadFile(std::string_view rel_path) const override {
        const auto host = JStarsCustomRoster::ResolveDynamicHostPath(rel_path);
        if (!host) return std::nullopt;
        std::ifstream f(*host, std::ios::binary | std::ios::ate);
        if (!f) return std::nullopt;
        const auto sz = f.tellg();
        if (sz < 0) return std::nullopt;
        std::vector<u8> buf(static_cast<size_t>(sz));
        f.seekg(0);
        f.read(reinterpret_cast<char*>(buf.data()), sz);
        return f ? std::optional<std::vector<u8>>(std::move(buf)) : std::nullopt;
    }
};

} // namespace Core::FileSys
