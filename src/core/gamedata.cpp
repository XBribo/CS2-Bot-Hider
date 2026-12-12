#include "core/gamedata.h"
#include <cs2_sdk/gameconfig.h>
#include "core/log.h"
#include "entity_access.h"
#include "identity_hooks.h"
#include "offsets.h"

namespace cs2bh::gamedata {
bool Prepare(char* error, size_t maxlen)
{
    const auto gamedata = cs2_sdk::gameconfig::LoadServerGamedata(error, maxlen);
    if (!gamedata || !offsets::LoadFromGamedata(gamedata->data, error, maxlen)) return false;
    if (offsets::g_vtableSlotClientSetName < 0)
    {
        BH_LOG_WARN("name writes disabled: SetName vtable slot missing");
    }

    entity_access::ResolveUtilRemoveAndEntSys(gamedata->data, gamedata->serverCode);
    identity_hooks::PrepareAll(gamedata->data, gamedata->serverCode);
    return true;
}
} // namespace cs2bh::gamedata
