#include "core/log.h"
#include "avatar_override.h"

#include "ISmmPlugin.h"
#include "fake_client_manager.h"
#include "plugin.h" // NOLINT(misc-include-cleaner)

#include <array>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <vector>

#include <networkstringtabledefs.h>
#include <tier0/convar.h>

namespace cs2bh::avatar {

namespace {

struct AvatarRuntimeState
{
    uint32_t sequence = 0xFFFFFFFFU;
    uint64_t steamId = 0;
    uint64_t appliedSteamId = 0;
    bool failureLogged = false;
    std::chrono::steady_clock::time_point retryAt{};
};

INetworkStringTableContainer* g_networkStringTables = nullptr;
std::array<AvatarRuntimeState, bridge::kMaxSlots> g_avatarStates{};
INetworkStringTable* g_lastAvatarTable = nullptr;

// Formats a SteamID64 key for ServerAvatarOverrides
void FormatAvatarSteamId(uint64_t steamId, char* buffer, size_t length)
{
    std::snprintf(buffer, length, "%llu", static_cast<unsigned long long>(steamId));
}

// Clears one SteamID entry from ServerAvatarOverrides
bool ClearAvatarOverride(INetworkStringTable* table, uint64_t steamId, char* error, size_t errorLength)
{
    char key[32];
    FormatAvatarSteamId(steamId, key, sizeof(key));
    int index = table->FindStringIndex(key);
    if (index < 0) return true;
    if (index == 0)
    {
        std::snprintf(error, errorLength, "avatar key uses reserved index 0");
        return false;
    }

    SetStringUserDataRequest_t empty{};
    if (!table->SetStringUserData(index, &empty, true))
    {
        std::snprintf(error, errorLength, "avatar clear failed: sid=%s", key);
        return false;
    }
    return true;
}

// Writes one validated PNG to ServerAvatarOverrides
bool SetAvatarOverride(
    INetworkStringTable* table, uint64_t steamId, const std::vector<unsigned char>& bytes, int& index, char* error, size_t errorLength)
{
    if (table->GetNumStrings() == 0)
    {
        SetStringUserDataRequest_t empty{};
        int sentinel = table->AddString(true, "__bothider_no_avatar__", &empty);
        if (sentinel != 0)
        {
            std::snprintf(error, errorLength, "string-table index 0 reservation failed");
            return false;
        }
    }

    const StringUserData_t* fallback = table->GetStringUserData(0);
    if (fallback && fallback->m_cbDataSize != 0)
    {
        std::snprintf(error, errorLength, "string-table index 0 contains avatar data");
        return false;
    }

    char key[32];
    FormatAvatarSteamId(steamId, key, sizeof(key));
    SetStringUserDataRequest_t userData{};
    userData.m_pRawData = const_cast<unsigned char*>(bytes.data());
    userData.m_cbDataSize = static_cast<unsigned int>(bytes.size());

    index = table->FindStringIndex(key);
    if (index == 0)
    {
        std::snprintf(error, errorLength, "refusing to use reserved string-table index 0");
        return false;
    }
    if (index < 0)
    {
        index = table->AddString(true, key, &userData);
        if (index <= 0)
        {
            std::snprintf(error, errorLength, "string-table allocation failed");
            return false;
        }
        return true;
    }
    if (!table->SetStringUserData(index, &userData, true))
    {
        std::snprintf(error, errorLength, "string-table update failed");
        return false;
    }
    return true;
}

// Enables reliable server avatar data before writing overrides
bool EnsureReliableAvatarData(char* error, size_t errorLength)
{
    ConVarRefAbstract reliableAvatarData("sv_reliableavatardata");
    if (!reliableAvatarData.IsValidRef() || !reliableAvatarData.IsConVarDataAvailable())
    {
        std::snprintf(error, errorLength, "sv_reliableavatardata unavailable");
        return false;
    }
    if (!reliableAvatarData.GetBool())
    {
        reliableAvatarData.SetBool(true);
        if (!reliableAvatarData.GetBool())
        {
            std::snprintf(error, errorLength, "sv_reliableavatardata enable failed");
            return false;
        }
    }
    return true;
}

} // namespace

// Sets the network string-table interface used for avatar overrides
void SetStringTableContainer(INetworkStringTableContainer* container) { g_networkStringTables = container; }

// Resets all per-slot avatar bookkeeping and published states
void ResetRuntime()
{
    g_avatarStates.fill(AvatarRuntimeState{});
    g_lastAvatarTable = nullptr;
    Manager().ResetAvatarStates();
}

// Apply pending avatars on the game thread.
void ProcessOverrides()
{
    if (!g_networkStringTables) return;
    INetworkStringTable* table = g_networkStringTables->FindTable("ServerAvatarOverrides");
    if (!table) return;

    if (table != g_lastAvatarTable)
    {
        ResetRuntime();
        g_lastAvatarTable = table;
    }

    auto& manager = Manager();
    const auto pending = manager.TakePendingAvatars();
    if (!pending.bits) return;
    const auto now = std::chrono::steady_clock::now();
    for (int slot : pending)
    {
        const auto& request = manager.GetAvatarRequest(slot);
        const auto& owner = manager.Slot(slot);
        const bool current = owner.managed && request.length && request.incarnation == owner.incarnation;
        const uint64_t steamId = current ? owner.steamId : 0;
        auto& state = g_avatarStates[slot];
        if (state.sequence != request.sequence || state.steamId != steamId)
        {
            state.sequence = request.sequence;
            state.steamId = steamId;
            state.failureLogged = false;
            state.retryAt = {};
        }
        if (now < state.retryAt)
        {
            manager.QueueAvatar(slot);
            continue;
        }

        manager.PublishAvatarState(slot, false, 0);
        char avatarError[128]{};
        const auto retry = [&] {
            manager.QueueAvatar(slot);
            state.retryAt = now + std::chrono::seconds(1);
            if (!state.failureLogged)
            {
                BH_LOG_WARN("avatar pending slot=%d sid=%llu: %s", slot, static_cast<unsigned long long>(steamId), avatarError);
                state.failureLogged = true;
            }
        };

        if (state.appliedSteamId != 0 && state.appliedSteamId != steamId)
        {
            if (!ClearAvatarOverride(table, state.appliedSteamId, avatarError, sizeof(avatarError)))
            {
                retry();
                continue;
            }
            state.appliedSteamId = 0;
        }
        if (steamId == 0) continue;
        if (!EnsureReliableAvatarData(avatarError, sizeof(avatarError)))
        {
            retry();
            continue;
        }

        int index = -1;
        if (!SetAvatarOverride(table, steamId, request.data, index, avatarError, sizeof(avatarError)))
        {
            retry();
            continue;
        }

        // Transfer cleanup ownership when a SteamID is reused.
        for (auto& previous : g_avatarStates)
            if (previous.appliedSteamId == steamId) previous.appliedSteamId = 0;
        state.appliedSteamId = steamId;
        manager.PublishAvatarState(slot, true, steamId);
        BH_LOG_DEBUG("avatar applied slot=%d sid=%llu bytes=%u index=%d", slot, steamId, request.length, index);
    }
}

} // namespace cs2bh::avatar
