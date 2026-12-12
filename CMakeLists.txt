cmake_minimum_required(VERSION 3.20)
project(BotHider VERSION 0.7.2 LANGUAGES CXX)

set(CMAKE_EXPORT_COMPILE_COMMANDS ON)
add_subdirectory(src/core/cs2_sdk)

cs2_sdk_add_plugin(${PROJECT_NAME}
    SOURCES
        src/plugin.cpp
        src/core/config.cpp
        src/core/interfaces.cpp
        src/core/gamedata.cpp
        src/features/avatar/avatar_override.cpp
        src/features/botinfo/bot_info.cpp
        src/features/clantag/clan_tag.cpp
        src/features/ping/ping_display.cpp
        src/features/identity/fake_client_manager.cpp
        src/features/identity/client_hooks.cpp
        src/features/identity/command_hooks.cpp
        src/features/identity/identity_hooks.cpp
        src/features/identity/identity_runtime.cpp
        src/features/identity/identity_state.cpp
        src/bridge/exports.cpp
        src/core/entity/entity_access.cpp
        src/core/offsets.cpp
    INCLUDE_DIRS
        src/features/avatar
        src/features/botinfo
        src/features/clantag
        src/features/identity
        src/bridge
        src/core/entity
        src/features/ping
    RESOURCES
        bot_info.json
        gamedata.json
        config.json
)
