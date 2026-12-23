// Stub for the proprietary Discord Game SDK, which has no macOS arm64 build we can ship.
// Discord rich presence is non-critical: every call reports failure so the game carries on.
#include <stddef.h>

enum { DISCORD_RESULT_NOT_RUNNING = 4 };

int DiscordCreate(int version, void *params, void **result) {
    (void)version; (void)params;
    if (result) *result = NULL;
    return DISCORD_RESULT_NOT_RUNNING;
}
