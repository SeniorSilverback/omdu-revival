/*
 * x3daudio1_7.dll for Orcs Must Die! Unchained: makes the game able to host a match itself
 * ("listen server"), which is what makes it apply the loadout from DefaultCharacterData.ini.
 *
 * A C port of trumank's omdu-hook (https://github.com/trumank/omdu-hook, MIT licence,
 * Copyright (c) 2024 Truman Kilen). The game loads x3daudio1_7.dll from its own folder; this one
 * exports the two X3DAudio functions as no-ops (as the original hook does) and, once loaded:
 *   - makes the "is this a valid player GUID" check always pass, and
 *   - replaces the stubbed-out UWorld::Listen with the listen-server setup it is missing.
 * Addresses are for the final Steam build (depot manifest 4932913164832566208); the hook
 * checks the code at each address first and does nothing if the game is a different build.
 *
 * Log: Binaries\Win64\omdu_hook.txt
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <ctype.h>
#include <mmsystem.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <stdarg.h>
#include <wchar.h>
#include <math.h>

/* ---- addresses (offsets from the exe's base) */
#define RVA_IS_PLAYER_GUID_VALID  0xf216c0
#define RVA_UWORLD_LISTEN         0x7f6540
#define RVA_LISTEN_STUB_CALL      0x1a3900   /* what the original stub calls with the URL */
#define RVA_GENGINE               0x26761e0
#define RVA_USE_SEEKFREE_MAP      0x2539738
#define RVA_ADD_ITEM              0x677860
#define RVA_NET_OBJECT_NOTIFIES   0x2559850
#define RVA_GET_WORLD_INFO        0x7f8cf0
/* End-of-match stats: WorldInfo.flushNetworkLog() is called once when the match ends (RGameState
   PostMatch). Its native body only forwards three fixed arguments to another function; we replace
   it, print the player counters with the engine's own GETALL command into the log, then make the
   same call. */
#define RVA_FLUSH_NETWORK_LOG     0x6aa190
#define RVA_FLUSH_TARGET          0x291120
#define RVA_FLUSH_ARG1            0x26693c0
#define RVA_FLUSH_ARG3_PTR        0x267d058
#define RVA_STATIC_EXEC           0xf1bb0    /* UObject::StaticExec(const TCHAR *Cmd, FOutputDevice &Ar) */
#define RVA_GLOG_PTR              0x243f018  /* FOutputDevice *GLog */
#define RVA_LOGF                  0xc3140    /* FOutputDevice::Logf(const TCHAR *Fmt, ...) */

/* ---- object layout offsets */
#define OFF_WORLD_NETWORK_NOTIFY   0x60
#define OFF_WORLD_NET_DRIVER       0x120
#define OFF_WORLDINFO_NET_MODE     0x638
#define OFF_ENGINE_CLIENT          0x6e0
#define VT_ENGINE_SPAWN_SERVER     0x310
#define VT_ENGINE_CONSTRUCT_DRIVER 0x318
#define VT_DRIVER_INIT_LISTEN      0x298
#define OFF_DRIVER_OBJECT_NOTIFY   0x68
#define OFF_DRIVER_MASTER_MAP      0x90
#define VT_MAP_ADD_NET_PACKAGES    0x290

typedef struct { void *data; int32_t num, max; } TArray;

static uintptr_t g_base;
static char g_log[MAX_PATH];

static int g_log_port;   /* match servers share one log file: each line says which port wrote it */
static void logf_(const char *fmt, ...)
{
    FILE *f = fopen(g_log, "a");
    if (!f) return;
    SYSTEMTIME t; GetLocalTime(&t);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d.%03d  ", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds);
    if (g_log_port) fprintf(f, "[%d] ", g_log_port);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f);
    fclose(f);
}

/* The game links X3DAudio, which works out how loud each 3D sound is in each speaker. The original
 * hook left both functions empty, which leaves positioned sounds (voices, the announcer) at zero
 * volume. They are passed on to Windows' own x3daudio1_7.dll (DirectX June 2010, installed with the
 * game) when it is there; without it they stay empty, as before. */
typedef void (WINAPI *x3d_init_t)(UINT32 speakers, float speed_of_sound, void *instance);
typedef void (WINAPI *x3d_calc_t)(const void *instance, const void *listener, const void *emitter, UINT32 flags, void *dsp);
static x3d_init_t g_x3d_init;
static x3d_calc_t g_x3d_calc;
static volatile LONG g_x3d_tried;

static void x3d_load(void)
{
    if (InterlockedExchange(&g_x3d_tried, 1)) return;
    wchar_t path[MAX_PATH];
    UINT n = GetSystemDirectoryW(path, MAX_PATH);
    if (!n || n > MAX_PATH - 20) return;
    wcscat(path, L"\\x3daudio1_7.dll");
    HMODULE m = LoadLibraryW(path);
    if (!m) { logf_("3D audio: %ls not found (DirectX June 2010 not installed?); voices may be silent", path); return; }
    g_x3d_calc = (x3d_calc_t)GetProcAddress(m, "X3DAudioCalculate");
    g_x3d_init = (x3d_init_t)GetProcAddress(m, "X3DAudioInitialize");
    logf_("3D audio: using %ls (%s)", path, g_x3d_calc && g_x3d_init ? "ok" : "missing functions");
    if (!g_x3d_calc || !g_x3d_init) g_x3d_calc = NULL, g_x3d_init = NULL;
}

__declspec(dllexport) void WINAPI X3DAudioInitialize(UINT32 speakers, float speed_of_sound, void *instance)
{
    x3d_load();
    if (g_x3d_init) g_x3d_init(speakers, speed_of_sound, instance);
}

__declspec(dllexport) void WINAPI X3DAudioCalculate(const void *instance, const void *listener, const void *emitter, UINT32 flags, void *dsp)
{
    if (g_x3d_calc) g_x3d_calc(instance, listener, emitter, flags, dsp);
}

#define AT(type, ptr, off) (*(type *)((uint8_t *)(ptr) + (off)))
#define VFUNC(obj, off)    AT(void *, AT(void *, obj, 0), off)

typedef void *(*FnConstructNetDriver)(void *engine);
typedef void (*FnSpawnServerActors)(void *engine);
typedef uint8_t (*FnInitListen)(void *driver, void *notify, void *url, TArray *error);
typedef uint8_t (*FnAddNetPackages)(void *map);
typedef void (*FnAddItem)(TArray *array, void *const *item);
typedef uint8_t *(*FnGetWorldInfo)(void *world, uint8_t checkStreaming);
typedef void (*FnStubCall)(void *url);

static uint8_t hooked_listen(void *world, void *url, void *error)
{
    (void)error;
    logf_("UWorld::Listen called");
    void *engine = *(void **)(g_base + RVA_GENGINE);
    void *driver = ((FnConstructNetDriver)VFUNC(engine, VT_ENGINE_CONSTRUCT_DRIVER))(engine);
    if (driver)
    {
        AT(void *, world, OFF_WORLD_NET_DRIVER) = driver;
        void *notify = (uint8_t *)world + OFF_WORLD_NETWORK_NOTIFY;
        TArray err = { 0 };
        uint8_t ok = ((FnInitListen)VFUNC(driver, VT_DRIVER_INIT_LISTEN))(driver, notify, url, &err);
        logf_("  net driver %p, listen %s", driver, ok ? "ok" : "FAILED");

        if (*(uint32_t *)(g_base + RVA_USE_SEEKFREE_MAP) == 0)
        {
            void *map = AT(void *, driver, OFF_DRIVER_MASTER_MAP);
            ((FnAddNetPackages)VFUNC(map, VT_MAP_ADD_NET_PACKAGES))(map);
        }
        void *objNotify = (uint8_t *)driver + OFF_DRIVER_OBJECT_NOTIFY;
        ((FnAddItem)(g_base + RVA_ADD_ITEM))((TArray *)(g_base + RVA_NET_OBJECT_NOTIFIES), &objNotify);

        ((FnSpawnServerActors)VFUNC(engine, VT_ENGINE_SPAWN_SERVER))(engine);

        uint8_t *info = ((FnGetWorldInfo)(g_base + RVA_GET_WORLD_INFO))(world, 0);
        uint8_t mode = AT(void *, engine, OFF_ENGINE_CLIENT) ? 2 : 1;   /* 2 = ListenServer, 1 = DedicatedServer */
        info[OFF_WORLDINFO_NET_MODE] = mode;
        logf_("  net mode set to %s", mode == 2 ? "ListenServer" : "DedicatedServer");
    }
    else logf_("  could not create a net driver");

    ((FnStubCall)(g_base + RVA_LISTEN_STUB_CALL))(url);   /* what the original stub did */
    return 1;
}

static int write_code(uintptr_t at, const void *code, size_t len)
{
    DWORD old;
    if (!VirtualProtect((void *)at, len, PAGE_EXECUTE_READWRITE, &old)) return 0;
    memcpy((void *)at, code, len);
    VirtualProtect((void *)at, len, old, &old);
    FlushInstructionCache(GetCurrentProcess(), (void *)at, len);
    return 1;
}

/* ---- end-of-match stats */

typedef int (*static_exec_t)(const wchar_t *cmd, void *ar);
typedef void (*logf_t)(void *ar, const wchar_t *fmt, ...);
typedef void (*flush_target_t)(void *a, int b, void *c);

/* RPlayerReplicationInfo counters (the same ones the official stats report copied) and the wave. */
static const wchar_t *g_stats[] = {
    L"RPlayerReplicationInfo PlayerName", L"RPlayerReplicationInfo Kills", L"RPlayerReplicationInfo Deaths",
    L"RPlayerReplicationInfo Assists", L"RPlayerReplicationInfo MinionKills", L"RPlayerReplicationInfo NumSmallMinionKills",
    L"RPlayerReplicationInfo NumLargeMinionKills", L"RPlayerReplicationInfo NumBossKills", L"RPlayerReplicationInfo TrapKills",
    L"RPlayerReplicationInfo TrapsBuilt", L"RPlayerReplicationInfo TrapsSold", L"RPlayerReplicationInfo TotalCoin",
    L"RPlayerReplicationInfo ComboCoinEarned", L"RPlayerReplicationInfo CombosEarned", L"RPlayerReplicationInfo BestCombo",
    L"RPlayerReplicationInfo PrimaryAbilityUseCount", L"RPlayerReplicationInfo SecondaryAbilityUseCount",
    L"RPlayerReplicationInfo TertiaryAbilityUseCount", L"RPlayerReplicationInfo WeaponSecondaryUseCount", L"RPlayerReplicationInfo PlayerDamageDealt",
    L"RPlayerReplicationInfo MobDamageDealt", L"RPlayerReplicationInfo TrapDamageDealt", L"RPlayerReplicationInfo HealingDone",
    L"RPlayerReplicationInfo DamageTaken", L"RPlayerReplicationInfo DamageMitigated", L"RPlayerReplicationInfo BattleLevel",
    L"RPlayerReplicationInfo PickupCoinEarned", L"RPlayerReplicationInfo TrapCoinSpent", L"RGameReplicationInfo WaveCount",
    /* the game's own score (RGameState.UpdatePVEScore, final values set just before this runs) */
    L"RGameReplicationInfo baseKillScore", L"RGameReplicationInfo comboScore", L"RGameReplicationInfo DeathScoreMultiplier",
    L"RGameReplicationInfo TimeScoreMultiplier", L"RGameReplicationInfo RiftPointScoreMultiplier",
    L"RGameReplicationInfo WaveScoreMultiplier", L"RGameReplicationInfo TotalDynamicScore", L"RGameReplicationInfo ParTimeForStar",
    L"RGameReplicationInfo GameEndingWave", L"RGameReplicationInfo WeeklyChallenge",
    /* consumables used: low byte of the pawn's state words 25 and 26 (the two consumable slots) */
    L"RPawnPlayer UseableState", L"RPawnPlayer PlayerReplicationInfo", L"RPlayerReplicationInfo AccountSUID",
    /* who each player entry belongs to (Sabotage games hold many besides the players) */
    L"RPlayerReplicationInfo Owner", L"RPlayerReplicationInfo PlayerIndex",
    /* hero passives at the end (the peaks are written separately) */
    L"RPlayerReplicationInfo PassiveStacks", L"RPlayerReplicationInfo AncestorSoulCount", L"RPlayerReplicationInfo PassiveStackInfos",
};

/* What the game's own FLUSHLOG does: GLog->FlushThreadedLogs(), GLog->Flush() (vtable +0x38 and
   +0x10, from the FLUSHLOG handler at 0x1400d5055). The log is otherwise written in 4 KB chunks. */
static void glog_flush(void)
{
    void *glog = *(void **)(g_base + RVA_GLOG_PTR);
    if (!glog) return;
    void **vt = *(void ***)glog;
    ((void (*)(void *))vt[0x38 / 8])(glog);
    ((void (*)(void *))vt[0x10 / 8])(glog);
}

static volatile LONG g_stats_written;   /* set once the end-of-match stats are in the log */
static void kills_write(void *glog);    /* the kill tally (below), written with the stats */
static void peaks_write(void *glog);    /* highest passive stacks and souls (below) */
static void tasks_write(void *glog);    /* the game's achievement counters (below) */

static void hooked_flush_network_log(void *world_info)
{
    (void)world_info;
    void *glog = *(void **)(g_base + RVA_GLOG_PTR);
    static_exec_t exec = (static_exec_t)(g_base + RVA_STATIC_EXEC);
    logf_t logf = (logf_t)(g_base + RVA_LOGF);
    if (glog)
    {
        logf(glog, L"OMDU-STATS-BEGIN");
        for (size_t i = 0; i < sizeof g_stats / sizeof g_stats[0]; i++)
        {
            wchar_t cmd[128] = L"GETALL ";
            wcsncat(cmd, g_stats[i], 100);
            exec(cmd, glog);
        }
        kills_write(glog);
        peaks_write(glog);
        tasks_write(glog);
        logf(glog, L"OMDU-STATS-END");
        glog_flush();   /* on disk now, so the launcher can report the result before the game closes */
        InterlockedExchange(&g_stats_written, 1);
        logf_("end of match: player stats written to the game log");
    }
    /* what the original function does */
    ((flush_target_t)(g_base + RVA_FLUSH_TARGET))((void *)(g_base + RVA_FLUSH_ARG1), 1,
        *(char **)(g_base + RVA_FLUSH_ARG3_PTR) + 0x128);
}

/* ---- Unchained meter: keep the HUD's threshold in step with the game.
 * When Unchained ends, the game raises the player's threshold (x2.25) and calls
 * RPawnPlayer.UpdateSpazJuiceThreshold(new), but the HUD meter only re-reads the threshold when
 * Unchained starts (online, replication refreshed it). Offline the bar then shows "full" against the
 * old, lower threshold. We wrap the native: exec -> pawn vtable slot +0x11a0 (float), and after the
 * original runs we SET the HUD meter's cached threshold to the new value. */
#define RVA_EXEC_UPDATE_SPAZ_THRESHOLD 0x10822c0
#define VT_UPDATE_SPAZ_THRESHOLD       (0x11a0 / 8)
typedef void (*exec_fn_t)(void *self, void *stack, void *result);
typedef void (*set_thresh_t)(void *self, float value);
static uint8_t *g_spaz_tramp;                       /* first 14 bytes of the exec + jmp back */
static struct { void **vt; set_thresh_t orig; } g_spaz_vts[16];
static int g_spaz_nvts;

static void spaz_set_threshold(void *self, float value)
{
    void **vt = *(void ***)self;
    set_thresh_t orig = 0;
    for (int i = 0; i < g_spaz_nvts; i++) if (g_spaz_vts[i].vt == vt) orig = g_spaz_vts[i].orig;
    if (orig) orig(self, value);
    void *glog = *(void **)(g_base + RVA_GLOG_PTR);
    if (glog && value > 0)
    {
        wchar_t cmd[128];
        _snwprintf(cmd, 127, L"SET RGFxHUD_UnchainedMeter mCachedSpazJuiceThreshold %f", (double)value); cmd[127] = 0;
        ((static_exec_t)(g_base + RVA_STATIC_EXEC))(cmd, glog);
    }
}

static void hooked_exec_update_spaz(void *self, void *stack, void *result)
{
    void **vt = *(void ***)self;
    int known = 0;
    for (int i = 0; i < g_spaz_nvts; i++) if (g_spaz_vts[i].vt == vt) known = 1;
    if (!known && g_spaz_nvts < 16)
    {
        set_thresh_t orig = (set_thresh_t)vt[VT_UPDATE_SPAZ_THRESHOLD];
        void *mine = (void *)&spaz_set_threshold;
        if (orig != (set_thresh_t)mine && write_code((uintptr_t)&vt[VT_UPDATE_SPAZ_THRESHOLD], &mine, sizeof mine))
        {
            g_spaz_vts[g_spaz_nvts].vt = vt; g_spaz_vts[g_spaz_nvts].orig = orig; g_spaz_nvts++;
            logf_("unchained meter fix: hooked pawn vtable %p", (void *)vt);
        }
    }
    ((exec_fn_t)g_spaz_tramp)(self, stack, result);
}

static void install_spaz_fix(void)
{
    static const uint8_t head[14] = { 0x48, 0x89, 0x5C, 0x24, 0x10, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0x42, 0x24 };
    uint8_t *fn = (uint8_t *)(g_base + RVA_EXEC_UPDATE_SPAZ_THRESHOLD);
    if (memcmp(fn, head, sizeof head)) { logf_("unchained meter fix: unexpected code, not installed"); return; }
    g_spaz_tramp = VirtualAlloc(NULL, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!g_spaz_tramp) { logf_("unchained meter fix: no memory"); return; }
    memcpy(g_spaz_tramp, head, sizeof head);                       /* the 14 bytes we overwrite */
    uint8_t back[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t ret = (uint64_t)(uintptr_t)(fn + sizeof head);
    memcpy(back + 6, &ret, 8);
    memcpy(g_spaz_tramp + sizeof head, back, sizeof back);
    uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t t = (uint64_t)(uintptr_t)&hooked_exec_update_spaz;
    memcpy(j + 6, &t, 8);
    logf_("unchained meter fix %s", write_code((uintptr_t)fn, j, sizeof j) ? "installed" : "FAILED");
}

/* ---- Consumables used: the hero's state words count uses per slot (consumables are slots 25
 * and 26), but each respawn makes a new hero whose counters start at zero. So when a hero dies we
 * write its state to the game log (between OMDU-DEATH-BEGIN/END) before it is gone; the launcher
 * adds up every hero of the match. NativePlayDying runs once per death, on the dying hero. */
#define RVA_EXEC_NATIVE_PLAY_DYING 0x1081f40
static uint8_t *g_dying_tramp;

static void hooked_native_play_dying(void *self, void *stack, void *result)
{
    void *glog = *(void **)(g_base + RVA_GLOG_PTR);
    if (glog)
    {
        logf_t logf = (logf_t)(g_base + RVA_LOGF);
        logf(glog, L"OMDU-DEATH-BEGIN");
        ((static_exec_t)(g_base + RVA_STATIC_EXEC))(L"GETALL RPawnPlayer UseableState", glog);
        ((static_exec_t)(g_base + RVA_STATIC_EXEC))(L"GETALL RPawnPlayer PlayerReplicationInfo", glog);
        logf(glog, L"OMDU-DEATH-END");
    }
    ((exec_fn_t)g_dying_tramp)(self, stack, result);
}

static void install_dying_hook(void)
{
    static const uint8_t head[14] = { 0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0xFF, 0x42, 0x24, 0x48, 0x8B, 0x42, 0x24 };
    uint8_t *fn = (uint8_t *)(g_base + RVA_EXEC_NATIVE_PLAY_DYING);
    if (memcmp(fn, head, sizeof head)) { logf_("death hook: unexpected code, not installed"); return; }
    g_dying_tramp = VirtualAlloc(NULL, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!g_dying_tramp) { logf_("death hook: no memory"); return; }
    memcpy(g_dying_tramp, head, sizeof head);
    uint8_t back[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t ret = (uint64_t)(uintptr_t)(fn + sizeof head);
    memcpy(back + 6, &ret, 8);
    memcpy(g_dying_tramp + sizeof head, back, sizeof back);
    uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t t = (uint64_t)(uintptr_t)&hooked_native_play_dying;
    memcpy(j + 6, &t, 8);
    logf_("death hook %s", write_code((uintptr_t)fn, j, sizeof j) ? "installed" : "FAILED");
}

/* ---- Final wave on the score bar.
 * RGameReplicationInfo.SetGameEndingWave(n) stores the value and, only in standalone games, calls
 * ReplicatedEvent('GameEndingWave') so the HUD's score bar re-reads it. Our matches run as a
 * listen server; online that event arrived on the clients through replication. Without it the
 * host's bar keeps the default 30 it read at startup (Endless showed "x/30" instead of just the
 * wave number). We wrap the setter: exec -> GRI vtable slot +0x928, and send the event after it. */
#define RVA_EXEC_SET_GAME_ENDING_WAVE 0x1041d00
#define VT_SET_GAME_ENDING_WAVE       (0x928 / 8)
#define OFF_ACTOR_WORLDINFO           0x140
#define RVA_FNAME_CTOR                0xe31c0   /* FName(FName *out, const TCHAR *name, find, split) */
#define VT_REPLICATED_EVENT           (0x2a0 / 8)
typedef void *(*fname_ctor_t)(void *out, const wchar_t *name, int find, int split);
typedef void (*replicated_event_t)(void *self, uint64_t name, void *unused);
typedef void (*set_ending_t)(void *self, int value);
static uint8_t *g_ending_tramp;
static struct { void **vt; set_ending_t orig; } g_ending_vts[8];
static int g_ending_nvts;

/* ---- Chaos Trials.
 * The official servers put the chosen Chaos modifiers into the match through an RServerManager
 * object that this build of the game never creates, so we do it ourselves. For a Chaos match the
 * OMDU server writes the modifiers to omdu_chaos.txt next to SpitfireGame.exe (one archetype path
 * per line, e.g. KeystoneModifiers.OneRiftPoint.OneRiftPoint); the tier and lives come through the
 * game's DefaultOfflineKeystone* settings. When the match sets its final wave (inside
 * SetOnslaughtInfo, where the online flow also set the modifiers) we:
 *  1. load KeystoneModifiers_SF, the package with the modifiers (UObject::LoadPackage);
 *  2. call URKeystoneManager::SetKeystoneModifiers with the list, which turns on Chaos mode,
 *     applies game-start modifiers and registers the rest for their events;
 *  3. replay the host hero's "pawn spawned" event, which fired during map load before the
 *     modifiers existed (fix found by DK's OMDUWorld, GPLv3);
 *  4. let trap price changes run on the host (also from DK's OMDUWorld);
 *  5. fill GRI.KeystoneModifiers[16], the Tab screen's "Conditions", and tell the HUD. */
#define RVA_LOAD_PACKAGE          0xf7be0    /* UObject::LoadPackage(outer, name, flags) */
#define RVA_STATIC_FIND_OBJECT    0xe75b0    /* UObject::StaticFindObject(class, outer, name, exact) */
#define RVA_SET_KEYSTONE_MODS     0xe0bcf0   /* URKeystoneManager::SetKeystoneModifiers(TArray<FString>&) */
#define RVA_PROCESS_TRIGGER       0xe05750   /* URKeystoneManager::ProcessTriggerEvent(type, actor, data) */
#define RVA_SINGLETON_FIRE_EVENT  0xee6400   /* ARSingletonManager::FireEvent(id, actor, data) */
#define RVA_PAWN_PLAYER_VTABLE    0x1f99160  /* ARPawnPlayer's vtable: every hero has it */
#define OFF_KEYSTONE_PROTO_MODS   0xa4       /* URKeystoneManager::ProtoModifiers (TArray) */
#define KAT_PAWN_SPAWNED          1
/* The game's broadcast events (ESN_*, in the order the exe lists them; ESN_PawnSpawned = 1 above). */
#define ESN_PICKUP_PICKED_UP      45
#define ESN_TOTEM_SPAWNED         27
#define ESN_MOB_DISABLED          38
#define ESN_MOB_DAMAGED           35
#define ESN_MOB_TAKE_DAMAGE       36
#define ESN_UNCHAINED_START       52
#define ESN_UNCHAINED_END         53
#define ESN_USEABLE_FIRED         60
#define ESN_RIFT_POINT_SAVED      66
#define ESN_PORTAL_SPAWNED        30
#define ESN_PORTAL_DESTROYED      31
#define ESN_STEALTH_CHANGED       49
#define ESN_PASSIVE_STACKS        58
#define ESN_GUARDIAN_PLACED       61
#define ESN_TRAP_FORCE_TRIGGERED  63
#define MAX_CHAOS_MODS            16
typedef void *(*load_package_t)(void *outer, const wchar_t *name, uint32_t flags);
typedef void *(*find_object_t)(void *cls, void *outer, const wchar_t *name, uint32_t exact);
typedef struct { const wchar_t *data; int32_t num, max; } fstring_t;
typedef struct { fstring_t *data; int32_t num, max; } fstring_array_t;
typedef void (*set_mods_t)(void *mgr, fstring_array_t *list);
typedef void (*process_trigger_t)(void *mgr, int32_t type, void *actor, void *data);
typedef void (*fire_event_t)(void *self, uint8_t id, void *actor, void *data);

static char g_chaos_file[MAX_PATH];
static int g_chaos_done, g_chaos_ready;
static void *g_early_hero, *g_early_hero_data;
static uint8_t *g_fire_tramp;

static int is_hero(void *actor) { return *(uintptr_t *)actor == g_base + RVA_PAWN_PLAYER_VTABLE; }

/* Remember the first hero spawn that happens before the modifiers are set; always pass it on. */
static void on_pickup(void *pickup, void *data);
static void on_game_event(uint8_t id, void *actor, void *data);
static void on_mob_hit(uint8_t id, void *actor, void *data);
static void hooked_fire_event(void *self, uint8_t id, void *actor, void *data)
{
    if (id == ESN_PICKUP_PICKED_UP && actor) on_pickup(actor, data);
    else if (actor && (id == ESN_MOB_DAMAGED || id == ESN_MOB_TAKE_DAMAGE)) on_mob_hit(id, actor, data);
    else if (actor && (id == ESN_USEABLE_FIRED || id == ESN_TOTEM_SPAWNED || id == ESN_MOB_DISABLED || id == ESN_UNCHAINED_START
                       || id == ESN_UNCHAINED_END || id == ESN_RIFT_POINT_SAVED || id == ESN_PORTAL_SPAWNED || id == ESN_PORTAL_DESTROYED
                       || id == ESN_STEALTH_CHANGED || id == ESN_PASSIVE_STACKS || id == ESN_GUARDIAN_PLACED
                       || id == ESN_TRAP_FORCE_TRIGGERED)) on_game_event(id, actor, data);
    else if (id == ESN_RIFT_POINT_SAVED && data) on_game_event(id, data, data);   /* (may come with no actor: never counted) */
    if (id == KAT_PAWN_SPAWNED && actor && !g_chaos_ready && !g_early_hero && is_hero(actor))
    {
        g_early_hero = actor;
        g_early_hero_data = data;
    }
    ((fire_event_t)g_fire_tramp)(self, id, actor, data);
}

static void install_chaos_spawn_hook(void)
{
    static const uint8_t head[15] = { 0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x74,0x24,0x10,0x57,0x48,0x83,0xec,0x20 };
    uint8_t *fn = (uint8_t *)(g_base + RVA_SINGLETON_FIRE_EVENT);
    if (memcmp(fn, head, sizeof head)) { logf_("chaos: unexpected code at FireEvent, hero catch-up not installed"); return; }
    g_fire_tramp = VirtualAlloc(NULL, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!g_fire_tramp) return;
    memcpy(g_fire_tramp, head, sizeof head);
    uint8_t back[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t ret = (uint64_t)(uintptr_t)(fn + sizeof head);
    memcpy(back + 6, &ret, 8);
    memcpy(g_fire_tramp + sizeof head, back, sizeof back);
    uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t t = (uint64_t)(uintptr_t)&hooked_fire_event;
    memcpy(j + 6, &t, 8);
    if (!write_code((uintptr_t)fn, j, sizeof j)) logf_("chaos: hero catch-up FAILED to install");
}

/* ARPlayerController::ClientAdd/RemoveResourceCostModifier only apply when NetMode == NM_Client (3);
 * on the host (listen server, 2) the change was recorded but never applied. */
static void allow_cost_modifiers_on_host(void)
{
    static const uintptr_t sites[2] = { 0xfb3ea2, 0xfb6e91 };
    static const uint8_t stock[3] = { 0x83, 0xf8, 0x03 }, host[3] = { 0x83, 0xf8, 0x02 };
    for (int i = 0; i < 2; i++)
    {
        uint8_t *at = (uint8_t *)(g_base + sites[i]);
        if (memcmp(at, host, 3) && memcmp(at, stock, 3)) { logf_("chaos: unexpected code at %#llx, price changes stay off", (unsigned long long)sites[i]); return; }
    }
    for (int i = 0; i < 2; i++) write_code(g_base + sites[i], host, 3);
}

/* Reads omdu_chaos.txt: one modifier path per line. Returns how many were read. */
static int read_chaos_file(wchar_t paths[MAX_CHAOS_MODS][160])
{
    FILE *f = fopen(g_chaos_file, "r");
    if (!f) return 0;
    char line[256];
    int n = 0;
    while (n < MAX_CHAOS_MODS && fgets(line, sizeof line, f))
    {
        char *e = line + strlen(line);
        while (e > line && (e[-1] == '\n' || e[-1] == '\r' || e[-1] == ' ')) *--e = 0;
        char *b = line;
        while (*b == ' ' || *b == '\t') b++;
        if (!*b || *b == '#') continue;
        if ((unsigned char)b[0] == 0xEF && (unsigned char)b[1] == 0xBB && (unsigned char)b[2] == 0xBF) b += 3;
        MultiByteToWideChar(CP_UTF8, 0, b, -1, paths[n], 160);
        n++;
    }
    fclose(f);
    return n;
}

static void chaos_setup(void *gri)
{
    if (g_chaos_done) return;
    g_chaos_done = 1;
    static wchar_t paths[MAX_CHAOS_MODS][160];
    int npaths = read_chaos_file(paths);
    if (npaths == 0) return;                     /* not a Chaos match */
    uint8_t *info = *(uint8_t **)((uint8_t *)gri + OFF_ACTOR_WORLDINFO);
    if (!info || info[OFF_WORLDINFO_NET_MODE] == 3) return;   /* joined friends get it all from the host */

    void *pkg = ((load_package_t)(g_base + RVA_LOAD_PACKAGE))(0, L"KeystoneModifiers_SF", 0x2002);
    void *mgr = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RKeystoneManager_0", 0);
    if (!pkg || !mgr) { logf_("chaos: modifier package %p / manager %p missing, no modifiers", pkg, mgr); return; }

    static fstring_t items[MAX_CHAOS_MODS];
    for (int i = 0; i < npaths; i++) { items[i].data = paths[i]; items[i].num = items[i].max = (int32_t)wcslen(paths[i]) + 1; }
    fstring_array_t list = { items, npaths, npaths };
    ((set_mods_t)(g_base + RVA_SET_KEYSTONE_MODS))(mgr, &list);
    g_chaos_ready = 1;

    TArray *mods = (TArray *)((uint8_t *)mgr + OFF_KEYSTONE_PROTO_MODS);
    logf_("chaos: %d of %d modifiers set", mods->num, npaths);
    if (mods->num <= 0) return;

    if (info[OFF_WORLDINFO_NET_MODE] == 2) allow_cost_modifiers_on_host();
    if (g_early_hero)
        ((process_trigger_t)(g_base + RVA_PROCESS_TRIGGER))(mgr, KAT_PAWN_SPAWNED, g_early_hero, g_early_hero_data);

    /* GRI.KeystoneModifiers[16] (the Tab screen's Conditions) holds the modifier archetypes. */
    void *glog = *(void **)(g_base + RVA_GLOG_PTR);
    if (!glog) return;
    void *arch[MAX_CHAOS_MODS];
    int narch = 0;
    for (int i = 0; i < npaths; i++)
    {
        void *a = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, paths[i], 0);
        if (a) arch[narch++] = a;
    }
    if (narch == 0) { logf_("chaos: modifier archetypes not found, Conditions stay empty"); return; }
    /* Where the property lives: find the UProperty "KeystoneModifiers" inside the GRI's class (or a
     * parent class: UObject::Class +0x50, UStruct::SuperStruct +0x78); UProperty::Offset is at +0x8c. */
    int off = -1;
    void *cls = *(void **)((uint8_t *)gri + 0x50);
    for (int depth = 0; cls && depth < 16 && off < 0; depth++)
    {
        void *prop = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, cls, L"KeystoneModifiers", 0);
        if (prop) off = *(int32_t *)((uint8_t *)prop + 0x8c);
        cls = *(void **)((uint8_t *)cls + 0x78);
    }
    if (off <= 0 || off > 0x10000) off = -1;
    wchar_t cmd[256];
    swprintf(cmd, 256, L"SET RGameReplicationInfo KeystoneModifiers %ls", paths[0]);
    ((static_exec_t)(g_base + RVA_STATIC_EXEC))(cmd, glog);
    if (off < 0) { logf_("chaos: Conditions list not found, only the first shows"); return; }
    /* Safety: write only if SET's value really is at that offset. */
    void *seen = *(void **)((uint8_t *)gri + off);
    if (seen != arch[0])
    {
        logf_("chaos: Conditions offset %#x holds %p, expected %p; left alone", (unsigned)off, seen, arch[0]);
        return;
    }
    for (int i = 0; i < MAX_CHAOS_MODS; i++) *(void **)((uint8_t *)gri + off + i * 8) = i < narch ? arch[i] : 0;
    logf_("chaos: Conditions list at GRI+%#x, %d shown", (unsigned)off, narch);
    void **vt = *(void ***)gri;
    static const wchar_t *events[] = { L"KeystoneModifiers", L"KeystoneMode", L"KeystoneTier" };
    for (int i = 0; i < 3; i++)
    {
        uint64_t name = 0;
        ((fname_ctor_t)(g_base + RVA_FNAME_CTOR))(&name, events[i], 1, 1);
        ((replicated_event_t)vt[VT_REPLICATED_EVENT])(gri, name, 0);
    }
}

/* ---- Sabotage link.
 * In Sabotage each team plays on its own game server; the two servers of a match run on the same PC
 * and share a block of memory (URCrossServerDataManager, set up by RSingletonManager.InitHeadToHead
 * with a name both use). The official servers started it from RServerManager.HeadToHeadDataName,
 * which this build never creates, so when omdu_sabotage.txt (next to SpitfireGame.exe) holds a name
 * we call InitHeadToHead ourselves (as DK's OMDUWorld does, GPLv3) and log what the link reports.
 * The game names the shared memory Global\..., which needs admin rights; we make it Local\...,
 * which works for two programs of the same user. */
#define RVA_PROCESS_EVENT          0x344130   /* UObject::ProcessEvent(func, parms, result) */
#define RVA_STR_H2H_SEMA           0x1f41450  /* L"Global\\%ls_Sema" */
#define RVA_STR_H2H_MAP            0x1f41438  /* L"Global\\%ls" */
#define OFF_WORLDINFO_SINGLETONS   0x6b8      /* WorldInfo.GameSingletonManager (found by DK) */
typedef void (*process_event_t)(void *obj, void *func, void *parms, void *result);
static char g_sab_file[MAX_PATH];
static int g_sab_done;
static void *g_cdm;
static int g_cdm_off[6];
static const wchar_t *g_cdm_props[6] = { L"mInit", L"mRemoteConnected", L"mRemoteWave", L"mRemotePlayerCount", L"mRemoteTotalPlayerCount", L"mRemoteRiftPoints" };

static void sabotage_local_names(void)
{
    static const wchar_t *want[2] = { L"Global\\%ls_Sema", L"Global\\%ls" };
    static const wchar_t *repl[2] = { L"Local\\%ls_Sema", L"Local\\%ls" };
    uintptr_t at[2] = { g_base + RVA_STR_H2H_SEMA, g_base + RVA_STR_H2H_MAP };
    for (int i = 0; i < 2; i++)
    {
        if (wcscmp((const wchar_t *)at[i], want[i])) { logf_("sabotage: shared memory name %d not as expected, left alone", i); continue; }
        size_t n = (wcslen(repl[i]) + 1) * sizeof(wchar_t);
        logf_("sabotage: shared memory name %d -> Local %s", i, write_code(at[i], repl[i], n) ? "ok" : "FAILED");
    }
}

static int find_prop(void *obj, const wchar_t *name)
{
    void *cls = *(void **)((uint8_t *)obj + 0x50);
    for (int depth = 0; cls && depth < 16; depth++)
    {
        void *prop = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, cls, name, 0);
        if (prop) { int off = *(int32_t *)((uint8_t *)prop + 0x8c); return off > 0 && off < 0x100000 ? off : -1; }
        cls = *(void **)((uint8_t *)cls + 0x78);
    }
    return -1;
}

static void *find_func(void *obj, const wchar_t *name)
{
    void *cls = *(void **)((uint8_t *)obj + 0x50);
    for (int depth = 0; cls && depth < 16; depth++)
    {
        void *f = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, cls, name, 0);
        if (f) return f;
        cls = *(void **)((uint8_t *)cls + 0x78);
    }
    return 0;
}

static DWORD WINAPI sabotage_watch(LPVOID arg)
{
    (void)arg;
    char last[256] = "";
    for (int i = 0; i < 600; i++)   /* 30 minutes */
    {
        char line[256]; int n = 0;
        for (int k = 0; k < 6; k++)
            n += snprintf(line + n, sizeof line - n, "%ls=%d ", g_cdm_props[k] + 1,
                          g_cdm_off[k] > 0 ? *(int32_t *)((uint8_t *)g_cdm + g_cdm_off[k]) : -1);
        if (strcmp(line, last)) { logf_("sabotage link: %s", line); strcpy(last, line); }
        Sleep(3000);
    }
    return 0;
}

/* Players register with the link when they log in (RPlayerReplicationInfo.UpdateIsPlayer ->
 * RegisterNewPlayer, which fills a slot per player at +0x138 of the link object). The host's own
 * player logs in before we create the link, so it was never registered, and the first Sabotage wave
 * that reached the host made the game read its empty slot and crash. Register whoever is already in. */
#define OFF_CDM_PLAYER_SLOTS 0x138
static void sabotage_register_players(void *gri)
{
    int arr = find_prop(gri, L"PRIArray");
    void *reg = find_func(g_cdm, L"RegisterNewPlayer");
    if (arr < 0 || !reg) { logf_("sabotage: PRIArray %d / RegisterNewPlayer %p not found", arr, reg); return; }
    void **pris = *(void ***)((uint8_t *)gri + arr);
    int n = *(int32_t *)((uint8_t *)gri + arr + 8);
    int done = 0;
    for (int i = 0; pris && i < n && i < 64; i++)
    {
        void *pri = pris[i];
        if (!pri) continue;
        int idx_off = find_prop(pri, L"PlayerIndex");
        if (idx_off < 0) continue;
        int idx = *(int32_t *)((uint8_t *)pri + idx_off);
        if (idx < 0 || idx > 2) continue;
        if (*(void **)((uint8_t *)g_cdm + OFF_CDM_PLAYER_SLOTS + idx * 8) == pri) continue;
        void *parm = pri;
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_cdm, reg, &parm, 0);
        logf_("sabotage: registered player %d with the link (%s)", idx,
              *(void **)((uint8_t *)g_cdm + OFF_CDM_PLAYER_SLOTS + idx * 8) == pri ? "ok" : "slot still empty");
        done++;
    }
    if (!done) logf_("sabotage: no players to register yet (%d in the game)", n);
}

/* ---- Packages every player of the match needs (their guardians). The game loads a guardian's
 * package only when its owner logs in, after joining: a joined player is then never told to load
 * it and can't place the guardian (or see someone else's). Loaded on the hosting game at map start,
 * before anyone joins, they reach every player (as the Sabotage cards do). The OMDU server writes
 * the archetypes (Pawn_GuardianLion.Placeable_Lion) to omdu_preload.txt next to SpitfireGame.exe. */
static char g_preload_file[MAX_PATH];
static int g_preload_done;

static void preload_packages(void *gri)
{
    if (g_preload_done) return;
    g_preload_done = 1;
    uint8_t *info = *(uint8_t **)((uint8_t *)gri + OFF_ACTOR_WORLDINFO);
    if (!info || info[OFF_WORLDINFO_NET_MODE] == 3) return;   /* a joined player: the server does it */
    FILE *f = fopen(g_preload_file, "r");
    if (!f) return;
    char line[128];
    int n = 0, loaded = 0;
    while (n < 64 && fgets(line, sizeof line, f))
    {
        line[strcspn(line, "\r\n")] = 0;
        char *dot = strchr(line, '.');
        if (!line[0] || line[0] == '#' || !dot || dot - line > 80) continue;
        int ok = 1;
        for (char *c = line; c < dot; c++) if (!((*c >= 'A' && *c <= 'Z') || (*c >= 'a' && *c <= 'z') || (*c >= '0' && *c <= '9') || *c == '_')) ok = 0;
        if (!ok) continue;
        wchar_t pkg[96];
        swprintf(pkg, 96, L"%.*hs_SF", (int)(dot - line), line);
        n++;
        if (((load_package_t)(g_base + RVA_LOAD_PACKAGE))(0, pkg, 0x2002)) loaded++;
        else logf_("preload: package %ls not found", pkg);
    }
    fclose(f);
    if (n) logf_("preload: %d of %d packages loaded at map start", loaded, n);
}

static void sabotage_setup(void *gri)
{
    if (g_sab_done) return;
    g_sab_done = 1;
    wchar_t name[64] = L"";
    FILE *f = fopen(g_sab_file, "r");
    if (!f) return;
    char buf[128] = "";
    if (fgets(buf, sizeof buf, f)) { buf[strcspn(buf, "\r\n")] = 0; }
    /* The other lines: the Sabotage cards of this match (archetype names like Kobolds_Small.Kobolds_Small).
     * The original servers loaded them at map start, so players who join are told to load them too;
     * loaded only when the cards are dealt, they reach a joined player as None. */
    static wchar_t cards[200][96];
    int ncards = 0;
    char line[128];
    while (ncards < 200 && fgets(line, sizeof line, f))
    {
        line[strcspn(line, "\r\n")] = 0;
        char *dot = strchr(line, '.');
        if (!line[0] || line[0] == '#' || !dot || dot - line > 80) continue;
        int ok = 1;
        for (char *c = line; c < dot; c++) if (!((*c >= 'A' && *c <= 'Z') || (*c >= 'a' && *c <= 'z') || (*c >= '0' && *c <= '9') || *c == '_')) ok = 0;
        if (!ok) continue;
        swprintf(cards[ncards++], 96, L"%.*hs_SF", (int)(dot - line), line);
    }
    fclose(f);
    if (!buf[0] || buf[0] == '#') return;
    for (int i = 0; buf[i] && i < 63; i++) { char c = buf[i]; if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) { logf_("sabotage: bad name in omdu_sabotage.txt"); return; } name[i] = (wchar_t)c; name[i + 1] = 0; }

    uint8_t *info = *(uint8_t **)((uint8_t *)gri + OFF_ACTOR_WORLDINFO);
    if (!info) { logf_("sabotage: no WorldInfo"); return; }
    logf_("sabotage: net mode %d, link name %ls", info[OFF_WORLDINFO_NET_MODE], name);
    if (info[OFF_WORLDINFO_NET_MODE] == 3) return;   /* a joined player: the server does it */
    int loaded = 0;
    for (int i = 0; i < ncards; i++)
        if (((load_package_t)(g_base + RVA_LOAD_PACKAGE))(0, cards[i], 0x2002)) loaded++;
        else logf_("sabotage: card package %ls not found", cards[i]);
    if (ncards) logf_("sabotage: %d of %d card packages loaded", loaded, ncards);
    void *single = *(void **)(info + OFF_WORLDINFO_SINGLETONS);
    if (!single) { logf_("sabotage: no singleton manager"); return; }
    void *fn = find_func(single, L"InitHeadToHead");
    int cdm_off = find_prop(single, L"mCrossServerDataManager");
    if (!fn || cdm_off < 0) { logf_("sabotage: InitHeadToHead %p / mCrossServerDataManager %d not found", fn, cdm_off); return; }
    if (*(void **)((uint8_t *)single + cdm_off)) logf_("sabotage: link already set up by the game");
    else
    {
        fstring_t parm = { name, (int32_t)wcslen(name) + 1, (int32_t)wcslen(name) + 1 };
        logf_("sabotage: calling InitHeadToHead");
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(single, fn, &parm, 0);
    }
    g_cdm = *(void **)((uint8_t *)single + cdm_off);
    logf_("sabotage: link object %p", g_cdm);
    if (!g_cdm) return;
    for (int k = 0; k < 6; k++) g_cdm_off[k] = find_prop(g_cdm, g_cdm_props[k]);
    sabotage_register_players(gri);
    void *glog = *(void **)(g_base + RVA_GLOG_PTR);
    if (glog) ((static_exec_t)(g_base + RVA_STATIC_EXEC))(L"SET SpitfireGameInfo HeadToHeadMode True", glog);
    CreateThread(NULL, 0, sabotage_watch, NULL, 0, NULL);
}

/* ---- The host's HUD rift points.
 * RGameReplicationInfo.SetStartingRiftPoints tells the HUD only without networking (NetMode
 * standalone), so on the host's listen server the HUD kept its default (30) until a rift first lost
 * points. The map's value is set after the game state starts, so the hook watches: once a second,
 * on the engine's own loop, if the starting or current rift points changed since the HUD was last
 * told, it tells it (ReplicatedEvent 'StartingRiftPoints' and 'RiftPoints'). */
static void *volatile g_rift_gri;
static int g_rift_off_start = -1, g_rift_off_points = -1, g_rift_told[3] = { -1, -1, -1 };

static void rift_hud_watch(void *gri)
{
    g_rift_off_start = find_prop(gri, L"StartingRiftPoints");
    g_rift_off_points = find_prop(gri, L"RiftPoints");
    if (g_rift_off_start >= 0 && g_rift_off_points >= 0) g_rift_gri = gri;
}

static void rift_hud_check(void)
{
    static ULONGLONG next;
    uint8_t *gri = (uint8_t *)g_rift_gri;
    if (!gri) return;
    /* stop once the match is over or the game is closing: the game state goes away with it */
    if (g_stats_written || *(volatile uint32_t *)(g_base + 0x253069c)) { g_rift_gri = NULL; return; }   /* GIsRequestingExit */
    ULONGLONG now = GetTickCount64();
    if (now < next) return;
    next = now + 1000;
    uint8_t *info = *(uint8_t **)(gri + OFF_ACTOR_WORLDINFO);
    if (!info || info[OFF_WORLDINFO_NET_MODE] != 2) return;   /* listen server only: clients get it by replication */
    int v[3] = { *(int32_t *)(gri + g_rift_off_start), *(int32_t *)(gri + g_rift_off_points), *(int32_t *)(gri + g_rift_off_points + 4) };
    if (!memcmp(v, g_rift_told, sizeof v)) return;
    void **vt = *(void ***)gri;
    static const wchar_t *events[] = { L"StartingRiftPoints", L"RiftPoints" };
    for (int k = 0; k < 2; k++)
    {
        uint64_t n = 0;
        ((fname_ctor_t)(g_base + RVA_FNAME_CTOR))(&n, events[k], 1, 1);
        ((replicated_event_t)vt[VT_REPLICATED_EVENT])(gri, n, 0);
    }
    if (g_rift_told[0] != v[0]) logf_("rift points: HUD told (starting %d, now %d / %d)", v[0], v[1], v[2]);
    memcpy(g_rift_told, v, sizeof v);
}

/* Par time. Without the original servers the game rates time against a fixed 5 minutes
 * (RGameState: SetStarRatingInfo(false, 300, ...)). The server writes the map's own par to
 * omdu_par.txt next to SpitfireGame.exe; at map start and then once a second (the game sets its 300
 * after the map starts) the hook puts it in RGameReplicationInfo.ParTimeForStar, which the game
 * replicates to joined players itself. Standalone the HUD is told with ReplicatedEvent. */
static char g_par_file[MAX_PATH];
static void *volatile g_par_gri;
static int g_par_off = -1, g_par_target, g_par_logged;

static void par_apply(void)
{
    uint8_t *gri = (uint8_t *)g_par_gri;
    if (!gri || g_par_off < 0) return;
    int32_t *v = (int32_t *)(gri + g_par_off);
    /* the par time the HUD shows ("Show par time") is a field of its own: NormalParTime */
    static int off_normal = -2;
    if (off_normal == -2) { off_normal = find_prop(gri, L"NormalParTime"); logf_("par time: NormalParTime %s", off_normal >= 0 ? "found" : "not on the GRI"); }
    if (off_normal >= 0 && *(int32_t *)(gri + off_normal) != g_par_target) *(int32_t *)(gri + off_normal) = g_par_target;
    if (*v == g_par_target) return;
    *v = g_par_target;
    uint8_t *info = *(uint8_t **)(gri + OFF_ACTOR_WORLDINFO);
    if (info && info[OFF_WORLDINFO_NET_MODE] == 0)
    {
        uint64_t n = 0;
        ((fname_ctor_t)(g_base + RVA_FNAME_CTOR))(&n, L"ParTimeForStar", 1, 1);
        ((replicated_event_t)(*(void ***)gri)[VT_REPLICATED_EVENT])(gri, n, 0);
    }
    if (g_par_logged++ < 3) logf_("par time: %d seconds", g_par_target);
}

static void par_setup(void *gri)
{
    uint8_t *info = *(uint8_t **)((uint8_t *)gri + OFF_ACTOR_WORLDINFO);
    if (!info || info[OFF_WORLDINFO_NET_MODE] == 3) return;   /* a joined player gets it by replication */
    FILE *f = fopen(g_par_file, "r");
    if (!f) return;
    int v = 0;
    if (fscanf(f, "%d", &v) != 1) v = 0;
    fclose(f);
    if (v <= 0 || v > 24 * 3600) return;
    g_par_off = find_prop(gri, L"ParTimeForStar");
    if (g_par_off < 0) { logf_("par time: no ParTimeForStar"); return; }
    g_par_target = v;
    g_par_gri = gri;
    par_apply();
}

static void par_check(void)
{
    static ULONGLONG next;
    if (!g_par_gri) return;
    if (g_stats_written || *(volatile uint32_t *)(g_base + 0x253069c)) { g_par_gri = NULL; return; }   /* GIsRequestingExit */
    ULONGLONG now = GetTickCount64();
    if (now < next) return;
    next = now + 1000;
    par_apply();
}

/* ---- Kill tally, for achievements.
 * The game counts no achievements itself: the original servers worked them out from what the game
 * reported. When a player's hero earns a kill (its own, its traps', its pets'), RPlayerController.
 * NotifyKilled calls RPawn.OnKillEarned(Killed, KilledPawn, DamageType), whose native hands it to the
 * virtual ARPawn::OnKillEarned (vtable +0xcd0, from ARPawn::execOnKillEarned at 0x1410760b0). Every
 * hero shares ARPawnPlayer's vtable, so the hook swaps that one slot and counts each kill by: the
 * enemy's class and archetype, the damage type, and what dealt the last hit (KilledPawn.LastDamager:
 * a projectile, trap, pet or the hero, with its archetype). The tally is written with the
 * end-of-match stats as lines "OMDU-KILL pri|enemy|enemyArch|damage|source|sourceArch|debuffs = n". */
#define RVA_GNAMES 0x2664c88          /* TArray<FNameEntry*> (FName::Init) */
#define VT_PAWN_ON_KILL_EARNED 0xcd0
typedef void (*on_kill_earned_t)(void *pawn, void *killed, void *killed_pawn, void *damage_type);
static on_kill_earned_t g_oke_orig;
static int g_name_off = -1, g_name_wide;
static int g_off_name = -1, g_off_arch = -1, g_off_pri = -1, g_off_lastdmg = -1, g_off_lastsrc = -1;
#define MAX_KILL_KEYS 768
static struct { char key[280]; int n; } g_kills[MAX_KILL_KEYS];
static int g_nkills, g_kill_dropped, g_kill_total;

/* Name table: where an entry keeps its text. */
static void name_layout(void)
{
    if (g_name_off >= 0) return;
    uint64_t fn = 0;
    ((fname_ctor_t)(g_base + RVA_FNAME_CTOR))(&fn, L"NotifyKilled", 1, 1);
    TArray *names = (TArray *)(g_base + RVA_GNAMES);
    int32_t idx = (int32_t)(fn & 0xffffffff);
    if (idx > 0 && idx < names->num && names->data)
    {
        uint8_t *e = ((uint8_t **)names->data)[idx];
        for (int o = 0x8; e && o <= 0x20 && g_name_off < 0; o += 4)
        {
            if (!memcmp(e + o, "NotifyKilled", 13)) { g_name_off = o; g_name_wide = 0; }
            else if (!wcscmp((const wchar_t *)(e + o), L"NotifyKilled")) { g_name_off = o; g_name_wide = 1; }
        }
    }
}
static int name_entry_text(int32_t idx, char *out, size_t n)
{
    TArray *names = (TArray *)(g_base + RVA_GNAMES);
    if (g_name_off < 0 || idx < 0 || idx >= names->num || !names->data) return 0;
    uint8_t *e = ((uint8_t **)names->data)[idx];
    if (!e) return 0;
    size_t i = 0;
    if (g_name_wide) { const wchar_t *w = (const wchar_t *)(e + g_name_off); for (; i + 1 < n && w[i]; i++) out[i] = (char)(w[i] < 128 ? w[i] : '?'); }
    else { const char *a = (const char *)(e + g_name_off); for (; i + 1 < n && a[i]; i++) out[i] = a[i]; }
    out[i] = 0;
    return 1;
}

/* An object's name ("RPlayerReplicationInfo_0"), or "None". */
static void obj_name(void *obj, char *out, size_t n)
{
    snprintf(out, n, "None");
    if (!obj || g_off_name < 0) return;
    int32_t idx = *(int32_t *)((uint8_t *)obj + g_off_name), num = *(int32_t *)((uint8_t *)obj + g_off_name + 4);
    if (!name_entry_text(idx, out, n)) { snprintf(out, n, "None"); return; }
    if (num > 0) { size_t l = strlen(out); snprintf(out + l, n - l, "_%d", num - 1); }
}

/* obj_name for a pointer read from a field whose type isn't known: only if it points into readable memory. */
static void safe_obj_name(uint64_t raw, char *out, size_t n)
{
    MEMORY_BASIC_INFORMATION mi;
    snprintf(out, n, "-");
    if (raw > 0x10000 && !(raw & 7) && VirtualQuery((void *)raw, &mi, sizeof mi) && mi.State == MEM_COMMIT
        && !(mi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) && raw + 0x60 <= (uint64_t)mi.BaseAddress + mi.RegionSize)
        obj_name((void *)raw, out, n);
}

static void class_name(void *obj, char *out, size_t n)
{
    snprintf(out, n, "None");
    if (obj) obj_name(*(void **)((uint8_t *)obj + 0x50), out, n);
}

/* The archetype an actor was spawned from (Pawn_ASN_Giant ...), if it is a real archetype. */
static void arch_name(void *obj, char *out, size_t n)
{
    snprintf(out, n, "-");
    if (!obj || g_off_arch < 0) return;
    void *a = *(void **)((uint8_t *)obj + g_off_arch);
    if (!a || *(void **)((uint8_t *)a + 0x50) != *(void **)((uint8_t *)obj + 0x50)) return;   /* same class or not one */
    char nm[96]; obj_name(a, nm, sizeof nm);
    if (strncmp(nm, "Default__", 9)) snprintf(out, n, "%s", nm);
}

/* Other per-player counters for the server ("OMDU-STAT <player>|<key> = n", written with the stats):
   Pickup_<class> and PickupArch_<archetype> for now. */
#define MAX_STAT_KEYS 200
static struct { char key[200]; int n; } g_statkv[MAX_STAT_KEYS];
static int g_nstatkv;
static void stat_count(const char *pri, const char *key, int n)
{
    char k[200]; snprintf(k, sizeof k, "%s|%s", pri, key);
    for (int i = 0; i < g_nstatkv; i++) if (!strcmp(g_statkv[i].key, k)) { g_statkv[i].n += n; return; }
    if (g_nstatkv >= MAX_STAT_KEYS) return;
    snprintf(g_statkv[g_nstatkv].key, sizeof g_statkv[0].key, "%s", k);
    g_statkv[g_nstatkv++].n = n;
}

static void stat_max(const char *pri, const char *key, int v)
{
    char k[200]; snprintf(k, sizeof k, "%s|%s", pri, key);
    for (int i = 0; i < g_nstatkv; i++) if (!strcmp(g_statkv[i].key, k)) { if (v > g_statkv[i].n) g_statkv[i].n = v; return; }
    if (g_nstatkv >= MAX_STAT_KEYS) return;
    snprintf(g_statkv[g_nstatkv].key, sizeof g_statkv[0].key, "%s", k);
    g_statkv[g_nstatkv++].n = v;
}

/* "In a single use": a player's most kills with one item within a second (PeakKillBurst_<item>_m<mode>),
   and their most kills / disables within a second of using an item (PeakKillsAfterUse_<item>,
   PeakDisablesAfterUse_<item>), the best of the match. */
#define BURST_MS 1000
static struct { char pri[48], what[80]; ULONGLONG start; int n; } g_bursts[32];
static struct { char pri[48], what[80]; ULONGLONG at; int kills, disables; } g_uses[16];
static void burst_kill(const char *pri, const char *with)
{
    ULONGLONG now = GetTickCount64();
    if (strcmp(with, "-"))
    {
        int b = -1, old = 0;
        for (int i = 0; i < 32; i++)
        {
            if (!strcmp(g_bursts[i].pri, pri) && !strcmp(g_bursts[i].what, with)) { b = i; break; }
            if (g_bursts[i].start < g_bursts[old].start) old = i;
        }
        if (b < 0) { b = old; snprintf(g_bursts[b].pri, 48, "%s", pri); snprintf(g_bursts[b].what, 80, "%s", with); g_bursts[b].start = 0; }
        if (now - g_bursts[b].start <= BURST_MS) g_bursts[b].n++; else { g_bursts[b].start = now; g_bursts[b].n = 1; }
        char k[120]; snprintf(k, sizeof k, "PeakKillBurst_%s", with); stat_max(pri, k, g_bursts[b].n);
    }
    for (int i = 0; i < 16; i++)
        if (g_uses[i].at && !strcmp(g_uses[i].pri, pri) && now - g_uses[i].at <= BURST_MS)
        { char k[120]; snprintf(k, sizeof k, "PeakKillsAfterUse_%s", g_uses[i].what); stat_max(pri, k, ++g_uses[i].kills); }
}
static void burst_disable(const char *pri)
{
    ULONGLONG now = GetTickCount64();
    for (int i = 0; i < 16; i++)
        if (g_uses[i].at && !strcmp(g_uses[i].pri, pri) && now - g_uses[i].at <= BURST_MS)
        { char k[120]; snprintf(k, sizeof k, "PeakDisablesAfterUse_%s", g_uses[i].what); stat_max(pri, k, ++g_uses[i].disables); }
}
static void burst_use(const char *pri, const char *what)
{
    int u = -1, old = 0;
    for (int i = 0; i < 16; i++)
    {
        if (!strcmp(g_uses[i].pri, pri) && !strcmp(g_uses[i].what, what)) { u = i; break; }
        if (g_uses[i].at < g_uses[old].at) old = i;
    }
    if (u < 0) { u = old; snprintf(g_uses[u].pri, 48, "%s", pri); snprintf(g_uses[u].what, 80, "%s", what); }
    g_uses[u].at = GetTickCount64(); g_uses[u].kills = g_uses[u].disables = 0;
}

static void safe_obj_name(uint64_t raw, char *out, size_t n);
static int victim_debuffs(void *pawn);
/* A pickup was picked up (ESN_PickupPickedUp: the pickup actor, and data, which should be who took it).
   Counted for that player as Pickup_<class> and PickupArch_<archetype>; the first ones are logged in
   full to see what each pickup and data are. */
static void on_pickup(void *pickup, void *data)
{
    static int logged;
    if (g_stats_written) return;
    char pc[64], pa[64], dn[64] = "-", dc[64] = "-", pri[64] = "-";
    class_name(pickup, pc, sizeof pc); arch_name(pickup, pa, sizeof pa);
    safe_obj_name((uint64_t)(uintptr_t)data, dn, sizeof dn);
    if (strcmp(dn, "-")) safe_obj_name(*(uint64_t *)((uint8_t *)data + 0x50), dc, sizeof dc);   /* its class, checked too */
    /* who took it: data if it is a pawn (its player info), else the pickup's Instigator */
    void *taker = strstr(dc, "Pawn") ? data : 0;
    if (!taker) { int oi = find_prop(pickup, L"Instigator"); if (oi > 0) taker = *(void **)((uint8_t *)pickup + oi); }
    if (taker)
    {
        int op = find_prop(taker, L"PlayerReplicationInfo");
        void *r = op > 0 ? *(void **)((uint8_t *)taker + op) : 0;
        if (r) obj_name(r, pri, sizeof pri);
    }
    if (logged++ < 12) logf_("pickup: %s (%s), data %s (%s), taken by %s", pc, pa, dn, dc, pri);
    if (strncmp(pri, "RPlayerReplicationInfo_", 23)) return;
    char k[120];
    snprintf(k, sizeof k, "Pickup_%s", pc); stat_count(pri, k, 1);
    if (strcmp(pa, "-")) { snprintf(k, sizeof k, "PickupArch_%s", pa); stat_count(pri, k, 1); }
}

/* Whose it is: a player info's name, from the object itself, its PlayerReplicationInfo (a pawn or
   controller), or its Instigator or Owner (an item, a totem, a projectile), two steps at most. */
/* A pointer read from a field of unknown type looks like a live object: readable, and its class readable. */
static int looks_like_object(uint64_t raw)
{
    MEMORY_BASIC_INFORMATION mi;
    if (raw <= 0x10000 || (raw & 7) || !VirtualQuery((void *)raw, &mi, sizeof mi) || mi.State != MEM_COMMIT
        || (mi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) || raw + 0x60 > (uint64_t)mi.BaseAddress + mi.RegionSize) return 0;
    uint64_t cls = *(uint64_t *)(raw + 0x50);
    if (cls <= 0x10000 || (cls & 7) || !VirtualQuery((void *)cls, &mi, sizeof mi) || mi.State != MEM_COMMIT
        || (mi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) || cls + 0x80 > (uint64_t)mi.BaseAddress + mi.RegionSize) return 0;
    return 1;
}

static int owner_pri(void *obj, char *out, size_t n)
{
    snprintf(out, n, "-");
    for (int step = 0; obj && step < 3; step++)
    {
        char nm[64]; obj_name(obj, nm, sizeof nm);
        if (!strncmp(nm, "RPlayerReplicationInfo_", 23)) { snprintf(out, n, "%s", nm); return 1; }
        int op = find_prop(obj, L"PlayerReplicationInfo");
        void *r = op > 0 ? *(void **)((uint8_t *)obj + op) : 0;
        if (r && looks_like_object((uint64_t)(uintptr_t)r)) { obj_name(r, out, n); return !strncmp(out, "RPlayerReplicationInfo_", 23); }
        static const wchar_t *links[] = { L"Instigator", L"mInstigator", L"InstigatorPawn", L"InstigatorController", L"Causer", L"DamageCauser",
                                          L"Attacker", L"User", L"OwnerPawn", L"Owner" };
        void *next = 0;
        for (int l = 0; l < 10 && !next; l++)
        {
            int o = find_prop(obj, links[l]);
            if (o > 0 && looks_like_object(*(uint64_t *)((uint8_t *)obj + o))) next = *(void **)((uint8_t *)obj + o);
        }
        if (next == obj) break;
        obj = next;
    }
    return 0;
}

/* Every field of a class, as the game links them: UStruct.Children -> UField.Next. The two offsets
   aren't known, so they are found from REventDataUseableFired, whose fields Useable and FireMode
   are known: the one that points to the other gives Next, the class pointing to the first gives
   Children. Then a class (and its parents) can be listed with names and offsets. */
static int g_off_next = -1, g_off_children = -1;
static void find_field_links(void *cls)
{
    if (g_off_next >= 0 || !cls) return;
    void *pu = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, cls, L"Useable", 0);
    void *pf = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, cls, L"FireMode", 0);
    if (!pu || !pf) return;
    void *head = 0;
    for (int o = 0x30; o <= 0xa0 && g_off_next < 0; o += 8)
    {
        if (*(void **)((uint8_t *)pu + o) == pf) { g_off_next = o; head = pu; }
        else if (*(void **)((uint8_t *)pf + o) == pu) { g_off_next = o; head = pf; }
    }
    for (int o = 0x40; head && o <= 0x160 && g_off_children < 0; o += 8)
        if (*(void **)((uint8_t *)cls + o) == head) g_off_children = o;
    logf_("fields: Next at %#x, Children at %#x", g_off_next, g_off_children);
}
static void list_fields(void *obj, const char *why)
{
    if (g_off_next < 0 || g_off_children < 0 || !obj) return;
    void *cls = *(void **)((uint8_t *)obj + 0x50);
    for (int depth = 0; cls && depth < 6; depth++)
    {
        char cn[64]; obj_name(cls, cn, sizeof cn);
        char line[1200]; int len = snprintf(line, sizeof line, "fields of %s (%s):", cn, why);
        void *f = *(void **)((uint8_t *)cls + g_off_children);
        for (int i = 0; f && i < 300 && looks_like_object((uint64_t)(uintptr_t)f); i++)
        {
            char fn[64], fc[64]; obj_name(f, fn, sizeof fn); class_name(f, fc, sizeof fc);
            if (strstr(fc, "Property"))
            {
                if (len > (int)sizeof line - 100) { logf_("%s", line); len = snprintf(line, sizeof line, "  ... %s:", cn); }
                len += snprintf(line + len, sizeof line - len, " %s@%#x", fn, *(int32_t *)((uint8_t *)f + 0x8c));
            }
            f = *(void **)((uint8_t *)f + g_off_next);
        }
        logf_("%s", line);
        if (!strncmp(cn, "Object", 6) || !strncmp(cn, "Actor", 5)) break;
        cls = *(void **)((uint8_t *)cls + 0x78);
    }
}

/* Other game events, counted per player for the server's achievements:
   UseableFired -> Use_<item>, TotemSpawned -> Spawn_<totem>, MobDisabled -> Disable_<by>,
   Unchained start/end -> UnchainedSeconds, RiftPointSaved -> RiftPointsSaved.
   The first few of each are logged in full (actor, data, owner). */
static int read_bool(void *obj, const wchar_t *name);
static void obj_dump(void *obj, const char *tag);
/* ---- Movement abilities (Gabby's blink failed mid-fight, "teleports in place"): for each hero
 * ability fired, where its hero is for the next 1.5 s, logged once: the furthest it got from the
 * start and where it ended. Moved then back = pulled back (the server disagreed); never moved = the
 * move itself didn't happen. */
typedef struct { float x, y, z; } mv3_t;
static struct { void *pawn; char what[64]; mv3_t start; float maxd; ULONGLONG t0; int off_loc; char flags[96]; void *mob; float maxdt; int states, cancel, frames; char at0[96]; } g_mw[4];
static int g_mw_logged;
static void move_watch_start(void *item, const char *what)
{
    if (!item) return;
    {
        static int dumped;
        if (0 && !dumped && strstr(what, "QAbility_Sorceress")) { dumped = 1; obj_dump(item, "QAbility_Sorceress"); }   /* (debug: off) */
    }
    if (g_mw_logged >= 60) return;
    /* an RAbility isn't an actor: its hero is mInstigator (an item's is Instigator) */
    int oi = find_prop(item, L"Instigator");
    if (oi <= 0) oi = find_prop(item, L"mInstigator");
    void *pawn = oi > 0 ? *(void **)((uint8_t *)item + oi) : 0;
    if (!pawn || !looks_like_object((uint64_t)(uintptr_t)pawn)) { static int told; if (told++ < 3) logf_("move: %s has no hero to watch", what); return; }
    int opw = find_prop(pawn, L"Pawn");   /* (a controller: its pawn) */
    if (opw > 0) { void *p2 = *(void **)((uint8_t *)pawn + opw); if (p2 && looks_like_object((uint64_t)(uintptr_t)p2)) pawn = p2; }
    int ol = find_prop(pawn, L"Location");
    if (ol <= 0) return;
    for (int i = 0; i < 4; i++)
        if (!g_mw[i].pawn)
        {
            g_mw[i].pawn = pawn; g_mw[i].off_loc = ol; g_mw[i].start = *(mv3_t *)((uint8_t *)pawn + ol);
            g_mw[i].maxd = 0; g_mw[i].t0 = GetTickCount64(); snprintf(g_mw[i].what, sizeof g_mw[i].what, "%s", what);
            /* a mobility skill (Gabby's blink is one: a wind-up, then a push for 0.35 s): its own
               record of the move, sampled every frame (how far it says it went, the states it
               passed through, a cancel) and the hero's motion when it fired */
            g_mw[i].mob = 0; g_mw[i].frames = 0; g_mw[i].maxdt = 0; g_mw[i].states = 0; g_mw[i].cancel = 0; g_mw[i].at0[0] = 0;
            /* any hero's mobility skill (Gabby's blink; the user: Midnight's and Temper's fail the
               same way): the RMobilitySkill whose owner is this hero */
            {
                for (int n = 0; n < 32 && !g_mw[i].mob; n++)
                {
                    wchar_t mn[40]; swprintf(mn, 40, L"RMobilitySkill_%d", n);
                    void *m = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, mn, 0);
                    int oo = m ? find_prop(m, L"OwnerPawn") : -1;
                    if (m && oo > 0 && *(void **)((uint8_t *)m + oo) == pawn) g_mw[i].mob = m;
                }
                int ov = find_prop(pawn, L"Velocity"), oa = find_prop(pawn, L"Acceleration"), oph = find_prop(pawn, L"Physics"), orr = find_prop(pawn, L"Rotation");
                float *v = ov > 0 ? (float *)((uint8_t *)pawn + ov) : 0, *ac = oa > 0 ? (float *)((uint8_t *)pawn + oa) : 0;
                snprintf(g_mw[i].at0, sizeof g_mw[i].at0, "speed %.0f, input %.0f, physics %d, facing %d",
                         v ? sqrtf(v[0] * v[0] + v[1] * v[1]) : -1.f, ac ? sqrtf(ac[0] * ac[0] + ac[1] * ac[1]) : -1.f,
                         oph > 0 ? *((uint8_t *)pawn + oph) : -1, orr > 0 ? (*(int32_t *)((uint8_t *)pawn + orr + 4) & 65535) * 360 / 65536 : -1);
            }
            /* the hero's state when it fired: a blink that stays put with one of these on has its reason */
            static const wchar_t *fl[] = { L"bTeleportDisabled", L"bAbilitiesDisabled", L"bDisabled", L"bInCombat", L"bCanRunActions", L"bRagdollTumbling", L"bPlayingRagdollRecovery", L"bJumpDisabled" };
            int len = 0; g_mw[i].flags[0] = 0;
            for (int f = 0; f < 8; f++)
            {
                int v = read_bool(pawn, fl[f]);
                if (v == 1 && len < (int)sizeof g_mw[i].flags - 24) len += snprintf(g_mw[i].flags + len, sizeof g_mw[i].flags - len, " %ls", fl[f] + 1);
            }
            return;
        }
}
static void move_watch_check(void)
{
    ULONGLONG now = GetTickCount64();
    for (int i = 0; i < 4; i++)
    {
        if (!g_mw[i].pawn) continue;
        mv3_t a = *(mv3_t *)((uint8_t *)g_mw[i].pawn + g_mw[i].off_loc);
        float dx = a.x - g_mw[i].start.x, dy = a.y - g_mw[i].start.y, d = sqrtf(dx * dx + dy * dy);
        if (d > g_mw[i].maxd) g_mw[i].maxd = d;
        if (g_mw[i].mob)
        {
            void *m = g_mw[i].mob;
            static int o_dt = -2, o_st, o_fc, o_pc;
            if (o_dt == -2) { o_dt = find_prop(m, L"DistanceTravelled"); o_st = find_prop(m, L"SkillState"); }
            if (o_dt > 0) { float dt = *(float *)((uint8_t *)m + o_dt); if (dt > g_mw[i].maxdt) g_mw[i].maxdt = dt; }
            if (o_st > 0) { int st = *((uint8_t *)m + o_st); if (st < 31) g_mw[i].states |= 1 << st; }
            /* frame by frame for the first blinks: the skill's clocks and the hero's motion (the
               first blink of a match fails: travelled 0 although it went through its states) */
            {
                static int o_w = -2, o_a, o_l, o_v, o_ph, o_act;
                static int traced;
                if (o_w == -2) { o_w = find_prop(m, L"CurrentWindUpDurationSeconds"); o_a = find_prop(m, L"CurrentMobilityActionDurationSeconds"); o_l = find_prop(m, L"CurrentLandingDurationSeconds");
                                 o_v = find_prop(g_mw[i].pawn, L"Velocity"); o_ph = find_prop(g_mw[i].pawn, L"Physics"); o_act = 1; }
                if (0 && g_mw[i].frames < 14 && traced < 16)   /* (frame trace: off; turn on to debug a movement skill) */
                {
                    float *v = o_v > 0 ? (float *)((uint8_t *)g_mw[i].pawn + o_v) : 0;
                    static int o_sd = -2, o_cd, o_dir;
                    if (o_sd == -2) { o_sd = find_prop(m, L"SkillDesiredData"); o_cd = find_prop(m, L"CachedDestinationLocation"); o_dir = find_prop(m, L"DirectionForMobilityAction"); (void)o_dir; }
                    float *sd = o_sd > 0 ? (float *)((uint8_t *)m + o_sd) : 0, *cd = o_cd > 0 ? (float *)((uint8_t *)m + o_cd) : 0;
                    /* raw fields from the game's code (RMobilitySkill, SpitfireGame.exe 0xe66420 / 0xe729f0):
                       +0x18c the intent's time difference, +0x190 bit 0 intent accepted, +0x174 its direction,
                       +0xc4 wind-up, +0x130 max advance, +0xc8 flags (0x4000 interpolated, 0x10000 active) */
                    logf_("blink trace %d f%d: intent dt %.3f, accepted %d, dir %.2f %.2f %.2f, windup cfg %.2f, max adv %.2f, flags %#x; desired %.0f %.0f, dest %.0f %.0f",
                          traced, g_mw[i].frames, *(float *)((uint8_t *)m + 0x18c), *(uint32_t *)((uint8_t *)m + 0x190) & 1,
                          *(float *)((uint8_t *)m + 0x174), *(float *)((uint8_t *)m + 0x178), *(float *)((uint8_t *)m + 0x17c),
                          *(float *)((uint8_t *)m + 0xc4), *(float *)((uint8_t *)m + 0x130), *(uint32_t *)((uint8_t *)m + 0xc8),
                          sd ? sd[0] : 0, sd ? sd[1] : 0, cd ? cd[0] : 0, cd ? cd[1] : 0);
                    logf_("blink trace %d f%d +%llums: state %d, windup %.3f, action %.3f, landing %.3f, travelled %.0f, active %d; hero speed %.0f, physics %d, at %.0f %.0f",
                          traced, g_mw[i].frames, now - g_mw[i].t0, o_st > 0 ? *((uint8_t *)m + o_st) : -1,
                          o_w > 0 ? *(float *)((uint8_t *)m + o_w) : -1.f, o_a > 0 ? *(float *)((uint8_t *)m + o_a) : -1.f, o_l > 0 ? *(float *)((uint8_t *)m + o_l) : -1.f,
                          o_dt > 0 ? *(float *)((uint8_t *)m + o_dt) : -1.f, read_bool(m, L"bIsActive"),
                          v ? sqrtf(v[0] * v[0] + v[1] * v[1]) : -1.f, o_ph > 0 ? *((uint8_t *)g_mw[i].pawn + o_ph) : -1, a.x, a.y);
                }
                if (++g_mw[i].frames == 14) traced++;
                (void)o_act;
            }
            if (read_bool(m, L"bIsForceCanceling") == 1) g_mw[i].cancel |= 1;
            if (read_bool(m, L"bCancelMobilityActionFromPendingRequest") == 1) g_mw[i].cancel |= 2;
            (void)o_fc; (void)o_pc;
        }
        if (now - g_mw[i].t0 >= 1500)
        {
            if ((g_mw[i].maxd > 150.f || g_mw[i].mob || strstr(g_mw[i].what, "Shift") || strstr(g_mw[i].what, "Blink") || strstr(g_mw[i].what, "Sorceress")) && g_mw_logged++ < 60)
            {
                logf_("move: %s, furthest %.0f from the start, ended %.0f from it (on at the start:%s)%s%s", g_mw[i].what, g_mw[i].maxd, d, g_mw[i].flags[0] ? g_mw[i].flags : " nothing",
                                              g_mw[i].at0[0] ? "; " : "", g_mw[i].at0);
                if (g_mw[i].mob) logf_("move:   its mobility skill: travelled %.0f, states seen %#x%s%s", g_mw[i].maxdt, g_mw[i].states,
                                       g_mw[i].cancel & 1 ? ", force-cancelled" : "", g_mw[i].cancel & 2 ? ", cancelled by a pending request" : "");
            }
            g_mw[i].pawn = 0;
        }
    }
}
static void on_game_event(uint8_t id, void *actor, void *data)
{
    static int logged[256];
    static struct { char pri[48]; ULONGLONG since; } unch[8];
    if (g_stats_written) return;
    char ac[64], aa[64], dn[64] = "-", dc[64] = "-", pri[64] = "-";
    class_name(actor, ac, sizeof ac); arch_name(actor, aa, sizeof aa);
    safe_obj_name((uint64_t)(uintptr_t)data, dn, sizeof dn);
    if (strcmp(dn, "-")) safe_obj_name(*(uint64_t *)((uint8_t *)data + 0x50), dc, sizeof dc);
    /* The game's event data object (REventDataUseableFired, REventDataMobDisabled, ...): which of the
       likely field names it has, logged for the first two of each kind. */
    int is_data = strstr(dc, "EventData") != 0;
    static int probed[256];
    if (is_data && probed[id]++ < 2)
    {
        static const wchar_t *cand[] = { L"Instigator", L"InstigatorPawn", L"InstigatorController", L"Causer", L"DamageCauser", L"Source",
            L"SourceActor", L"Attacker", L"Owner", L"Pawn", L"User", L"Useable", L"Item", L"FireMode", L"DebuffType", L"DebuffTypes",
            L"DisableType", L"Type", L"Mob", L"Target", L"Victim", L"Duration", L"ActionData", L"Action", L"Controller",
            L"PlayerReplicationInfo", L"EventInstigator", L"Damage", L"Amount", L"Location", L"OwnerPawn", L"Actor" };
        for (int c = 0; c < (int)(sizeof cand / sizeof cand[0]); c++)
        {
            int o = find_prop(data, cand[c]);
            if (o <= 0) continue;
            uint64_t raw = *(uint64_t *)((uint8_t *)data + o); char on[64]; safe_obj_name(raw, on, sizeof on);
            logf_("event %d data: %ls at %#x = %#llx %s", id, cand[c], o, (unsigned long long)raw, on);
        }
    }
    if (id == ESN_USEABLE_FIRED && is_data) find_field_links(*(void **)((uint8_t *)data + 0x50));
    {
        static char listed[24][64]; static int nlisted;
        const char *kinds[2] = { dc, ac };
        void *objs[2] = { is_data ? data : 0, actor };
        for (int k = 0; k < 2; k++)
        {
            if (!objs[k] || g_off_children < 0 || nlisted >= 24) continue;
            if (k == 1 && strcmp(ac, "RAbility")) continue;   /* of the actors, only abilities */
            int seen = 0; for (int i = 0; i < nlisted; i++) if (!strcmp(listed[i], kinds[k])) seen = 1;
            if (seen) continue;
            snprintf(listed[nlisted++], 64, "%s", kinds[k]);
            list_fields(objs[k], k ? "the ability" : "the event data");
        }
    }
    /* A disable's event data only names the minion (DisabledMob). Who did it and how: the minion's last
       hit, as for kills (LastDamageSource {Useable, FireMode}, else LastDamager), and which debuffs it
       has now. Counted as Disable_<item>_m<mode> and DisableSt_<debuff> (Frozen, Stun, ...). */
    if (id == ESN_MOB_DISABLED)
    {
        if (g_off_lastsrc < 0) g_off_lastsrc = find_prop(actor, L"LastDamageSource");
        if (g_off_lastdmg < 0) g_off_lastdmg = find_prop(actor, L"LastDamager");
        void *item = g_off_lastsrc > 0 ? *(void **)((uint8_t *)actor + g_off_lastsrc) : 0;
        int fm = g_off_lastsrc > 0 ? ((uint8_t *)actor + g_off_lastsrc)[0x10] : 0;
        void *src = g_off_lastdmg > 0 ? *(void **)((uint8_t *)actor + g_off_lastdmg) : 0;
        if (item && !looks_like_object((uint64_t)(uintptr_t)item)) item = 0;
        if (src && !looks_like_object((uint64_t)(uintptr_t)src)) src = 0;
        int who = item ? owner_pri(item, pri, sizeof pri) : 0;
        if (!who && src) who = owner_pri(src, pri, sizeof pri);
        int deb = victim_debuffs(actor);
        char in[64] = "-", sn[64] = "-";
        if (item) { arch_name(item, in, sizeof in); if (!strcmp(in, "-")) class_name(item, in, sizeof in); }
        if (src) class_name(src, sn, sizeof sn);
        /* nobody's hit on it (Gabriella's Mesmerize on a fresh minion does no damage): the player who
           used an ability or item within the last second, the latest */
        if (!who)
        {
            ULONGLONG now = GetTickCount64(), best = 0;
            for (int i = 0; i < 16; i++)
                if (g_uses[i].at && now - g_uses[i].at <= BURST_MS && g_uses[i].at > best) { best = g_uses[i].at; snprintf(pri, sizeof pri, "%s", g_uses[i].pri); who = 1; }
        }
        if (logged[id]++ < 10) logf_("event 38: %s disabled, last hit %s_m%d (by %s), debuffs %d, player %s", ac, in, fm, sn, deb, pri);
        if (!who) return;
        burst_disable(pri);
        char k[120];
        if (item) { snprintf(k, sizeof k, "Disable_%s_m%d", in, fm); stat_count(pri, k, 1); }
        static const char *dn_[12] = { "Stun", "Slow", "DOT", "TrapDisable", "Mesmerize", "Root", "Knockback", "Armor", "Damage", "Ability", "Frozen", "Burning" };
        char with[80]; if (item) snprintf(with, sizeof with, "%s_m%d", in, fm); else snprintf(with, sizeof with, "None");
        for (int bit = 0; deb > 0 && bit < 12; bit++) if (deb & (1 << bit))
        {
            snprintf(k, sizeof k, "DisableSt_%s", dn_[bit]); stat_count(pri, k, 1);
            /* ... and with what: an item and fire mode, or None (an ability that doesn't damage, like Flash Freeze) */
            snprintf(k, sizeof k, "DisableSt_%s_with_%s", dn_[bit], with); stat_count(pri, k, 1);
        }
        return;
    }
    /* REventDataGuardianPlaced: PlayerPlacerPRI@0x60, PlacedGuardian@0x68, GuardianZone@0x70, IsAtHome@0x78 */
    if (id == ESN_GUARDIAN_PLACED && is_data)
    {
        void *placer = *(void **)((uint8_t *)data + 0x60);
        if (!placer || !looks_like_object((uint64_t)(uintptr_t)placer)) return;
        obj_name(placer, pri, sizeof pri);
        if (strncmp(pri, "RPlayerReplicationInfo_", 23)) return;
        int home = ((uint8_t *)data)[0x78] & 1;
        if (logged[id]++ < 8) logf_("event 61: guardian placed by %s, at home %d", pri, home);
        stat_count(pri, "GuardiansPlaced", 1);
        if (home) stat_count(pri, "GuardiansAtHome", 1);
        return;
    }
    /* whose: from the actor (an item, a totem, a player info), else the event data */
    int mine = 0;
    if (id != ESN_MOB_DISABLED) mine = owner_pri(actor, pri, sizeof pri);
    if (!mine && (is_data || strstr(dc, "Pawn") || strstr(dc, "Controller") || strstr(dc, "ReplicationInfo"))) mine = owner_pri(data, pri, sizeof pri);
    /* a rift point saved names its player as SourcePRI (REventDataRiftPointSaved) */
    if (id == ESN_RIFT_POINT_SAVED && is_data)
    {
        int o = find_prop(data, L"SourcePRI");
        void *r = o > 0 ? *(void **)((uint8_t *)data + o) : 0;
        if (r && looks_like_object((uint64_t)(uintptr_t)r)) { obj_name(r, pri, sizeof pri); mine = !strncmp(pri, "RPlayerReplicationInfo_", 23); }
    }
    if (logged[id]++ < 8) logf_("event %d: %s (%s), data %s (%s), player %s", id, ac, aa, dn, dc, pri);
    if (!mine) return;
    const char *what = strcmp(aa, "-") ? aa : ac;
    char k[120];
    switch (id)
    {
    case ESN_USEABLE_FIRED:
        snprintf(k, sizeof k, "Use_%s", what); stat_count(pri, k, 1);
        if (strncmp(what, "RItemTrap", 9) && strncmp(what, "Weapon_", 7)) burst_use(pri, what);   /* abilities */
        if (strncmp(what, "RItemTrap", 9) && strncmp(what, "Weapon_", 7)) move_watch_start(actor, what);
        if (is_data) { snprintf(k, sizeof k, "Use_%s_m%d", what, ((uint8_t *)data)[0x70]); stat_count(pri, k, 1); }   /* FireMode at 0x70 */
        break;
    case ESN_TOTEM_SPAWNED: snprintf(k, sizeof k, "Spawn_%s", what); stat_count(pri, k, 1); break;
    case ESN_MOB_DISABLED: break;   /* counted above, from the minion's last hit */
    case ESN_RIFT_POINT_SAVED: stat_count(pri, "RiftPointsSaved", 1); break;
    case ESN_TRAP_FORCE_TRIGGERED: stat_count(pri, "TrapsForced", 1); snprintf(k, sizeof k, "TrapForced_%s", what); stat_count(pri, k, 1); break;
    case ESN_PASSIVE_STACKS: stat_count(pri, "PassiveStackChanges", 1); break;
    case ESN_GUARDIAN_PLACED: snprintf(k, sizeof k, "GuardianPlaced_%s", what); stat_count(pri, k, 1); stat_count(pri, "GuardiansPlaced", 1); break;   /* (handled above) */
    case ESN_PORTAL_SPAWNED: snprintf(k, sizeof k, "PortalSpawned_%s", what); stat_count(pri, k, 1); break;
    case ESN_PORTAL_DESTROYED: snprintf(k, sizeof k, "PortalDestroyed_%s", what); stat_count(pri, k, 1); stat_count(pri, "PortalsDestroyed", 1); break;
    case ESN_STEALTH_CHANGED:
    {
        /* each change flips stealth: the first goes in, the next comes out (timed like Unchained) */
        static struct { char pri[48]; ULONGLONG since; } st[8];
        int slot = -1, free_ = -1;
        for (int i = 0; i < 8; i++) { if (!strcmp(st[i].pri, pri)) slot = i; else if (!st[i].pri[0] && free_ < 0) free_ = i; }
        if (slot < 0 && free_ >= 0) { slot = free_; snprintf(st[slot].pri, sizeof st[0].pri, "%s", pri); st[slot].since = 0; }
        if (slot < 0) break;
        if (!st[slot].since) st[slot].since = GetTickCount64();
        else { stat_count(pri, "StealthSeconds", (int)((GetTickCount64() - st[slot].since) / 1000)); st[slot].since = 0; }
        stat_count(pri, "StealthChanges", 1);
        break;
    }
    case ESN_UNCHAINED_START:
    case ESN_UNCHAINED_END:
    {
        int slot = -1, free_ = -1;
        for (int i = 0; i < 8; i++) { if (!strcmp(unch[i].pri, pri)) slot = i; else if (!unch[i].pri[0] && free_ < 0) free_ = i; }
        if (id == ESN_UNCHAINED_START)
        {
            if (slot < 0) slot = free_;
            if (slot >= 0) { snprintf(unch[slot].pri, sizeof unch[0].pri, "%s", pri); unch[slot].since = GetTickCount64(); }
        }
        else if (slot >= 0 && unch[slot].since)
        {
            stat_count(pri, "UnchainedSeconds", (int)((GetTickCount64() - unch[slot].since) / 1000));
            unch[slot].since = 0;
        }
        break;
    }
    }
}

/* A minion was hit (ESN_MobDamaged 35, ESN_MobTakeDamage 36; these come often, so this is kept
   light). Who and how, from the minion's last hit as for kills and disables: counted as
   Hit_<item>_m<mode> (35) and Hurt_<item>_m<mode> (36). The event data's fields are listed once,
   for the damage amount later. Item -> player is cached. */
static void on_mob_hit(uint8_t id, void *actor, void *data)
{
    static struct { void *item; char pri[48]; int mine; } cache[32];
    static int nc, logged;
    if (g_stats_written || id != ESN_MOB_DAMAGED) return;   /* 36 (MobTakeDamage) comes with every 35 */
    /* REventDataMobDamaged: Damage@0x68, DamageInstigator@0x6c, dmgType@0x74, DamageCauser@0x7c,
       DamageCauserWeapon@0x84 (interface: object, then its interface table), DamageCauserFireMode@0x94 */
    if (!data || !looks_like_object((uint64_t)(uintptr_t)data)) return;
    uint8_t *d = (uint8_t *)data;
    void *item = *(void **)(d + 0x84);
    int fm = d[0x94];
    int32_t di = *(int32_t *)(d + 0x68); float df = *(float *)(d + 0x68);
    double dmg = (di >= 0 && di < 1000000) ? di : (df >= 0 && df < 1e7f ? df : 0);
    if (!item || !looks_like_object((uint64_t)(uintptr_t)item)) return;
    int c = -1;
    for (int i = 0; i < nc; i++) if (cache[i].item == item) { c = i; break; }
    if (c < 0)
    {
        c = nc < 32 ? nc++ : (int)(((uintptr_t)item >> 4) % 32);
        cache[c].item = item;
        cache[c].mine = owner_pri(item, cache[c].pri, sizeof cache[c].pri);
        if (!cache[c].mine)
        {
            void *inst = *(void **)(d + 0x6c);
            if (inst && looks_like_object((uint64_t)(uintptr_t)inst)) cache[c].mine = owner_pri(inst, cache[c].pri, sizeof cache[c].pri);
        }
    }
    char in[64]; arch_name(item, in, sizeof in); if (!strcmp(in, "-")) class_name(item, in, sizeof in);
    if (logged++ < 8) { char ac[64]; class_name(actor, ac, sizeof ac); logf_("hit: %s by %s_m%d, damage %d / %.2f, player %s", ac, in, fm, di, df, cache[c].pri); }
    if (!cache[c].mine) return;
    char k[120]; snprintf(k, sizeof k, "Hit_%s_m%d", in, fm); stat_count(cache[c].pri, k, 1);
    if (dmg > 0)
    {
        snprintf(k, sizeof k, "Dmg_%s_m%d", in, fm); stat_count(cache[c].pri, k, (int)(dmg + 0.5));
        snprintf(k, sizeof k, "PeakHit_%s_m%d", in, fm); stat_max(cache[c].pri, k, (int)(dmg + 0.5));   /* the biggest single hit */
    }
}

static void kill_count(const char *key)
{
    g_kill_total++;
    for (int i = 0; i < g_nkills; i++) if (!strcmp(g_kills[i].key, key)) { g_kills[i].n++; return; }
    if (g_nkills >= MAX_KILL_KEYS) { g_kill_dropped++; return; }
    snprintf(g_kills[g_nkills].key, sizeof g_kills[0].key, "%s", key);
    g_kills[g_nkills++].n = 1;
}

/* The enemy's debuffs when it died, as the game's own condition RActionConditionActionDebuffTypeIsRunning
 * checks them (its Evaluate, 0x140d1e170): the target's actions interface (class cached at 0x2698900,
 * UObject::GetInterfaceAddress 0x1400e28a0), its actions component (interface slot +0x20), and
 * IsDebuffTypeRunning(mask) (component slot +0x3b8). Debuff bits: 1 stun, 2 slow, 4 damage over time,
 * 8 trap disable, 16 mesmerize, 32 root, 64 knockback, 128 armor, 256 damage, 512 ability,
 * 1024 frozen, 2048 burning. -1 if the game hasn't made the check yet (class not cached). */
#define RVA_DEBUFF_IFACE_CLASS 0x2698900
#define RVA_GET_INTERFACE      0xe28a0
typedef void *(*get_iface_t)(void *obj, void *cls);
typedef void *(*vcall0_t)(void *self);
typedef int (*is_debuff_t)(void *comp, int mask);
static int victim_debuffs(void *pawn)
{
    void *cls = *(void **)(g_base + RVA_DEBUFF_IFACE_CLASS);
    if (!cls) return -1;
    void *iface = ((get_iface_t)(g_base + RVA_GET_INTERFACE))(pawn, cls);
    if (!iface) return 0;
    void *comp = ((vcall0_t)(*(void ***)iface)[0x20 / 8])(iface);
    if (!comp) return 0;
    is_debuff_t running = (is_debuff_t)(*(void ***)comp)[0x3b8 / 8];
    int m = 0;
    for (int b = 1; b <= 2048; b <<= 1) if (running(comp, b)) m |= b;
    return m;
}

static void on_kill_earned(void *pawn, void *killed, void *kpawn, void *dmg)
{
    if (pawn && kpawn && !g_stats_written)
    {
        if (g_off_pri < 0) g_off_pri = find_prop(pawn, L"PlayerReplicationInfo");
        if (g_off_lastdmg < 0) g_off_lastdmg = find_prop(kpawn, L"LastDamager");
        void *pri = g_off_pri > 0 ? *(void **)((uint8_t *)pawn + g_off_pri) : 0;
        void *src = g_off_lastdmg > 0 ? *(void **)((uint8_t *)kpawn + g_off_lastdmg) : 0;
        char a[64], b[64], c[64], d[64], e[64], g[64], key[400];
        obj_name(pri, a, sizeof a); class_name(kpawn, b, sizeof b); arch_name(kpawn, c, sizeof c);
        obj_name(dmg, d, sizeof d); class_name(src, e, sizeof e); arch_name(src, g, sizeof g);
        /* Which of the killer's items (weapon or ability) and fire mode (0 left, 1 right click) dealt
           the killing hit: the victim's LastDamageSource {RInterface_Useable Useable; byte FireMode},
           set by TakeDamage and the damage actions and cleared after, so still set while Died runs. */
        if (g_off_lastsrc < 0) g_off_lastsrc = find_prop(kpawn, L"LastDamageSource");
        char w[80] = "-";
        if (g_off_lastsrc > 0)
        {
            uint8_t *ls = (uint8_t *)kpawn + g_off_lastsrc;
            void *item = *(void **)ls;
            if (item)
            {
                char nm[64]; arch_name(item, nm, sizeof nm);
                if (!strcmp(nm, "-")) class_name(item, nm, sizeof nm);
                snprintf(w, sizeof w, "%s_m%d", nm, ls[0x10]);
            }
        }
        snprintf(key, sizeof key, "%s|%s|%s|%s|%s|%s|%d|%s", a, b, c, d, e, g, victim_debuffs(kpawn), w);
        kill_count(key);
        if (!strncmp(a, "RPlayerReplicationInfo_", 23)) burst_kill(a, w);
        /* killed in the air (Physics == PHYS_Falling): KillAir and KillAir_<item>_m<mode> */
        static int off_phys = -2;
        if (off_phys == -2) off_phys = find_prop(kpawn, L"Physics");
        if (off_phys > 0 && ((uint8_t *)kpawn)[off_phys] == 2 && !strncmp(a, "RPlayerReplicationInfo_", 23))
        {
            stat_count(a, "KillAir", 1);
            if (strcmp(w, "-")) { char ka[120]; snprintf(ka, sizeof ka, "KillAir_%s", w); stat_count(a, ka, 1); }
        }
    }
    g_oke_orig(pawn, killed, kpawn, dmg);
}

static void kills_setup(void *gri)
{
    static int done;
    if (done) return;
    done = 1;
    uint8_t *info = *(uint8_t **)((uint8_t *)gri + OFF_ACTOR_WORLDINFO);
    if (!info || info[OFF_WORLDINFO_NET_MODE] == 3) return;   /* the server counts the kills */

    name_layout();
    g_off_name = find_prop(gri, L"Name");
    g_off_arch = find_prop(gri, L"ObjectArchetype");
    char check[64]; obj_name(gri, check, sizeof check);
    logf_("kills: names +%#x%s, Name %#x, Archetype %#x, the game info reads as \"%s\"",
          g_name_off, g_name_wide ? " wide" : "", g_off_name, g_off_arch, check);
    if (g_name_off < 0 || g_off_name < 0 || strncmp(check, "RGameReplicationInfo", 20))
    { logf_("kills: names not readable, kills are not counted"); return; }

    void **slot = (void **)(g_base + RVA_PAWN_PLAYER_VTABLE + VT_PAWN_ON_KILL_EARNED);
    uintptr_t cur = (uintptr_t)*slot;
    if (cur < g_base || cur > g_base + 0x2000000) { logf_("kills: OnKillEarned slot holds %p, not hooked", (void *)cur); return; }
    g_oke_orig = (on_kill_earned_t)cur;
    void *mine = (void *)&on_kill_earned;
    if (!write_code((uintptr_t)slot, &mine, sizeof mine)) { g_oke_orig = 0; logf_("kills: could not hook OnKillEarned"); return; }
    logf_("kills: counting (OnKillEarned was %p)", (void *)cur);
}

static void save_walk_file(void);
static void kills_write(void *glog)
{
    save_walk_file();
    logf_t logf = (logf_t)(g_base + RVA_LOGF);
    for (int i = 0; g_oke_orig && i < g_nkills; i++)
    {
        wchar_t line[340];
        swprintf(line, 340, L"OMDU-KILL %hs = %d", g_kills[i].key, g_kills[i].n);
        logf(glog, L"%s", line);
    }
    logf_("kills: %d counted in %d groups%s", g_kill_total, g_nkills, g_kill_dropped ? " (some groups dropped)" : "");
    for (int i = 0; i < g_nstatkv; i++)
    {
        wchar_t line[260];
        swprintf(line, 260, L"OMDU-STAT %hs = %d", g_statkv[i].key, g_statkv[i].n);
        logf(glog, L"%s", line);
    }
    if (g_nstatkv) logf_("stats: %d other counters written", g_nstatkv);
}

/* ---- Test bots (the server's "bots" command writes DebugBotPlayerIDs, and the game spawns them).
 * RBotController only adds a hero's behaviours (attacks, abilities, traps: InitializeGeneralBotResponsive
 * Behaviors) when it possesses a pawn while the game is in progress (CurGameState 2); our bots are made
 * before the first wave, so they'd only run the default "walk to the front" behaviour. Once the game is
 * in progress, this does that call for every bot that hasn't had it. A bot that dies and respawns gets
 * it from the game itself. */
static void *g_bot_gri;
static int g_off_gamestate = -1, g_off_ctrl_pawn = -1, g_bot_logged;
static void *g_bot_done[8];
static int g_bot_trap_tick[8], g_trap_tries[8], g_trap_fails[8][16], g_type_placed[8][16], g_bot_last_wave_was_set;

/* Sabotage: the game deals cards ("Rolling consumables") only to human players, so bots never send
 * anything. Each round (GRI.WaveCount changes) the hook deals each bot six cards from the match's card
 * list (omdu_sabotage.txt) and picks two of them, through the same PRI functions the game's picker
 * ends in (SetRolledConsumables, SetPickedConsumables). */
static char g_bot_cards[128][64];
static int g_bot_ncards, g_off_wavecount = -1, g_bot_last_wave = -1;

static void bots_setup(void *gri)
{
    uint8_t *info = *(uint8_t **)((uint8_t *)gri + OFF_ACTOR_WORLDINFO);
    if (!info || info[OFF_WORLDINFO_NET_MODE] == 3) return;   /* bots run where the game runs */
    g_off_gamestate = find_prop(gri, L"CurGameState");
    g_off_wavecount = find_prop(gri, L"WaveCount");
    if (g_off_gamestate > 0) g_bot_gri = gri;
    FILE *f = fopen(g_sab_file, "r");
    if (!f) return;
    char line[128];
    int first = 1;
    while (fgets(line, sizeof line, f) && g_bot_ncards < 128)
    {
        line[strcspn(line, "\r\n")] = 0;
        if (first) { first = 0; if (strncmp(line, "OMDUSab", 7)) break; continue; }   /* not a Sabotage match */
        if (line[0] && line[0] != '#') snprintf(g_bot_cards[g_bot_ncards++], 64, "%s", line);
    }
    fclose(f);
}

static int fn_parm_off(void *fn, const wchar_t *name)
{
    void *prop = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, fn, name, 0);
    return prop ? *(int32_t *)((uint8_t *)prop + 0x8c) : -1;
}

/* Rifts on the map: which are warcamps (where waves come from) and which is the team's rift. */
static int read_bool(void *obj, const wchar_t *name);
/* The game's mercenary bosses (the iMages, Humanimage and the like, sent in by waves) are
   RBotControllers too, flagged BossBot. They are not our test bots: setting them up as ours (hero
   behaviours, coin, traps) crashed the game a few seconds after they spawned. */
static int is_boss_bot(void *bot) { return bot && read_bool(bot, L"BossBot") == 1; }
static void *g_rifts[16]; static int g_nrifts = -1, g_rift_wc[16]; static float g_rift_loc[16][3];
static void scan_rifts(void)
{
    if (g_nrifts >= 0) return;
    g_nrifts = 0;
    int off_loc = -1;
    static const wchar_t *kinds[] = { L"RRift", L"RRiftDynamic", L"RRiftDefensive" };
    for (int q = 0; q < 3 * 32 && g_nrifts < 16; q++)
    {
        int i = q % 32;
        wchar_t nm[40]; swprintf(nm, 40, L"%ls_%d", kinds[q / 32], i);
        void *r = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
        if (!r) continue;
        if (off_loc < 0) off_loc = find_prop(r, L"Location");
        float *loc = off_loc > 0 ? (float *)((uint8_t *)r + off_loc) : 0;
        g_rifts[g_nrifts] = r; g_rift_wc[g_nrifts] = read_bool(r, L"IsWarcamp") == 1;
        if (loc) memcpy(g_rift_loc[g_nrifts], loc, 12);
        logf_("bots: %ls is a %s at %.0f %.0f %.0f", nm, g_rift_wc[g_nrifts] ? "warcamp" : "rift", loc ? loc[0] : 0, loc ? loc[1] : 0, loc ? loc[2] : 0);
        g_nrifts++;
    }
}

/* A wave card's RAEDataSpawnWave: card (RConsumable) -> AbilityActions[] (RActionData) -> Effects[]. */
static void *action_spawn_wave(void *act)
{
    int o_fx = act ? find_prop(act, L"Effects") : -1;
    if (o_fx < 0) return 0;
    TArray *fx = (TArray *)((uint8_t *)act + o_fx);
    for (int k = 0; k < fx->num && fx->data; k++)
    {
        void *e = ((void **)fx->data)[k];
        char cn[64]; class_name(e, cn, sizeof cn);
        if (!strcmp(cn, "RAEDataSpawnWave")) return e;
    }
    return 0;
}

static void *card_spawn_wave_data(const wchar_t *card)
{
    static int logged;
    void *c = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, card, 0);
    int n_acts = -1;
    if (c)
    {
        int o_acts = find_prop(c, L"AbilityActions");
        if (o_acts >= 0)
        {
            TArray *acts = (TArray *)((uint8_t *)c + o_acts);
            n_acts = acts->num;
            for (int i = 0; i < acts->num && acts->data; i++) { void *e = action_spawn_wave(((void **)acts->data)[i]); if (e) return e; }
        }
    }
    /* The card's action is <package>.<card name>_Action (ShieldTroll_Med.ShieldTroll_Med_Action,
       inf_bulgod_regular.Bulgod_Regular_Action). */
    wchar_t path[128]; swprintf(path, 128, L"%ls_Action", card);
    void *act = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, path, 0);
    void *e = action_spawn_wave(act);
    if (!e && logged++ < 4) logf_("bots: %ls: card %p with %d actions, %ls %p", card, c, n_acts, path, act);
    return e;
}

/* The other team's bots "send" waves: each round, this server spawns n random wave cards from the
   match's card list (n from omdu_botwaves_<port>.txt, written by the server: the other team's bot
   count), the way a card that arrives from the other server is handled (RAEInstSpawnWave.SendWave):
   the card's action <pkg>.<pkg>_Action holds a RAEDataSpawnWave whose waveClass goes to
   RRift.ForceSpawnWave on one of this map's warcamps. Spell cards are left out. */
static char g_botwaves_file[MAX_PATH];
static int g_botwaves = -1;

static int read_bool(void *obj, const wchar_t *name);
static void write_bool(void *obj, const wchar_t *name, int v);
static void sample_minions(void);
static void spots_from_walk(void);
/* Returns 0 while no warcamp is open (the waves wait, as RAEInstSpawnWave.SendWave does), else 1. */
/* What a card costs the bots, in points by its size: Small 1, Med 2, All-Star 3, boss (_Regular) 4.
   The game has no per-card price in a match (HeadToHeadSelectCost is the draft price, set on bosses
   only); each card is used once a match (UsageLimit 1), so the bots don't repeat cards either. */
static char g_card_used[128];
static int card_cost(int k)
{
    const char *c = g_bot_cards[k];
    return strstr(c, "_Regular") ? 4 : strstr(c, "_AllStar") ? 3 : strstr(c, "_Small") ? 1 : 2;
}
/* Each round the other team's bots get (2 + round) points of cards each: ~2 small cards in round 1, ~4-5 by round 6. */
static int g_card_budget, g_card_max = 2;
static void bot_card_budget(int wave)
{
    int bots = (g_botwaves + 1) / 2;
    g_card_budget = (2 + (wave > 0 ? wave : 1)) * (bots > 0 ? bots : 1);
    g_card_max = 1 + (wave > 0 ? wave : 1);   /* round 1: Small and Med only, All-Stars from round 2, bosses from 3 */
    int left = 0; for (int k = 0; k < g_bot_ncards; k++) if (!g_card_used[k] && _strnicmp(g_bot_cards[k], "Spell_", 6)) left++;
    if (left < 6) memset(g_card_used, 0, sizeof g_card_used);   /* nearly all used: the deck comes round again */
    logf_("bots: round %d, the other team's %d bot(s) have %d points of cards (%d cards unused)", wave, bots, g_card_budget, left);
}

static int spawn_bot_waves(int wave, int count)
{
    if (g_botwaves < 0)
    {
        g_botwaves = 0;
        FILE *f = fopen(g_botwaves_file, "r");
        if (f) { if (fscanf(f, "%d", &g_botwaves) != 1) g_botwaves = 0; fclose(f); }
        if (g_botwaves > 0) logf_("bots: the other team's bots send %d wave card(s) a round", g_botwaves);
    }
    if (g_botwaves <= 0 || g_bot_ncards < 1) return 1;
    scan_rifts();
    void *rifts[16]; int nr = 0;
    for (int i = 0; i < g_nrifts; i++)
    {
        if (!g_rift_wc[i]) continue;
        /* open (RWarcampOpenState 3 or 4) and past its initial spawn delay, like SendWave */
        void *os = find_func(g_rifts[i], L"DetermineOpenState");
        int state = -1;
        if (os) { uint8_t q[16] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_rifts[i], os, q, 0); int o = fn_parm_off(os, L"ReturnValue"); if (o >= 0) state = q[o]; }
        if (state != 3 && state != 4) continue;
        if (read_bool(g_rifts[i], L"InitialSpawnDelayActive") == 1) continue;
        rifts[nr++] = g_rifts[i];
    }
    if (!nr) return 0;   /* none open yet: try again next second */
    for (int k = 0, tries = 0; k < count && tries < 40; tries++)
    {
        int ck = rand() % g_bot_ncards;
        const char *card = g_bot_cards[ck];
        if (!_strnicmp(card, "Spell_", 6)) continue;
        if (g_card_used[ck]) continue;
        int cost = card_cost(ck);
        if (cost > g_card_budget || cost > g_card_max) { if (tries > 30) return 1; continue; }   /* can't afford: the slot goes unused */
        wchar_t path[96]; swprintf(path, 96, L"%hs", card);
        void *data = card_spawn_wave_data(path);
        if (!data) { if (tries < 6) logf_("bots: %ls has no spawn-wave effect", path); continue; }
        int o_wc = find_prop(data, L"waveClass"), o_seg = find_prop(data, L"TargetSegment");
        void *wc = o_wc > 0 ? *(void **)((uint8_t *)data + o_wc) : 0;
        if (!wc) { if (tries < 6) logf_("bots: %ls has no waveClass (prop %d)", path, o_wc); continue; }
        void *rift = rifts[rand() % nr];
        void *fn = find_func(rift, L"ForceSpawnWave");
        if (!fn) { logf_("bots: no ForceSpawnWave"); return 1; }
        int p_wc = fn_parm_off(fn, L"waveClass"), p_lvl = fn_parm_off(fn, L"cardLevel"), p_seg = fn_parm_off(fn, L"extraSegment"),
            p_pid = fn_parm_off(fn, L"remotePlayerID"), p_cid = fn_parm_off(fn, L"RemoteConsumableID");
        if (p_wc < 0 || p_lvl < 0) { logf_("bots: ForceSpawnWave parameters not found"); return 1; }
        uint8_t parms[256] = {0};
        *(void **)(parms + p_wc) = wc; *(int32_t *)(parms + p_lvl) = 0;
        if (p_seg >= 0 && o_seg > 0) *(void **)(parms + p_seg) = *(void **)((uint8_t *)data + o_seg);
        if (p_pid >= 0) parms[p_pid] = 255;
        if (p_cid >= 0) parms[p_cid] = 255;
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(rift, fn, parms, 0);
        char rn[64]; obj_name(rift, rn, sizeof rn);
        g_card_budget -= cost; g_card_used[ck] = 1;
        logf_("bots: wave %d, the other team sends %s (cost %d, %d left, from %s)", wave, card, cost, g_card_budget, rn);
        k++;
    }
    return 1;
}

/* Bots earn no kill coin (they hardly kill), so they get coin to build with: 1500 at the start and
   600 + 150 x round each round, through RPlayerReplicationInfo.AdjustCoin(Delta). */
static void bot_give_coin(void *bot, int amount)
{
    int off = find_prop(bot, L"PlayerReplicationInfo");
    void *pri = off > 0 ? *(void **)((uint8_t *)bot + off) : 0;
    void *fn = pri ? find_func(pri, L"AdjustCoin") : 0;
    if (!fn) { logf_("bots: no AdjustCoin"); return; }
    uint8_t q[32] = {0};
    *(int32_t *)(q + (fn_parm_off(fn, L"Delta") >= 0 ? fn_parm_off(fn, L"Delta") : 0)) = amount;
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pri, fn, q, 0);
}

/* The bot difficulty the server asked for (omdu_botskill.txt, the "bots" command's last number, 0-9):
   it sets the bots' build coin, x (0.5 + 0.5 x difficulty): 0 half, 1 normal, 2 x1.5, 3 double ... */
static int bot_skill(void)
{
    static int skill = -2;
    if (skill != -2) return skill;
    char sf[MAX_PATH]; snprintf(sf, sizeof sf, "%s", g_sab_file); char *sl = strrchr(sf, '\\');
    if (sl) snprintf(sl, sf + sizeof sf - sl, "\\omdu_botskill.txt");
    FILE *f = fopen(sf, "r"); skill = 1;
    if (f) { if (fscanf(f, "%d", &skill) != 1 || skill < 0 || skill > 9) skill = 1; fclose(f); }
    logf_("bots: difficulty %d, build coin x%.1f", skill, 0.5f + 0.5f * skill);
    return skill;
}
static void bot_place_trap(int i, void *bot, void *pawn);
static void build_dump(int wave);
static void lane_seen(int l, void *lane, int wave);
static void bot_place_guardian(int i, void *bot);
static int bot_fight(int i, void *bot, void *pawn);
static int g_bot_on_break = -1;
/* minions walking the lanes right now (RLane.Minions of every lane) */
static int lane_minions(void)
{
    int minions = 0;
    for (int l = 0; l < 16; l++)
    {
        wchar_t ln[24]; swprintf(ln, 24, L"RLane_%d", l);
        void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, ln, 0);
        int om = lane ? find_prop(lane, L"Minions") : -1;
        if (om > 0) minions += ((TArray *)((uint8_t *)lane + om))->num;
    }
    return minions;
}
static void leak_report(void);
static void trail_sample(int wave);
static void bots_check(void)
{
    static ULONGLONG next;
    if (!g_bot_gri || g_stats_written) return;
    ULONGLONG now = GetTickCount64();
    if (now < next) return;
    next = now + 1000;
    if (((uint8_t *)g_bot_gri)[g_off_gamestate] != 2) return;
    int wave = g_off_wavecount > 0 ? *(int32_t *)((uint8_t *)g_bot_gri + g_off_wavecount) : -1;
    /* The other team's bot waves come ~40 s into each round (a human uses cards during the wave);
       the round counter only moves at a round's end. */
    static ULONGLONG spawn_at;
    int round_coin = 0;
    if (wave != g_bot_last_wave)
    {
        spawn_at = now + 15000;   /* then as soon as a warcamp is open */
        round_coin = (int)((g_bot_last_wave < 0 ? 6000 : 2000 + 500 * wave) * (0.5f + 0.5f * bot_skill()));   /* bots hardly earn kill coin: enough to fill the kill zone */
        for (int i = 0; i < 8; i++) { g_trap_tries[i] = 0; memset(g_trap_fails[i], 0, sizeof g_trap_fails[i]); memset(g_type_placed[i], 0, sizeof g_type_placed[i]); }
    }
    g_bot_last_wave = wave;
    /* not during a build phase (GRI.mOnGoBreak): ~8 s into the wave itself, like a played card */
    static ULONGLONG wave_since;
    int on_break = read_bool(g_bot_gri, L"mOnGoBreak");
    {
        static int lw = -2, lb = -2;
        if (wave != lw || on_break != lb) { logf_("match: wave %d, %s", wave, on_break == 1 ? "build break" : "fighting"); lw = wave; lb = on_break; }
    }
    g_bot_on_break = on_break;
    /* the clock starts once the wave's own minions are out (the door is down): the build phase
       can end some seconds before the door opens */
    if (on_break == 1) wave_since = 0; else if (!wave_since && lane_minions() > 0) wave_since = now;
    if (on_break != 1) sample_minions();
    if (round_coin && g_bot_last_wave_was_set) spots_from_walk();
    g_bot_last_wave_was_set = 1;
    /* each of this round's bot cards at its own moment, 8-60 s into the wave */
    static ULONGLONG card_at[16]; static int ncard_at;
    if (spawn_at && on_break != 1 && wave_since && now >= wave_since + 8000)
    {
        spawn_at = 0;
        if (g_botwaves < 0) spawn_bot_waves(wave + 1, 0);   /* reads how many */
        bot_card_budget(wave);
        ncard_at = g_botwaves > 0 ? (g_card_budget > 16 ? 16 : g_card_budget) : 0;   /* at most one card a point */
        for (int k = 0; k < ncard_at; k++) card_at[k] = now + (ULONGLONG)(rand() % 52000);
    }
    for (int k = 0; k < ncard_at; k++)
    {
        if (!card_at[k] || now < card_at[k] || on_break == 1) continue;
        if (g_bot_ncards < 1 || spawn_bot_waves(wave + 1, 1) || now > card_at[k] + 60000) card_at[k] = 0;   /* sent, or gave up */
    }
    /* A match server with only bots (the autotest): the game ends a build break once everyone is ready,
       and the bots count as ready from the start, so wave 1 came at once with nothing built (run 1:
       lost in a minute). Here the bots are kept "not ready", so every break runs its full time (150 s
       before wave 1, 30 s after each), as with players who don't press ready. */
    {
        static int bots_only = -1;
        if (bots_only < 0) bots_only = wcsstr(GetCommandLineW(), L"PlayerReadyCount=0") != 0 && wcsstr(GetCommandLineW(), L"-omduautotest") != 0;   /* (the other team's bots-only server in a player's match readies as normal) */
        /* The game counts only RPlayerControllers when it checks whether everyone is ready (CheckGoReady,
           via AllPlayerPRIControllers), and a break with nobody ends at once. One stand-in player
           controller that never readies makes every break run its time. */
        static int stand_in;
        if (bots_only && !stand_in)
        {
            stand_in = 1;
            void *mgr = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RSingletonManager_0", 0);
            void *fn = mgr ? find_func(mgr, L"Spawn") : 0;
            void *cls = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RPlayerController", 0);
            int o_c = fn ? fn_parm_off(fn, L"SpawnClass") : -1, o_r = fn ? fn_parm_off(fn, L"ReturnValue") : -1;
            void *pc = 0;
            if (fn && cls && o_c >= 0 && o_r >= 0)
            {
                uint8_t q[256] = {0};
                *(void **)(q + o_c) = cls;
                ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mgr, fn, q, 0);
                pc = *(void **)(q + o_r);
            }
            char nm[64] = "-"; if (pc) obj_name(pc, nm, sizeof nm);
            logf_("autotest: stand-in player controller %s (spawn %p, class %p)", pc ? nm : "NOT spawned", fn, cls);
        }
        if (bots_only)
            for (int i = 0; i < 8; i++)
            {
                wchar_t nm[32]; swprintf(nm, 32, L"RBotController_%d", i);
                void *b2 = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
                if (is_boss_bot(b2)) continue;
                int o = b2 ? find_prop(b2, L"PlayerReplicationInfo") : -1;
                void *pri = o > 0 ? *(void **)((uint8_t *)b2 + o) : 0;
                if (!pri) continue;
                static int told;
                if (!told++) logf_("autotest: bots only here; bot %d's go-break ready was %d, kept not ready", i, read_bool(pri, L"mGoBreakReady"));
                write_bool(pri, L"mGoBreakReady", 0);
            }
    }
    {
        static ULONGLONG trail_at;
        if (on_break == 0 && now >= trail_at) { trail_at = now + 2000; trail_sample(wave); }
    }
    /* every rift point lost, with the time and the wave: the autotest's account of where a run went wrong */
    static int o_rp = -2;
    if (o_rp == -2 && g_bot_gri) o_rp = find_prop(g_bot_gri, L"RiftPoints");
    if (g_bot_gri && o_rp >= 0)
    {
        static int last_rift = -1;
        int rp = *(int32_t *)((uint8_t *)g_bot_gri + o_rp);
        if (rp != last_rift)
        {
            if (last_rift >= 0) { logf_("rift: %d left (was %d), wave %d, %s", rp, last_rift, wave, on_break ? "build break" : "fighting"); leak_report(); }
            last_rift = rp;
        }
    }
    static ULONGLONG status_at;
    if (now >= status_at)
    {
        status_at = now + 15000;
        int nb = 0, ready = 0, minions = 0;
        for (int l = 0; l < 16; l++)
        {
            wchar_t ln[24]; swprintf(ln, 24, L"RLane_%d", l);
            void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, ln, 0);
            int om = lane ? find_prop(lane, L"Minions") : -1;
            if (om > 0) minions += ((TArray *)((uint8_t *)lane + om))->num;
            if (om > 0 && ((TArray *)((uint8_t *)lane + om))->num > 0 && g_botwaves <= 0) lane_seen(l, lane, wave);   /* (not with the bots' cards: they spawn at any warcamp, a closed door's too) */
        }
        for (int i = 0; i < 8; i++)
        {
            wchar_t nm[32]; swprintf(nm, 32, L"RBotController_%d", i);
            void *b2 = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
            if (!b2 || is_boss_bot(b2)) continue;
            nb++;
            void *pw = g_off_ctrl_pawn > 0 ? *(void **)((uint8_t *)b2 + g_off_ctrl_pawn) : 0;
            if (pw && g_bot_done[i] == pw) ready++;
        }
        logf_("bots: status (port %s): wave %d, break %d, %d bots (%d set up), %d minions in the lanes, rifts %d",
              g_sab_file[0] ? strrchr(g_sab_file, '_') ? strrchr(g_sab_file, '_') + 1 : "?" : "-", wave, on_break, nb, ready, minions, g_nrifts);
        build_dump(wave);
    }
    for (int i = 0; i < 8; i++)
    {
        wchar_t nm[32]; swprintf(nm, 32, L"RBotController_%d", i);
        void *bot = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
        if (!bot) continue;
        if (is_boss_bot(bot)) { static int told; if (!told++) logf_("bots: %ls is one of the game's mercenary bosses, left alone", nm); continue; }
        if (round_coin) { bot_give_coin(bot, round_coin); logf_("bots: %ls gets %d coin (round %d)", nm, round_coin, wave + 1); }
        if (g_off_ctrl_pawn < 0) g_off_ctrl_pawn = find_prop(bot, L"Pawn");
        void *pawn = g_off_ctrl_pawn > 0 ? *(void **)((uint8_t *)bot + g_off_ctrl_pawn) : 0;
        if (!pawn) continue;
        if (g_bot_done[i] == pawn)
        {
            if (g_bot_trap_tick[i]++ % 3 == 0) bot_place_guardian(i, bot);
            if (bot_fight(i, bot, pawn)) continue;   /* minions in our base during a wave: fight */
            for (int t = 0; t < 3; t++) bot_place_trap(i, bot, pawn);
            continue;
        }
        g_bot_done[i] = pawn;
        void *fn = find_func(bot, L"InitializeGeneralBotResponsiveBehaviors");
        if (!fn) { if (g_bot_logged++ < 3) logf_("bots: no InitializeGeneralBotResponsiveBehaviors"); continue; }
        uint8_t parms[512] = {0};
        memcpy(parms, &pawn, sizeof pawn);
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, fn, parms, 0);
        logf_("bots: %ls got its hero behaviours", nm);
        /* Which skill the game gave it ([SpitfireGame.RServerManager] BotDifficulty picks an
           RBotDifficultySettings): whatever difficulty fields the controller has, logged once. */
        {
            static const wchar_t *dp[] = { L"DifficultySettings", L"BotDifficultySettings", L"mDifficultySettings", L"CurrentDifficultySettings",
                                           L"BotDifficulty", L"Difficulty", L"mDifficulty", L"Skill" };
            for (int k = 0; k < 8; k++)
            {
                int o = find_prop(bot, dp[k]);
                if (o < 0) continue;
                uint64_t raw = *(uint64_t *)((uint8_t *)bot + o);
                char on[64] = "-";
                if (k < 4) safe_obj_name(raw, on, sizeof on);
                logf_("bots: %ls %ls = %#llx (%d) %s", nm, dp[k], (unsigned long long)raw, (int)(uint32_t)raw, on);
                /* The difficulty the server asked for (omdu_botskill.txt): the player's own server
                   leaves BotDifficulty at 0 whatever the config says, so set it on the bot. */
                if (k == 4)
                {
                    char sf[MAX_PATH]; snprintf(sf, sizeof sf, "%s", g_sab_file); char *sl = strrchr(sf, '\\');
                    if (sl) snprintf(sl, sf + sizeof sf - sl, "\\omdu_botskill.txt");
                    FILE *f = fopen(sf, "r"); int want = -1;
                    if (f) { if (fscanf(f, "%d", &want) != 1) want = -1; fclose(f); }
                    /* the game has four skill levels (RBotDifficultySettings_0-3: easy to nightmare);
                       a higher number finds none, so above 3 only the coin and trap tiers go up */
                    if (want > 3) want = 3;
                    if (want >= 0 && want != (int)(uint32_t)raw)
                    {
                        *(int32_t *)((uint8_t *)bot + o) = want;
                        logf_("bots: %ls BotDifficulty set to %d", nm, want);
                    }
                }
            }
            /* The skill levels there are: RAIBlackboard.GetBotDifficultySettingsForStarLevel(n) for
               n = 0..6, asked once, of a real blackboard only (never the class default). */
            static int asked;
            void *bb = asked++ ? 0 : ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RAIBlackboard_0", 0);
            void *gf = bb ? find_func(bb, L"GetBotDifficultySettingsForStarLevel") : 0;
            if (asked == 1) logf_("bots: blackboard %p, GetBotDifficultySettingsForStarLevel %p", bb, gf);
            if (gf)
            {
                int p_ret = fn_parm_off(gf, L"ReturnValue"), p_lvl = -1;
                static const wchar_t *pn[] = { L"StarLevel", L"InStarLevel", L"inStarLevel", L"Level", L"Stars" };
                for (int k = 0; k < 5 && p_lvl < 0; k++) p_lvl = fn_parm_off(gf, pn[k]);
                if (p_lvl < 0 && p_ret != 0) p_lvl = 0;
                logf_("bots: difficulty lookup parms: level at %d, result at %d", p_lvl, p_ret);
                if (p_ret >= 0 && p_lvl >= 0 && p_ret < 96)
                    for (int lv = 0; lv <= 10; lv++)
                    {
                        uint8_t q[128] = {0};
                        *(int32_t *)(q + p_lvl) = lv;
                        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bb, gf, q, 0);
                        char dn[64]; safe_obj_name(*(uint64_t *)(q + p_ret), dn, sizeof dn);
                        logf_("bots: difficulty for star level %d: %s", lv, dn);
                    }
            }
        }
        /* defend: RBotRBRoleDefense claims a lane and fights its minions; the Siege attack role
           (RBotRBRoleOffense, march to the front) is switched off */
        {
            void *def = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, L"SpitfireGame.RBotRBRoleDefense", 0);
            void *off = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, L"SpitfireGame.RBotRBRoleOffense", 0);
            void *add = find_func(bot, L"InitializeResponsiveBehavior"), *dis = find_func(bot, L"DisableBotBehaviorsOfClassType");
            if (def && add) { uint8_t q[32] = {0}; *(void **)q = def; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, add, q, 0); }
            if (off && dis) { uint8_t q[32] = {0}; *(void **)q = off; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, dis, q, 0); }
            logf_("bots: %ls defends (defence role %p, attack role %p switched off)", nm, def, off);
        }
    }
}

/* ---- Bots place traps. The game's own trap behaviour (RBotRBPlaceTrap) only builds on Siege trap
 * grids, which Sabotage's maps don't have; it does hold each trap item (GetItem). So the hook picks
 * the spots: the lanes' path nodes (RLane.PathNodes, the minions' route) nearest this team's rift,
 * and has each bot place its traps there with RPawnPlayer.PlaceTrap(item, location), which checks the
 * spot and the coin and returns the trap or None. One try per bot every 2 s. */
typedef struct { float x, y, z; } vec3;
static vec3 g_spots[1200];
static int g_nspots = -1, g_spot_next[8], g_traps_placed[8], g_trap_rb_next[8];

static int load_walk_file(float (*pts)[3], int max);
static int spot_cmp_d(const void *a, const void *b) { float d = ((const float *)a)[3] - ((const float *)b)[3]; return d < 0 ? -1 : d > 0; }

static void find_spots(void)
{
    g_nspots = 0;
    scan_rifts();
    int ri = -1;
    for (int i = 0; i < g_nrifts; i++) if (!g_rift_wc[i]) { ri = i; break; }
    if (ri < 0) { logf_("bots: no rift found for trap spots"); return; }
    vec3 rl = *(vec3 *)g_rift_loc[ri];
    static float all[1024][4]; int n = 0;
    int off_nloc = -1;
    for (int i = 0; i < 16; i++)
    {
        wchar_t nm[24]; swprintf(nm, 24, L"RLane_%d", i);
        void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
        if (!lane) continue;
        int off_nodes = find_prop(lane, L"PathNodes");
        if (off_nodes < 0) continue;
        TArray *a = (TArray *)((uint8_t *)lane + off_nodes);
        vec3 prev = {0, 0, 0}; int have_prev = 0;
        for (int k = 0; k < a->num && a->data; k++)
        {
            void *node = ((void **)a->data)[k];
            if (!node) continue;
            if (off_nloc < 0) off_nloc = find_prop(node, L"Location");
            if (off_nloc < 0) break;
            vec3 v = *(vec3 *)((uint8_t *)node + off_nloc);
            /* points every 200 units from the previous node to this one, and 250 to each side */
            int steps = 1;
            float dx = 0, dy = 0, len = 0;
            if (have_prev) { dx = v.x - prev.x; dy = v.y - prev.y; len = sqrtf(dx * dx + dy * dy); steps = (int)(len / 200.f); if (steps < 1) steps = 1; if (steps > 80) steps = 80; }
            float sx = len > 1 ? -dy / len : 0, sy = len > 1 ? dx / len : 0;
            for (int t = have_prev ? 1 : 0; t <= steps && n < 1020; t++)
            {
                float f = have_prev ? (float)t / steps : 1.f;
                vec3 c = { prev.x + (v.x - prev.x) * f, prev.y + (v.y - prev.y) * f, prev.z + (v.z - prev.z) * f };
                if (!have_prev) c = v;
                for (int side = -1; side <= 1 && n < 1020; side++)
                {
                    float px = c.x + sx * 250.f * side, py = c.y + sy * 250.f * side;
                    float ddx = px - rl.x, ddy = py - rl.y, d = ddx * ddx + ddy * ddy;
                    if (d < 400.f * 400.f) continue;
                    all[n][0] = px; all[n][1] = py; all[n][2] = c.z; all[n][3] = d + (side ? 1.f : 0.f); n++;
                }
            }
            prev = v; have_prev = 1;
        }
    }
    qsort(all, n, sizeof all[0], spot_cmp_d);
    for (int k = 0; k < n && g_nspots < 1200; k++) { g_spots[g_nspots].x = all[k][0]; g_spots[g_nspots].y = all[k][1]; g_spots[g_nspots].z = all[k][2]; g_nspots++; }
    {
        static float fp[1200][3];
        int nf = load_walk_file(fp, 1200);
        if (nf >= 12)
        {
            static float srt[1200][4];
            for (int j = 0; j < nf; j++) { float ddx = fp[j][0] - rl.x, ddy = fp[j][1] - rl.y; srt[j][0] = fp[j][0]; srt[j][1] = fp[j][1]; srt[j][2] = fp[j][2]; srt[j][3] = fabsf(sqrtf(ddx * ddx + ddy * ddy) - 2500.f); }   /* the route ~2500 in front of the rift first */
            qsort(srt, nf, sizeof srt[0], spot_cmp_d);
            g_nspots = 0;
            for (int j = 0; j < nf && g_nspots < 1200; j++) { g_spots[g_nspots].x = srt[j][0]; g_spots[g_nspots].y = srt[j][1]; g_spots[g_nspots].z = srt[j][2]; g_nspots++; }
            logf_("bots: %d trap spots from where minions walked in earlier matches", g_nspots);
            return;
        }
    }
    logf_("bots: %d trap spots from %d points along the lanes (rift at %.0f %.0f %.0f)", g_nspots, n, rl.x, rl.y, rl.z);
}

/* A bool property of an object: its word, and UBoolProperty::BitMask (the first single-bit word after
   UProperty's fields; IsWarcamp's is at +0xa8 in this build). */
static int read_bool(void *obj, const wchar_t *name)
{
    int off = find_prop(obj, name);
    if (off < 0) return -1;
    void *cls = *(void **)((uint8_t *)obj + 0x50), *bp = 0;
    for (int d = 0; cls && d < 16 && !bp; d++) { bp = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, cls, name, 0); if (!bp) cls = *(void **)((uint8_t *)cls + 0x78); }
    uint32_t mask = 0;
    for (int o = 0x90; bp && o < 0xe0 && !mask; o += 4) { uint32_t w = *(uint32_t *)((uint8_t *)bp + o); if (w && !(w & (w - 1))) mask = w; }
    if (!mask) mask = 1;
    return (*(uint32_t *)((uint8_t *)obj + off) & mask) != 0;
}


/* One-off dump of an object and what it points to (its action data, segments, conditions), with
   values, to omdu_dump_<name>.txt: how an ability is put together, read from the running game
   (Gabby's blink: what decides where she lands). */
static void obj_dump_rec(FILE *f, void *obj, int depth, void **seen, int *nseen)
{
    if (!obj || !looks_like_object((uint64_t)(uintptr_t)obj) || *nseen >= 400) return;
    for (int i = 0; i < *nseen; i++) if (seen[i] == obj) return;
    seen[(*nseen)++] = obj;
    char on[96], oc[64]; obj_name(obj, on, sizeof on); class_name(obj, oc, sizeof oc);
    fprintf(f, "%*s%s [%s]\n", depth * 2, "", on, oc);
    if (g_off_next < 0 || g_off_children < 0) return;
    void *cls = *(void **)((uint8_t *)obj + 0x50);
    void *kids[64]; int nk = 0;
    for (int d = 0; cls && d < 8; d++)
    {
        char cn[64]; obj_name(cls, cn, sizeof cn);
        if (!strcmp(cn, "Object") || !strcmp(cn, "Actor") || !strcmp(cn, "Component")) break;
        void *fp = *(void **)((uint8_t *)cls + g_off_children);
        for (int i = 0; fp && i < 300 && looks_like_object((uint64_t)(uintptr_t)fp); i++, fp = *(void **)((uint8_t *)fp + g_off_next))
        {
            char pn[64], pc[64]; obj_name(fp, pn, sizeof pn); class_name(fp, pc, sizeof pc);
            if (!strstr(pc, "Property")) continue;
            int off = *(int32_t *)((uint8_t *)fp + 0x8c);
            if (off <= 0 || off > 0x4000) continue;
            uint8_t *v = (uint8_t *)obj + off;
            char val[200] = "";
            if (!strcmp(pc, "FloatProperty")) snprintf(val, sizeof val, "%g", *(float *)v);
            else if (!strcmp(pc, "IntProperty")) snprintf(val, sizeof val, "%d", *(int32_t *)v);
            else if (!strcmp(pc, "ByteProperty")) snprintf(val, sizeof val, "%u", *v);
            else if (!strcmp(pc, "BoolProperty")) { wchar_t w[64]; mbstowcs(w, pn, 63); w[63] = 0; snprintf(val, sizeof val, "%d", read_bool(obj, w)); }
            else if (!strcmp(pc, "StructProperty")) snprintf(val, sizeof val, "(%g %g %g)", ((float *)v)[0], ((float *)v)[1], ((float *)v)[2]);
            else if (!strcmp(pc, "ObjectProperty") || !strcmp(pc, "ClassProperty") || !strcmp(pc, "ComponentProperty"))
            {
                void *o2 = *(void **)v;
                if (o2 && looks_like_object((uint64_t)(uintptr_t)o2)) { char n2[96], c2[64]; obj_name(o2, n2, sizeof n2); class_name(o2, c2, sizeof c2); snprintf(val, sizeof val, "%s [%s]", n2, c2); if (nk < 64 && c2[0] == 'R' && strncmp(c2, "RPawn", 5) && strncmp(c2, "RGame", 5) && strncmp(c2, "RPlayer", 7) && strncmp(c2, "RAI", 3)) kids[nk++] = o2; }
                else snprintf(val, sizeof val, "none");
            }
            else if (!strcmp(pc, "ArrayProperty"))
            {
                TArray *ar = (TArray *)v; int len = snprintf(val, sizeof val, "%d:", ar->num);
                for (int k = 0; k < ar->num && k < 12 && ar->data; k++)
                {
                    void *e = ((void **)ar->data)[k];
                    if (e && looks_like_object((uint64_t)(uintptr_t)e)) { char n2[64]; obj_name(e, n2, sizeof n2); if (len < (int)sizeof val - 40) len += snprintf(val + len, sizeof val - len, " %s", n2); if (nk < 64) kids[nk++] = e; }
                    else break;
                }
            }
            else continue;
            fprintf(f, "%*s  %s.%s = %s\n", depth * 2, "", cn, pn, val);
        }
        cls = *(void **)((uint8_t *)cls + 0x78);
    }
    if (depth < 5) for (int k = 0; k < nk; k++) obj_dump_rec(f, kids[k], depth + 1, seen, nseen);
}
static void obj_dump(void *obj, const char *tag)
{
    char fn[MAX_PATH]; snprintf(fn, sizeof fn, "%s", g_log);
    char *b = strrchr(fn, '\\'); if (!b) return;
    snprintf(b + 1, sizeof fn - (b + 1 - fn), "omdu_dump_%s.txt", tag);
    FILE *f = fopen(fn, "w"); if (!f) return;
    static void *seen[400]; int ns = 0;
    obj_dump_rec(f, obj, 0, seen, &ns);
    fclose(f);
    logf_("dump: %s written (%d objects)", fn, ns);
}
static void write_bool(void *obj, const wchar_t *name, int v)
{
    int off = find_prop(obj, name);
    if (off < 0) return;
    void *cls = *(void **)((uint8_t *)obj + 0x50), *bp = 0;
    for (int d = 0; cls && d < 16 && !bp; d++) { bp = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, cls, name, 0); if (!bp) cls = *(void **)((uint8_t *)cls + 0x78); }
    uint32_t mask = 0;
    for (int o = 0x90; bp && o < 0xe0 && !mask; o += 4) { uint32_t w = *(uint32_t *)((uint8_t *)bp + o); if (w && !(w & (w - 1))) mask = w; }
    if (!mask) mask = 1;
    uint32_t *wp = (uint32_t *)((uint8_t *)obj + off);
    *wp = v ? (*wp | mask) : (*wp & ~mask);
}
/* Walked spots are kept per map (omdu_botspots_<map>.txt next to SpitfireGame.exe; both servers add
   theirs at the end of a match), so the next match on that map builds on the real route from round 1. */
static char g_spotfile[MAX_PATH];
static void spotfile_name(void)
{
    if (g_spotfile[0]) return;
    const wchar_t *cl = GetCommandLineW(), *u = wcsstr(cl, L".umap");
    if (!u) return;
    const wchar_t *b = u; while (b > cl && b[-1] != L' ' && b[-1] != L'\\' && b[-1] != L'/') b--;
    char map[64]; int n = 0; for (const wchar_t *c = b; c < u && n < 63; c++) map[n++] = (char)*c; map[n] = 0;
    char dir[MAX_PATH]; snprintf(dir, sizeof dir, "%s", g_sab_file); char *sl = strrchr(dir, '\\'); if (sl) *sl = 0;
    snprintf(g_spotfile, sizeof g_spotfile, "%s\\omdu_botspots_%s.txt", dir, map);
}
static int load_walk_file(float (*pts)[3], int max)
{
    spotfile_name();
    FILE *f = g_spotfile[0] ? fopen(g_spotfile, "r") : 0;
    if (!f) return 0;
    int n = 0; while (n < max && fscanf(f, "%f %f %f", &pts[n][0], &pts[n][1], &pts[n][2]) == 3) n++;
    fclose(f); return n;
}
static float g_walk[1200][3]; static int g_nwalk, g_walk_new;
static void save_walk_file(void)
{
    if (g_nwalk < 1) return;
    static float old[2400][3];
    int n = load_walk_file(old, 1200);   /* merge with what earlier matches saw */
    for (int j = 0; j < g_nwalk && n < 2400; j++)
    {
        int dup = 0;
        for (int k = 0; k < n && !dup; k++) { float ex = old[k][0] - g_walk[j][0], ey = old[k][1] - g_walk[j][1]; if (ex * ex + ey * ey < 150.f * 150.f) dup = 1; }
        if (!dup) { old[n][0] = g_walk[j][0]; old[n][1] = g_walk[j][1]; old[n][2] = g_walk[j][2]; n++; }
    }
    FILE *f = g_spotfile[0] ? fopen(g_spotfile, "w") : 0;
    if (!f) return;
    for (int k = 0; k < n && k < 1200; k++) fprintf(f, "%.0f %.0f %.0f\n", old[k][0], old[k][1], old[k][2]);
    fclose(f);
    logf_("bots: saved %d walked spots for this map", n < 1200 ? n : 1200);
}

/* Where minions actually walk: every second of a wave, the live minions of each lane (RLane.Minions)
   are sampled; points 150+ apart are kept, and the trap spots become these, nearest the rift first. */
static void sample_minions(void)
{
    if (g_nrifts <= 0) return;
    int ri = -1; for (int i = 0; i < g_nrifts; i++) if (!g_rift_wc[i]) { ri = i; break; }
    if (ri < 0) return;
    int off_loc = -1;
    for (int l = 0; l < 16; l++)
    {
        wchar_t nm[24]; swprintf(nm, 24, L"RLane_%d", l);
        void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
        if (!lane) continue;
        int om = find_prop(lane, L"Minions");
        if (om < 0) continue;
        TArray *a = (TArray *)((uint8_t *)lane + om);
        for (int k = 0; k < a->num && k < 64 && a->data; k++)
        {
            void *m = ((void **)a->data)[k];
            if (!m) continue;
            if (off_loc < 0) off_loc = find_prop(m, L"Location");
            if (off_loc < 0) return;
            float *p = (float *)((uint8_t *)m + off_loc);
            float dx = p[0] - g_rift_loc[ri][0], dy = p[1] - g_rift_loc[ri][1];
            if (dx * dx + dy * dy < 400.f * 400.f) continue;   /* the whole route, warcamp to rift */
            int close = 0;
            for (int j = 0; j < g_nwalk && !close; j++) { float ex = g_walk[j][0] - p[0], ey = g_walk[j][1] - p[1]; if (ex * ex + ey * ey < 150.f * 150.f) close = 1; }
            if (close || g_nwalk >= 1200) continue;
            g_walk[g_nwalk][0] = p[0]; g_walk[g_nwalk][1] = p[1]; g_walk[g_nwalk][2] = p[2] - 40.f; g_nwalk++; g_walk_new++;
        }
    }
}

/* At a new round: trap spots from where minions walked, if enough were seen. */
static void spots_from_walk(void)
{
    if (g_nwalk < 12) return;
    int ri = -1; for (int i = 0; i < g_nrifts; i++) if (!g_rift_wc[i]) { ri = i; break; }
    if (ri < 0) return;
    static float all[1200][4];
    for (int j = 0; j < g_nwalk; j++)
    {
        float dx = g_walk[j][0] - g_rift_loc[ri][0], dy = g_walk[j][1] - g_rift_loc[ri][1];
        all[j][0] = g_walk[j][0]; all[j][1] = g_walk[j][1]; all[j][2] = g_walk[j][2]; all[j][3] = fabsf(sqrtf(dx * dx + dy * dy) - 2500.f);
    }
    qsort(all, g_nwalk, sizeof all[0], spot_cmp_d);
    g_nspots = 0;
    for (int j = 0; j < g_nwalk && g_nspots < 1200; j++) { g_spots[g_nspots].x = all[j][0]; g_spots[g_nspots].y = all[j][1]; g_spots[g_nspots].z = all[j][2]; g_nspots++; }
    for (int i = 0; i < 8; i++) g_spot_next[i] = 0;
    logf_("bots: %d trap spots from where minions walked", g_nspots);
    g_walk_new = 0;
}

/* Bots place guardians the way ServerPlaceGuardian does, minus the controller-only parts: a free
 * guardian zone of their team (IsInteractable, GuardianTeam, !mHasGuardian; AllowsInteractionsFrom
 * relies on a client-side flag), nearest the rift; pay GRI.GetGuardianPlacementCost() unless within the
 * free limit; zone.SetGuardian(pri.Guardians[idx], pri) and pri.UpdateGuardianCount(idx, 1). */
static int call_int(void *obj, const wchar_t *fname, int arg, int has_arg)
{
    void *fn = find_func(obj, fname);
    if (!fn) return -1;
    uint8_t q[64] = {0};
    if (has_arg) *(int32_t *)q = arg;
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(obj, fn, q, 0);
    int o = fn_parm_off(fn, L"ReturnValue");
    return o >= 0 ? *(int32_t *)(q + o) : -1;
}

static float route_where(vec3 v, float *side, float *dirx, float *diry, int *lane_out);
static float entry_progress(vec3 v);
static vec3 g_kz; static int g_has_kz; static float g_kz_dx, g_kz_dy;
static void pick_kill_zone(void);
static int g_kz_team = -1;
static int call_int(void *obj, const wchar_t *fn, int arg, int has_arg);
static void bot_place_guardian(int i, void *bot)
{
    if (g_nspots < 0) find_spots();
    if (g_kz_team < 0) g_kz_team = call_int(bot, L"GetTeamNum", 0, 0) & 0xff;
    pick_kill_zone();   /* the guardian goes by the kill zone, so choose that first */
    static int logged;
    int off = find_prop(bot, L"PlayerReplicationInfo");
    void *pri = off > 0 ? *(void **)((uint8_t *)bot + off) : 0;
    if (!pri || !g_bot_gri) return;
    int team = call_int(bot, L"GetTeamNum", 0, 0) & 0xff;
    int o_g = find_prop(pri, L"Guardians"), o_cnt = find_prop(pri, L"GuardianCount"), o_coin = find_prop(pri, L"Coin");
    if (o_g < 0 || o_cnt < 0 || o_coin < 0) { if (!logged++) logf_("bots: guardian fields not found"); return; }
    int cost = call_int(g_bot_gri, L"GetGuardianPlacementCost", 0, 0);
    /* The game leaves a bot's Guardians[] (one object pointer each) empty: fill them from the
       loadout's guardians (omdu_botguardians.txt, written by the server). A human's, for comparison. */
    static int filled[8], compared;
    if (!compared)
    {
        void *pc = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RPlayerController_0", 0);
        int op = pc ? find_prop(pc, L"PlayerReplicationInfo") : -1;
        void *hp = op > 0 ? *(void **)((uint8_t *)pc + op) : 0;
        if (hp) { compared = 1; for (int k = 0; k < 2; k++) { void *g = *(void **)((uint8_t *)hp + o_g + k * 8); char gn[64], gc[64]; obj_name(g, gn, sizeof gn); class_name(g, gc, sizeof gc); logf_("bots: a player's guardian %d is %s (%s)", k, gn, gc); } }
    }
    if (!filled[i])
    {
        filled[i] = 1;
        char gf[MAX_PATH]; snprintf(gf, sizeof gf, "%s", g_sab_file); char *sl = strrchr(gf, '\\'); if (sl) snprintf(sl, gf + sizeof gf - sl, "\\omdu_botguardians.txt");
        FILE *f = fopen(gf, "r");
        char line[128]; int k = 0;
        while (f && k < 2 && fgets(line, sizeof line, f))
        {
            line[strcspn(line, "\r\n")] = 0;
            if (!line[0]) continue;
            wchar_t wp[128]; swprintf(wp, 128, L"%hs", line);
            void *g = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, wp, 0);
            if (g && !*(void **)((uint8_t *)pri + o_g + k * 8)) *(void **)((uint8_t *)pri + o_g + k * 8) = g;
            if (!g) logf_("bots: bot %d: guardian %s not found", i, line);
            k++;
        }
        if (f) fclose(f); else logf_("bots: no %s", gf);
    }
    scan_rifts();
    int ri = -1; for (int r = 0; r < g_nrifts; r++) if (!g_rift_wc[r]) { ri = r; break; }
    for (int idx = 0; idx < 2; idx++)
    {
        int limit = call_int(pri, L"GetGuardianLimit", idx, 1), count = *(int32_t *)((uint8_t *)pri + o_cnt + idx * 4), coin = *(int32_t *)((uint8_t *)pri + o_coin);
        int within = limit >= 0 && count < limit;
        if (!within && coin < cost) continue;
        /* One guardian where it counts beats several where nothing comes: the zone nearest the kill
           zone (else the rift), never one behind the rift; coin only for the team's first guardian. */
        void *best = 0; float bd = 1e30f; int off_loc = -1, off_team = -1, team_has = 0;
        float rift_t = ri >= 0 ? entry_progress(*(vec3 *)g_rift_loc[ri]) : -1;
        for (int z = 0; z < 48; z++)
        {
            wchar_t nm[32]; swprintf(nm, 32, L"RGuardianZone_%d", z);
            void *zone = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
            if (!zone) continue;
            if (off_loc < 0) { off_loc = find_prop(zone, L"Location"); off_team = find_prop(zone, L"GuardianTeam"); }
            if (off_loc < 0 || off_team < 0) return;
            if (*(int32_t *)((uint8_t *)zone + off_team) != team) continue;
            if (read_bool(zone, L"mHasGuardian") == 1) { team_has++; continue; }
            if (read_bool(zone, L"IsInteractable") != 1) continue;
            float *p = (float *)((uint8_t *)zone + off_loc);
            vec3 zp = { p[0], p[1], p[2] };
            float zt = entry_progress(zp);
            if (rift_t >= 0 && zt >= 0 && zt > rift_t - 0.02f) continue;   /* behind (or beside) the rift: nothing walks there */
            vec3 to = g_has_kz ? g_kz : (ri >= 0 ? *(vec3 *)g_rift_loc[ri] : zp);
            float d = (p[0] - to.x) * (p[0] - to.x) + (p[1] - to.y) * (p[1] - to.y);
            if (d < bd) { bd = d; best = zone; }
        }
        if (!within && team_has > 0) return;   /* the team has its guardian: the coin goes on traps */
        if (!best) { if (logged++ < 3) logf_("bots: no free guardian zone for team %d", team); return; }
        void *sg = find_func(best, L"SetGuardian");
        if (!sg) return;
        int p_t = fn_parm_off(sg, L"placeableGuardianTemplate"), p_pri = fn_parm_off(sg, L"placerPri");
        if (p_t < 0 || p_pri <= p_t) return;
        uint8_t q[128] = {0};
        memcpy(q + p_t, (uint8_t *)pri + o_g + idx * (p_pri - p_t), p_pri - p_t);   /* the TemplateHolder */
        if (!*(void **)(q + p_t)) { if (logged < 8) { logged++; logf_("bots: bot %d has no guardian %d", i, idx); } continue; }
        *(void **)(q + p_pri) = pri;
        if (!within) { bot_give_coin(bot, -cost); call_int(g_bot_gri, L"OnGuardianPlacedAtCost", 0, 0); }
        void *ug = find_func(pri, L"UpdateGuardianCount");
        if (ug) { uint8_t u[16] = {0}; *(int32_t *)u = idx; *(int32_t *)(u + 4) = 1; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pri, ug, u, 0); }
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(best, sg, q, 0);
        char zn[48]; obj_name(best, zn, sizeof zn);
        logf_("bots: bot %d placed guardian %d at %s (%s)", i, idx, zn, within ? "free" : "paid");
        return;   /* one at a time */
    }
}

/* Bots walk to where they build, the way the game's "Bot move to" script action does it
 * (RSeqAct_BotMoveTo): the bot's RBotRBMoveTo behaviour, SetActorMoveToRadius, SetShouldFollowActor
 * (false), SetMoveToActor(actor). It moves to an actor, so each bot has an invisible marker
 * (Engine.EmitterSpawnable, no template) that is moved to the next spot. */
static void *g_bot_marker[8], *g_bot_moveto[8];
static wchar_t g_bot_marker_name[8][64], g_bot_moveto_name[8][64];

/* An object the hook keeps between ticks is still the live one: found under its name (a destroyed
   actor is gone from the name lookup once collected) and not being deleted (bDeleteMe). The game
   tears actors down when a round or the match ends; using one after that crashed the server. */
static wchar_t *remember_name(void *obj, wchar_t *out)
{
    char n[64]; obj_name(obj, n, sizeof n);
    swprintf(out, 64, L"%hs", n);
    return out;
}
static int still_there(void *obj, const wchar_t *name)
{
    static int off_outer = -2;
    if (!obj || !name[0]) return 0;
    if (off_outer == -2) off_outer = find_prop(obj, L"Outer");
    /* looked up inside its own outer: every bot's behaviours have the same names (RBotRBMoveTo_0) */
    void *outer = off_outer > 0 ? *(void **)((uint8_t *)obj + off_outer) : (void *)-1;
    if (((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, outer ? outer : (void *)-1, name, 0) != obj) return 0;
    return read_bool(obj, L"bDeleteMe") != 1;
}
static vec3 g_bot_goal[8]; static int g_bot_has_goal[8]; static ULONGLONG g_bot_goal_since[8];

static void call_obj(void *obj, const wchar_t *fname, void *arg)
{
    void *fn = find_func(obj, fname);
    if (!fn) return;
    uint8_t q[64] = {0}; *(void **)q = arg;
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(obj, fn, q, 0);
}

static int bot_walk_to(int i, void *bot, void *pawn, vec3 goal)
{
    if (g_bot_moveto[i] && !still_there(g_bot_moveto[i], g_bot_moveto_name[i])) g_bot_moveto[i] = 0;
    if (g_bot_marker[i] && !still_there(g_bot_marker[i], g_bot_marker_name[i])) g_bot_marker[i] = 0;
    if (!g_bot_moveto[i])
    {
        void *cls = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, L"SpitfireGame.RBotRBMoveTo", 0);
        void *get = find_func(bot, L"GetBotRB"), *add = find_func(bot, L"InitializeResponsiveBehavior");
        if (!cls || !add) return 0;
        uint8_t q[64] = {0};
        if (get) { memset(q, 0, sizeof q); *(void **)q = cls; *(int32_t *)(q + 8) = -1; *(int32_t *)(q + 12) = -1;
                   ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, get, q, 0); int o = fn_parm_off(get, L"ReturnValue"); if (o >= 0) g_bot_moveto[i] = *(void **)(q + o); }
        if (!g_bot_moveto[i]) { memset(q, 0, sizeof q); *(void **)q = cls; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, add, q, 0); int o = fn_parm_off(add, L"ReturnValue"); if (o >= 0) g_bot_moveto[i] = *(void **)(q + o); }
        if (!g_bot_moveto[i]) { logf_("bots: no move-to behaviour"); return 0; }
        remember_name(g_bot_moveto[i], g_bot_moveto_name[i]);
    }
    if (!g_bot_marker[i])
    {
        void *cls = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, L"Engine.EmitterSpawnable", 0);
        void *sp = find_func(pawn, L"Spawn");
        if (!cls || !sp) { logf_("bots: cannot spawn a marker (%p %p)", cls, sp); return 0; }
        int o_cls = fn_parm_off(sp, L"SpawnClass"), o_loc = fn_parm_off(sp, L"SpawnLocation"), o_nc = fn_parm_off(sp, L"bNoCollisionFail"), o_ret = fn_parm_off(sp, L"ReturnValue");
        if (o_cls < 0 || o_loc < 0 || o_ret < 0) return 0;
        uint8_t q[128] = {0};
        *(void **)(q + o_cls) = cls; *(vec3 *)(q + o_loc) = goal; if (o_nc >= 0) *(uint32_t *)(q + o_nc) = 1;
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, sp, q, 0);
        g_bot_marker[i] = *(void **)(q + o_ret);
        if (!g_bot_marker[i]) { logf_("bots: marker spawn failed"); return 0; }
        remember_name(g_bot_marker[i], g_bot_marker_name[i]);
    }
    /* move the marker to the goal: Actor.SetLocation(NewLocation) */
    void *sl = find_func(g_bot_marker[i], L"SetLocation");
    if (sl) { uint8_t q[32] = {0}; *(vec3 *)q = goal; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_bot_marker[i], sl, q, 0); }
    void *mv = g_bot_moveto[i];
    { void *fn = find_func(mv, L"SetDisabled"); if (fn) { uint8_t q[16] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mv, fn, q, 0); } }
    { void *fn = find_func(mv, L"SetActorMoveToRadius"); if (fn) { uint8_t q[16] = {0}; *(float *)q = 300.f; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mv, fn, q, 0); } }
    { void *fn = find_func(mv, L"SetShouldFollowActor"); if (fn) { uint8_t q[16] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mv, fn, q, 0); } }
    call_obj(mv, L"SetMoveToActor", g_bot_marker[i]);
    return 1;
}

static float pawn_dist2(void *pawn, vec3 v)
{
    int o = find_prop(pawn, L"Location");
    if (o < 0) return 0;
    float *p = (float *)((uint8_t *)pawn + o);
    return (p[0] - v.x) * (p[0] - v.x) + (p[1] - v.y) * (p[1] - v.y);
}

/* Bots fight: during a wave, each bot follows the nearest live minion within 4000 of its rift (the
 * same move-to behaviour, following the actor), so its own attack behaviours (MeleeAttack,
 * RangedAttack) have something in reach. Returns 1 while it is fighting. */
static void *g_bot_fighting[8], *g_bot_atk[8];
static wchar_t g_bot_atk_name[8][64];
static void bot_release(int i)
{
    void *a = g_bot_atk[i]; if (!a) return;
    if (!still_there(a, g_bot_atk_name[i])) { g_bot_atk[i] = 0; return; }
    void *rel = find_func(a, L"ReleaseTrigger"); uint8_t q[16] = {0};
    if (rel) ((process_event_t)(g_base + RVA_PROCESS_EVENT))(a, rel, q, 0);
}
/* Quick aim: five times a second, a fighting bot faces its target and keeps its focal point on it
   (the main bot check runs once a second; minions move in between). Only objects still live. */
static void *g_aim_bot[8], *g_aim_pawn[8], *g_aim_target[8], *g_bot_added_atk[8];
static wchar_t g_bot_added_atk_name[8][64];
static wchar_t g_aim_names[8][3][64];
static void bots_aim(void)
{
    static ULONGLONG next;
    ULONGLONG now = GetTickCount64();
    if (now < next || g_stats_written) return;
    next = now + 200;
    for (int i = 0; i < 8; i++)
    {
        if (!g_aim_target[i]) continue;
        if (!still_there(g_aim_bot[i], g_aim_names[i][0]) || !still_there(g_aim_pawn[i], g_aim_names[i][1]) || !still_there(g_aim_target[i], g_aim_names[i][2]))
        { g_aim_target[i] = 0; continue; }
        int ol = find_prop(g_aim_pawn[i], L"Location");
        if (ol < 0) continue;
        float *bp = (float *)((uint8_t *)g_aim_pawn[i] + ol), *mp = (float *)((uint8_t *)g_aim_target[i] + ol);
        float dx = mp[0] - bp[0], dy = mp[1] - bp[1];
        int32_t rot[3] = { 0, (int32_t)(atan2f(dy, dx) * 65536.f / (2.f * 3.14159265f)), 0 };
        void *sr = find_func(g_aim_pawn[i], L"SetRotation");
        if (sr) { uint8_t q[16] = {0}; memcpy(q, rot, 12); ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_aim_pawn[i], sr, q, 0); }
        void *fp = find_func(g_aim_bot[i], L"SetFocalPoint");
        if (fp) { uint8_t q[32] = {0}; memcpy(q, mp, 12); ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_aim_bot[i], fp, q, 0); }
    }
}

static int g_bot_melee[8];   /* the bot's attack is a melee one (set once it has attacked) */
/* a minion a melee bot couldn't reach (behind a barricade, across a gap) is left alone for a while */
static void *g_bot_skip[8]; static ULONGLONG g_bot_skip_until[8], g_bot_chase_since[8]; static void *g_bot_chase[8];
static int bot_fight(int i, void *bot, void *pawn)
{
    int ri = -1; for (int r = 0; r < g_nrifts; r++) if (!g_rift_wc[r]) { ri = r; break; }
    if (ri < 0) return 0;
    int off_loc = find_prop(pawn, L"Location");
    if (off_loc < 0) return 0;
    float *bp = (float *)((uint8_t *)pawn + off_loc);
    void *best = 0; float bd = 1e30f;
    float kz_prog = g_has_kz ? entry_progress(g_kz) : 0;
    for (int l = 0; l < 16; l++)
    {
        wchar_t nm[24]; swprintf(nm, 24, L"RLane_%d", l);
        void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
        if (!lane) continue;
        int om = find_prop(lane, L"Minions");
        if (om < 0) continue;
        TArray *a = (TArray *)((uint8_t *)lane + om);
        for (int k = 0; k < a->num && k < 64 && a->data; k++)
        {
            void *m = ((void **)a->data)[k];
            if (!m) continue;
            if (m == g_bot_skip[i] && GetTickCount64() < g_bot_skip_until[i]) continue;
            float *p = (float *)((uint8_t *)m + off_loc);
            float rx = p[0] - g_rift_loc[ri][0], ry = p[1] - g_rift_loc[ri][1];
            float dx = p[0] - bp[0], dy = p[1] - bp[1], d = dx * dx + dy * dy;
            /* ones heading into our base, or any within 3000 of the bot (where the player and the
               traps are fighting, out at the front) */
            if (g_has_kz)
            {
                /* with a kill zone: let the traps have the ones still in front of it; fight the ones
                   coming out of it or past it, and anything right at the bot */
                /* with a kill zone: fight everything in and around it (a hero's own damage is most of
                   a player's: the traps alone let a round through), and anything near the bot */
                vec3 mv = { p[0], p[1], p[2] };
                if (entry_progress(mv) < kz_prog - 0.15f && d > 2000.f * 2000.f) continue;
            }
            else if (rx * rx + ry * ry > 6000.f * 6000.f && d > 3000.f * 3000.f) continue;
            if (d < bd) { bd = d; best = m; }
        }
    }
    static int firing[8];
    if (g_bot_on_break == 1) best = 0;   /* build phase: no fighting */
    /* stick with the current target while it is still a live minion in our base */
    if (best && g_bot_fighting[i] && g_bot_fighting[i] != best)
    {
        int alive = 0;
        for (int l = 0; l < 16 && !alive; l++)
        {
            wchar_t nm[24]; swprintf(nm, 24, L"RLane_%d", l);
            void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
            int om = lane ? find_prop(lane, L"Minions") : -1;
            if (om < 0) continue;
            TArray *a = (TArray *)((uint8_t *)lane + om);
            for (int k = 0; k < a->num && a->data && !alive; k++) if (((void **)a->data)[k] == g_bot_fighting[i]) alive = 1;
        }
        if (alive)
        {
            float *p = (float *)((uint8_t *)g_bot_fighting[i] + off_loc);
            float rx = p[0] - g_rift_loc[ri][0], ry = p[1] - g_rift_loc[ri][1];
            float tx = p[0] - bp[0], ty = p[1] - bp[1];
            if (rx * rx + ry * ry <= 6000.f * 6000.f || tx * tx + ty * ty <= 3000.f * 3000.f) best = g_bot_fighting[i];
        }
    }
    /* a melee bot chasing one minion for 3 s without getting within reach: it can't get there (a
       barricade between them) or keeps losing it; leave it 6 s and take another */
    if (best && g_bot_melee[i])
    {
        ULONGLONG tn = GetTickCount64();
        if (best != g_bot_chase[i]) { g_bot_chase[i] = best; g_bot_chase_since[i] = tn; }
        float *p = (float *)((uint8_t *)best + off_loc);
        float cx = p[0] - bp[0], cy = p[1] - bp[1];
        if (cx * cx + cy * cy < 450.f * 450.f) g_bot_chase_since[i] = tn;   /* in reach: fine */
        else if (tn > g_bot_chase_since[i] + 3000)
        {
            g_bot_skip[i] = best; g_bot_skip_until[i] = tn + 6000; g_bot_chase[i] = 0;
            g_bot_fighting[i] = 0; best = 0;
        }
    }
    if (!best)
    {
        g_bot_fighting[i] = 0; g_aim_target[i] = 0;
        if (firing[i]) bot_release(i);
        firing[i] = 0;
        /* during a wave, with nothing to chase: wait at a guard post on the route ~3500 in front of
           the rift (a walked/route spot), near where the fighting is */
        static int guarding[8];
        if (g_bot_on_break != 1 && g_nspots > 0 && !g_bot_has_goal[i])
        {
            vec3 gp = g_spots[0]; float bestg = 1e30f;
            if (g_has_kz)
            {
                /* with a kill zone: just past its end, where whatever the traps leave comes out */
                gp = g_kz; gp.x += g_kz_dx * 900.f + (float)((i % 3) - 1) * 200.f * -g_kz_dy; gp.y += g_kz_dy * 900.f + (float)((i % 3) - 1) * 200.f * g_kz_dx;
                bestg = 0;
            }
            for (int k = 0; k < g_nspots && !g_has_kz; k++)
            {
                float gx = g_spots[k].x - g_rift_loc[ri][0], gy = g_spots[k].y - g_rift_loc[ri][1], e = fabsf(sqrtf(gx * gx + gy * gy) - 3500.f);
                if (e < bestg) { bestg = e; gp = g_spots[k]; }
            }
            if (!guarding[i] || pawn_dist2(pawn, gp) > 800.f * 800.f) { bot_walk_to(i, bot, pawn, gp); guarding[i] = 1; }
        }
        else guarding[i] = 0;
        return 0;
    }
    /* in reach: face it (Rotator: Pitch, Yaw, Roll, 65536 = a full turn) and hold primary fire */
    {
        float *mp = (float *)((uint8_t *)best + off_loc);
        float dx = mp[0] - bp[0], dy = mp[1] - bp[1];
        if (dx * dx + dy * dy < 2000.f * 2000.f)
        {
            int32_t rot[3] = { 0, (int32_t)(atan2f(dy, dx) * 65536.f / (2.f * 3.14159265f)), 0 };
            void *sr = find_func(pawn, L"SetRotation");
            if (sr) { uint8_t q[16] = {0}; memcpy(q, rot, 12); ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, sr, q, 0);
                      ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, find_func(bot, L"SetRotation") ? find_func(bot, L"SetRotation") : sr, q, 0); }
            /* the bot's own attack behaviour pulls the trigger with its item and fire mode
               (RBotResponsiveBehavior.PullTrigger / ReleaseTrigger); aim at it first */
            void *atk = 0;
            int orb = find_prop(bot, L"ResponsiveBehaviors");
            TArray *ra = orb > 0 ? (TArray *)((uint8_t *)bot + orb) : 0;
            for (int k = 0; ra && k < ra->num && ra->data && !atk; k++)
            {
                void *rb = ((void **)ra->data)[k]; char cn[64]; class_name(rb, cn, sizeof cn);
                if (strstr(cn, "MeleeAttack") || strstr(cn, "RangedAttack") || strstr(cn, "PrimaryAttack")) atk = rb;
            }
            /* The game only makes some of a bot hero's behaviours. Add the hero's missing ones (its
               RBotRB<Hero>RangedAttack, Q, E, RC and Shift, where the game has them) once per pawn, as
               walking adds RBotRBMoveTo; with no attack of its own, a generic melee or ranged attack. */
            static void *filled_for[8];
            if (filled_for[i] != pawn)
            {
                filled_for[i] = pawn;
                static const char *heroes[][2] = { {"Ancestor","oziel"}, {"Apprentice","zoey"}, {"Bionka","bionka"}, {"BlackPaw","blackpaw"},
                                                   {"Hogarth","hogarth"}, {"Ivy","ivy"}, {"Smolder","smolder"}, {"Warmage","warmage"} };
                int hero = -1;
                for (int k = 0; ra && k < ra->num && ra->data && hero < 0; k++)
                {
                    char cn[64]; class_name(((void **)ra->data)[k], cn, sizeof cn);
                    for (int h = 0; h < 8; h++) if (!strncmp(cn + 6, heroes[h][0], strlen(heroes[h][0]))) hero = h;
                }
                if (hero < 0)
                {
                    char pa[64]; arch_name(pawn, pa, sizeof pa); for (char *c = pa; *c; c++) *c = (char)tolower(*c);
                    for (int h = 0; h < 8; h++) if (strstr(pa, heroes[h][1]) || (h == 7 && strstr(pa, "maximilian"))) hero = h;
                }
                void *get = find_func(bot, L"GetBotRB"), *add = find_func(bot, L"InitializeResponsiveBehavior");
                const char *suffix[5] = { "RangedAttack", "Q", "E", "RC", "Shift" };
                char added[300] = ""; int al = 0;
                for (int sfx = 0; hero >= 0 && add && sfx < 5; sfx++)
                {
                    wchar_t cnw[96]; swprintf(cnw, 96, L"SpitfireGame.RBotRB%hs%hs", heroes[hero][0], suffix[sfx]);
                    void *cls = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, cnw, 0);
                    if (!cls) continue;
                    int have = 0;
                    for (int k = 0; ra && k < ra->num && ra->data; k++) if (*(void **)((uint8_t *)((void **)ra->data)[k] + 0x50) == cls) have = 1;
                    if (have) continue;
                    uint8_t q[64] = {0}; *(void **)q = cls;
                    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, add, q, 0);
                    int o = fn_parm_off(add, L"ReturnValue"); void *nb = o >= 0 ? *(void **)(q + o) : 0;
                    if (nb && looks_like_object((uint64_t)(uintptr_t)nb) && al < 260) al += snprintf(added + al, sizeof added - al, " %s%s", heroes[hero][0], suffix[sfx]);
                    if (sfx == 0 && nb && looks_like_object((uint64_t)(uintptr_t)nb)) atk = nb;
                }
                if (!atk && add)
                {
                    int melee = hero == 2 || hero == 3 || hero == 4;   /* Bionka, Blackpaw, Hogarth */
                    void *cls = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, 0, melee ? L"SpitfireGame.RBotRBMeleeAttack" : L"SpitfireGame.RBotRBRangedAttack", 0);
                    if (cls)
                    {
                        uint8_t q[64];
                        if (get) { memset(q, 0, sizeof q); *(void **)q = cls; *(int32_t *)(q + 8) = -1; *(int32_t *)(q + 12) = -1;
                                   ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, get, q, 0); int o = fn_parm_off(get, L"ReturnValue"); if (o >= 0) atk = *(void **)(q + o); }
                        if (!atk) { memset(q, 0, sizeof q); *(void **)q = cls; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, add, q, 0); int o = fn_parm_off(add, L"ReturnValue"); if (o >= 0) atk = *(void **)(q + o); }
                        if (atk && !looks_like_object((uint64_t)(uintptr_t)atk)) atk = 0;
                        if (atk && al < 260) al += snprintf(added + al, sizeof added - al, " generic %s", melee ? "MeleeAttack" : "RangedAttack");
                    }
                }
                logf_("bots: bot %d is %s; added:%s", i, hero >= 0 ? heroes[hero][0] : "an unknown hero", al ? added : " nothing");
                g_bot_added_atk[i] = atk;
                if (atk) remember_name(atk, g_bot_added_atk_name[i]);
                ra = orb > 0 ? (TArray *)((uint8_t *)bot + orb) : 0;   /* the list grew */
                if (atk) { /* use the hero's own attack if it has one now */ }
            }
            for (int k = 0; !atk && ra && k < ra->num && ra->data; k++)
            {
                void *rb = ((void **)ra->data)[k]; char cn[64]; class_name(rb, cn, sizeof cn);
                if (strstr(cn, "MeleeAttack") || strstr(cn, "RangedAttack") || strstr(cn, "PrimaryAttack")) atk = rb;
            }
            if (!atk && g_bot_added_atk[i] && still_there(g_bot_added_atk[i], g_bot_added_atk_name[i])) atk = g_bot_added_atk[i];
            /* A melee attack only from up close: held from afar it roots the bot in place swinging at
               nothing (Blackpaw stood still while minions walked by). Out of reach, let go and keep
               walking at it; the move-to follows the minion. */
            if (atk)
            {
                char an[64]; class_name(atk, an, sizeof an);
                g_bot_melee[i] = strstr(an, "Melee") != 0;
                /* swing from a little out (600): the minion walks on while the bot closes in, and a
                   bot that only swings once stopped right at it keeps missing */
                if (strstr(an, "Melee") && dx * dx + dy * dy > 600.f * 600.f)
                {
                    if (firing[i]) bot_release(i);
                    firing[i] = 0; atk = 0;
                    static ULONGLONG rewalk[8]; ULONGLONG tn = GetTickCount64();
                    if (tn >= rewalk[i]) { rewalk[i] = tn + 1000; g_bot_fighting[i] = 0; }   /* re-issue the walk below */
                }
            }
            void *fp = find_func(bot, L"SetFocalPoint");
            if (fp) { uint8_t q[32] = {0}; memcpy(q, mp, 12); ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, fp, q, 0); }
            if (atk)
            {
                /* Hold the trigger while the target is in reach (as a player holds the button): pull once,
                   then leave it held; only re-pull every 4 s in case the behaviour let go. Releasing and
                   pulling every second (as before) gave at most one attack a second. */
                static int held[8];
                void *rel = find_func(atk, L"ReleaseTrigger"), *pull = find_func(atk, L"PullTrigger");
                uint8_t q[16] = {0};
                if (!firing[i] || g_bot_atk[i] != atk)
                {
                    if (firing[i]) bot_release(i);
                    if (pull) ((process_event_t)(g_base + RVA_PROCESS_EVENT))(atk, pull, q, 0);
                    held[i] = 0;
                    static int lg; char cn[64]; class_name(atk, cn, sizeof cn); if (lg++ < 4) logf_("bots: bot %d attacks with %s, holding", i, cn);
                }
                else if (++held[i] >= 4)
                {
                    if (rel) ((process_event_t)(g_base + RVA_PROCESS_EVENT))(atk, rel, q, 0);
                    if (pull) ((process_event_t)(g_base + RVA_PROCESS_EVENT))(atk, pull, q, 0);
                    held[i] = 0;
                }
                firing[i] = 1; if (g_bot_atk[i] != atk) remember_name(atk, g_bot_atk_name[i]); g_bot_atk[i] = atk;
            }
            /* Abilities: the bot's other behaviours whose class names an ability or a spell, used every
               ~5 s while it fights (the game refuses one that is cooling down). The list is logged once. */
            {
                static int listed[8], ab_tick[8]; static void *ab_held[8]; static wchar_t ab_name[8][64];
                if (ab_held[i])   /* let go of the one pulled last time */
                {
                    if (still_there(ab_held[i], ab_name[i])) { void *rf = find_func(ab_held[i], L"ReleaseTrigger"); uint8_t q[16] = {0}; if (rf) ((process_event_t)(g_base + RVA_PROCESS_EVENT))(ab_held[i], rf, q, 0); }
                    ab_held[i] = 0;
                }
                void *abs_[8]; int nab = 0; char lst[600]; int ll = 0; lst[0] = 0;
                for (int k = 0; ra && k < ra->num && ra->data; k++)
                {
                    void *rb = ((void **)ra->data)[k]; if (!rb || rb == atk) continue;
                    char cn[64]; class_name(rb, cn, sizeof cn);
                    if (!listed[i] && ll < (int)sizeof lst - 70) ll += snprintf(lst + ll, sizeof lst - ll, " %s", cn);
                    /* abilities: everything that isn't trap placing, chests, upgrades, movement, a role or an attack */
                    static const char *chores[] = { "PlaceTrap", "PickUpChest", "ChooseWeaver", "DefaultBehavior", "Role", "MoveTo", "Hunt", "Attack",
                                                    "Retreat", "Break", "Respond", "PathTo", "Neutral", "TouchVolume", "PlaceItem", "PlayWave", "Spawn" };
                    int chore = 0; for (int c2 = 0; c2 < 17; c2++) if (strstr(cn, chores[c2])) chore = 1;
                    if (!chore && nab < 8) abs_[nab++] = rb;
                }
                if (!listed[i]++) logf_("bots: bot %d behaviours:%s", i, lst);
                if (nab && ++ab_tick[i] >= 5)
                {
                    ab_tick[i] = 0;
                    void *ab = abs_[rand() % nab];
                    void *pf = find_func(ab, L"PullTrigger");
                    if (pf)
                    {
                        uint8_t q[16] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(ab, pf, q, 0);
                        ab_held[i] = ab; remember_name(ab, ab_name[i]);
                        static int lg2; char cn[64]; class_name(ab, cn, sizeof cn); if (lg2++ < 12) logf_("bots: bot %d uses %s", i, cn);
                    }
                }
            }
            /* for the quick aim between these checks */
            g_aim_bot[i] = bot; g_aim_pawn[i] = pawn; g_aim_target[i] = best;
            remember_name(bot, g_aim_names[i][0]); remember_name(pawn, g_aim_names[i][1]); remember_name(best, g_aim_names[i][2]);
        }
        else { if (firing[i]) bot_release(i); firing[i] = 0; g_aim_target[i] = 0; }
    }
    if (best != g_bot_fighting[i])
    {
        g_bot_fighting[i] = best;
        /* a ranged hero shoots from where it stands when the minion is in range (walking at it would
           take it into the maze); a melee hero, or one out of range, goes after it */
        {
            float *mp2 = (float *)((uint8_t *)best + off_loc);
            float ex = mp2[0] - bp[0], ey = mp2[1] - bp[1];
            if (!g_bot_melee[i] && ex * ex + ey * ey < 1500.f * 1500.f) return 1;
        }
        if (!bot_walk_to(i, bot, pawn, *(vec3 *)((uint8_t *)best + off_loc))) return 0;
        void *mv = g_bot_moveto[i];
        { void *fn = find_func(mv, L"SetShouldFollowActor"); if (fn) { uint8_t q[16] = {0}; *(uint32_t *)q = 1; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mv, fn, q, 0); } }
        { void *fn = find_func(mv, L"SetActorMoveToRadius"); if (fn) { uint8_t q[16] = {0}; *(float *)q = 200.f; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mv, fn, q, 0); } }
        call_obj(mv, L"SetMoveToActor", best);
        g_bot_has_goal[i] = 0;   /* building picks a new stop afterwards */
        static int logged; if (logged++ < 6) logf_("bots: bot %d goes after a minion %.0f away", i, sqrtf(bd));
    }
    return 1;
}

/* Trap grids: the map's trap surfaces, from RTrapGridManager_0 (FloorGrids@0x60, WallGrids@0x70,
 * CeilingGrids@0x80, arrays of RTrapGrid actors). The bots build in one kill zone: the route spot
 * 1500-4500 from our rift with the most grids around it (walls and ceilings count double), each
 * trap on the nearest grid of its kind, trying a few spots on each grid. */
#define MAX_GRIDS 160
static struct { vec3 loc; int tries; } g_grids[3][MAX_GRIDS];
static int g_ngrids[3] = { -1, -1, -1 };
static float g_kz_grow;   /* the zone widens as it fills up */
static void load_grids(void)
{
    if (g_ngrids[0] >= 0) return;
    g_ngrids[0] = g_ngrids[1] = g_ngrids[2] = 0;
    void *mgr = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RTrapGridManager_0", 0);
    if (!mgr) { logf_("grids: no trap grid manager"); return; }
    for (int s = 0; s < 3; s++)
    {
        TArray *a = (TArray *)((uint8_t *)mgr + 0x60 + 0x10 * s);
        for (int k = 0; a->data && k < a->num && g_ngrids[s] < MAX_GRIDS; k++)
        {
            void *g = ((void **)a->data)[k];
            if (!g || !looks_like_object((uint64_t)(uintptr_t)g)) continue;
            int ol = find_prop(g, L"Location"); if (ol < 0) continue;
            g_grids[s][g_ngrids[s]].loc = *(vec3 *)((uint8_t *)g + ol);
            g_grids[s][g_ngrids[s]++].tries = 0;

        }
    }
    logf_("grids: %d floor, %d wall, %d ceiling", g_ngrids[0], g_ngrids[1], g_ngrids[2]);
}
/* The minions' route: each lane's path nodes (RLane.PathNodes), warcamp end first, with the distance
   walked to each node, so any point can be placed along it (0 at the warcamp, 1 at the rift) and to
   its side (signed distance from the path, + to the left of the walking direction). */
#define MAX_LANES 4
#define MAX_LNODES 256
static struct { vec3 p[MAX_LNODES]; float cum[MAX_LNODES]; int n; } g_lanes[MAX_LANES];
static int g_nlanes = -1, g_kz_rift = -1;
static void load_lanes(void)
{
    if (g_nlanes >= 0) return;
    g_nlanes = 0;
    for (int r = 0; r < g_nrifts; r++) if (!g_rift_wc[r]) { g_kz_rift = r; break; }
    int off_nloc = -1;
    for (int l = 0; l < 16 && g_nlanes < MAX_LANES; l++)
    {
        wchar_t nm[24]; swprintf(nm, 24, L"RLane_%d", l);
        void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
        int on = lane ? find_prop(lane, L"PathNodes") : -1;
        if (on < 0) continue;
        TArray *a = (TArray *)((uint8_t *)lane + on);
        int n = 0;
        for (int k = 0; k < a->num && a->data && n < MAX_LNODES; k++)
        {
            void *node = ((void **)a->data)[k];
            if (!node) continue;
            if (off_nloc < 0) off_nloc = find_prop(node, L"Location");
            if (off_nloc < 0) break;
            g_lanes[g_nlanes].p[n++] = *(vec3 *)((uint8_t *)node + off_nloc);
        }
        if (n < 2) continue;
        /* warcamp end first: the end nearer our rift goes last */
        if (g_kz_rift >= 0)
        {
            float *rl = g_rift_loc[g_kz_rift];
            float d0 = (g_lanes[g_nlanes].p[0].x - rl[0]) * (g_lanes[g_nlanes].p[0].x - rl[0]) + (g_lanes[g_nlanes].p[0].y - rl[1]) * (g_lanes[g_nlanes].p[0].y - rl[1]);
            float d1 = (g_lanes[g_nlanes].p[n - 1].x - rl[0]) * (g_lanes[g_nlanes].p[n - 1].x - rl[0]) + (g_lanes[g_nlanes].p[n - 1].y - rl[1]) * (g_lanes[g_nlanes].p[n - 1].y - rl[1]);
            if (d0 < d1) for (int k = 0; k < n / 2; k++) { vec3 t = g_lanes[g_nlanes].p[k]; g_lanes[g_nlanes].p[k] = g_lanes[g_nlanes].p[n - 1 - k]; g_lanes[g_nlanes].p[n - 1 - k] = t; }
        }
        g_lanes[g_nlanes].cum[0] = 0;
        for (int k = 1; k < n; k++)
        {
            float dx = g_lanes[g_nlanes].p[k].x - g_lanes[g_nlanes].p[k - 1].x, dy = g_lanes[g_nlanes].p[k].y - g_lanes[g_nlanes].p[k - 1].y;
            g_lanes[g_nlanes].cum[k] = g_lanes[g_nlanes].cum[k - 1] + sqrtf(dx * dx + dy * dy);
        }
        g_lanes[g_nlanes].n = n;
        logf_("route: lane %d has %d path nodes, %.0f long, from %.0f %.0f to %.0f %.0f", g_nlanes, n, g_lanes[g_nlanes].cum[n - 1],
              g_lanes[g_nlanes].p[0].x, g_lanes[g_nlanes].p[0].y, g_lanes[g_nlanes].p[n - 1].x, g_lanes[g_nlanes].p[n - 1].y);
        g_nlanes++;
    }
}
/* Where a point is on the route: progress 0..1, side offset, and the walking direction there. -1 if no route. */
static float route_where(vec3 v, float *side, float *dirx, float *diry, int *lane_out)
{
    load_lanes();
    float best = 1e30f, t = -1;
    for (int l = 0; l < g_nlanes; l++)
        for (int k = 1; k < g_lanes[l].n; k++)
        {
            vec3 a = g_lanes[l].p[k - 1], b = g_lanes[l].p[k];
            float ex = b.x - a.x, ey = b.y - a.y, len2 = ex * ex + ey * ey;
            if (len2 < 1.f) continue;
            float u = ((v.x - a.x) * ex + (v.y - a.y) * ey) / len2; if (u < 0) u = 0; if (u > 1) u = 1;
            float px = a.x + ex * u, py = a.y + ey * u, dx = v.x - px, dy = v.y - py, d = dx * dx + dy * dy + 4.f * (v.z - (a.z + (b.z - a.z) * u)) * (v.z - (a.z + (b.z - a.z) * u));
            if (d >= best) continue;
            best = d; float len = sqrtf(len2);
            t = (g_lanes[l].cum[k - 1] + len * u) / g_lanes[l].cum[g_lanes[l].n - 1];
            if (side) *side = (ex * dy - ey * dx) / len;
            if (dirx) *dirx = ex / len;
            if (diry) *diry = ey / len;
            if (lane_out) *lane_out = l;
        }
    return t;
}
/* The point at progress t of a lane. */
static vec3 route_point(int l, float t, float *dirx, float *diry)
{
    float want = t * g_lanes[l].cum[g_lanes[l].n - 1];
    for (int k = 1; k < g_lanes[l].n; k++)
        if (g_lanes[l].cum[k] >= want || k == g_lanes[l].n - 1)
        {
            vec3 a = g_lanes[l].p[k - 1], b = g_lanes[l].p[k];
            float seg = g_lanes[l].cum[k] - g_lanes[l].cum[k - 1], u = seg > 1.f ? (want - g_lanes[l].cum[k - 1]) / seg : 0; if (u > 1) u = 1; if (u < 0) u = 0;
            float ex = b.x - a.x, ey = b.y - a.y, len = sqrtf(ex * ex + ey * ey);
            if (dirx) *dirx = len > 1 ? ex / len : 1;
            if (diry) *diry = len > 1 ? ey / len : 0;
            vec3 c = { a.x + (b.x - a.x) * u, a.y + (b.y - a.y) * u, a.z + (b.z - a.z) * u };
            return c;
        }
    return g_lanes[l].p[0];
}

/* Progress by straight lines from where the minions come into the map (the lane's far end) to our
   rift: 0 there, 1 at the rift, past 1 behind it. The lane's own path can double back, so this is
   steadier for "how far forward" and "behind the rift". */
static float entry_progress(vec3 v)
{
    load_lanes();
    if (g_nlanes <= 0 || g_kz_rift < 0) return -1;
    vec3 e = g_lanes[0].p[0]; float *r = g_rift_loc[g_kz_rift];
    float ex = r[0] - e.x, ey = r[1] - e.y, len2 = ex * ex + ey * ey;
    if (len2 < 1.f) return -1;
    return ((v.x - e.x) * ex + (v.y - e.y) * ey) / len2;   /* along the entry-to-rift line */
}

/* Side offset from the entry-to-rift line (+ to the left of the way in) and a point on it. */
static float entry_side(vec3 v)
{
    if (g_nlanes <= 0 || g_kz_rift < 0) return 0;
    vec3 e = g_lanes[0].p[0]; float *r = g_rift_loc[g_kz_rift];
    float ex = r[0] - e.x, ey = r[1] - e.y, len = sqrtf(ex * ex + ey * ey);
    if (len < 1.f) return 0;
    return ((v.x - e.x) * -ey + (v.y - e.y) * ex) / len;
}
static vec3 entry_point(float t, float *dx, float *dy)
{
    vec3 e = g_lanes[0].p[0]; float *r = g_rift_loc[g_kz_rift];
    float ex = r[0] - e.x, ey = r[1] - e.y, len = sqrtf(ex * ex + ey * ey);
    *dx = len > 1 ? ex / len : 1; *dy = len > 1 ? ey / len : 0;
    /* the floor height: the nearest walked spot's */
    vec3 c = { e.x + ex * t, e.y + ey * t, e.z };
    float bd = 1e30f;
    for (int k = 0; k < g_nspots; k++) { float ax = g_spots[k].x - c.x, ay = g_spots[k].y - c.y, d = ax * ax + ay * ay; if (d < bd) { bd = d; c.z = g_spots[k].z; } }
    return c;
}
/* Forks: where minions have walked two ways round something (the two sides of a room, round a
   pillar), the less-walked way is closed with barricades, so every minion takes the other way.
   From the walked spots: in steps of 2.5% along the route, the spots' side offsets split into two
   groups 500+ apart, each with 3+ spots. */
#define MAX_FORKS 3
static struct { int lane; float t0, t1, lo, hi; int left; } g_forks[MAX_FORKS];
static int g_nforks = -1;
static int cmp_float(const void *a, const void *b) { float d = *(const float *)a - *(const float *)b; return d < 0 ? -1 : d > 0; }
static void find_forks(void)
{
    if (g_nforks >= 0) return;
    g_nforks = 0;
    load_lanes();
    if (g_nlanes <= 0) return;
    static float pts[2400][3]; int np = load_walk_file(pts, 1200);
    for (int j = 0; j < g_nwalk && np < 2400; j++) { pts[np][0] = g_walk[j][0]; pts[np][1] = g_walk[j][1]; pts[np][2] = g_walk[j][2]; np++; }
    static float tt[2400], ss[2400];
    /* along and to the side of the straight entry-to-rift line (the lane's own path can stop short
       of the rift and double back: the room in front of the rift was never looked at) */
    for (int j = 0; j < np; j++) { vec3 v = { pts[j][0], pts[j][1], pts[j][2] + 40.f }; tt[j] = entry_progress(v); ss[j] = entry_side(v); }
    /* a run of steps where the walked spots split into a left and a right group (500+ apart); each
       side's spots and spread are kept apart, and the side with fewer spots is the one closed */
    int run = 0; float run_t = 0, l_lo = 0, l_hi = 0, r_lo = 0, r_hi = 0; int nl = 0, nr = 0;
    for (float t0 = 0.05f; t0 < 0.97f; t0 += 0.025f)
    {
        float off[400]; int n = 0;
        for (int j = 0; j < np && n < 400; j++) if (tt[j] >= t0 && tt[j] < t0 + 0.025f) off[n++] = ss[j];
        int found = 0;
        if (n >= 6)
        {
            qsort(off, n, sizeof off[0], cmp_float);
            for (int k = 3; k <= n - 3 && !found; k++)
                if (off[k] - off[k - 1] > 500.f && off[k - 1] < 0.f && off[k] > 0.f)   /* the two sides of the line */
                {
                    found = 1;
                    if (!run) { run_t = t0; l_lo = off[k]; l_hi = off[n - 1]; r_lo = off[0]; r_hi = off[k - 1]; nl = nr = 0; }
                    if (off[k] < l_lo) l_lo = off[k];
                    if (off[n - 1] > l_hi) l_hi = off[n - 1];
                    if (off[0] < r_lo) r_lo = off[0];
                    if (off[k - 1] > r_hi) r_hi = off[k - 1];
                    nl += n - k; nr += k;
                    run++;
                }
        }
        if ((!found || t0 + 0.025f >= 0.97f) && run)
        {
            int left = nl < nr, small = left ? nl : nr, big = left ? nr : nl;
            if (g_nforks < MAX_FORKS && small >= 8 && run >= 2)   /* a handful of strays isn't a second way */
            {
                g_forks[g_nforks].lane = 0; g_forks[g_nforks].t0 = run_t; g_forks[g_nforks].t1 = run_t + 0.025f * run;
                g_forks[g_nforks].lo = left ? l_lo : r_lo; g_forks[g_nforks].hi = left ? l_hi : r_hi; g_forks[g_nforks].left = left;
                logf_("route: two ways from %.0f%% to %.0f%% of the way: closing the %s one (%.0f to %.0f to the side; %d spots that way, %d the other)",
                      run_t * 100.f, (run_t + 0.025f * run) * 100.f, left ? "left" : "right", g_forks[g_nforks].lo, g_forks[g_nforks].hi, small, big);
                g_nforks++;
            }
            run = 0;
        }
    }
    if (!g_nforks) logf_("route: no forks seen (%d walked spots)", np);
}
/* Closing a fork's way at its narrowest point, where it takes the fewest barricades (the deepest
   such point, so minions walk in and have to come back out): along the
   fork, the free floor across that way is measured with the game's placement check (barricade
   middles every 250 out from the way's middle); the narrowest stretch is filled wall to wall,
   barricades every 500 (only where the opening is a whole number of barricades: a 250 gap lets
   minions through). Placed one a call; 0 when done. */
static int spot_free(vec3 c);
static float g_fork_t[MAX_FORKS], g_fork_a[MAX_FORKS], g_fork_b[MAX_FORKS];
static int g_fork_state[MAX_FORKS], g_fork_next[MAX_FORKS];   /* 0 not measured, 1 placing, 2 done */
static void *place_fork_block(void *pawn, void *place, int p_item, int p_loc, int p_ret, void *item, vec3 *where)
{
    find_forks();
    for (int f = 0; f < g_nforks; f++)
    {
        if (g_fork_state[f] == 2) continue;
        float dx, dy, px, py;
        if (g_fork_state[f] == 0)
        {
            g_fork_state[f] = 2;
            float mid = 0.5f * (g_forks[f].lo + g_forks[f].hi), bw = 1e9f;
            for (float t = g_forks[f].t0; t <= g_forks[f].t1 + 0.001f; t += 0.0125f)
            {
                vec3 c0 = entry_point(t, &dx, &dy); px = -dy; py = dx;
                /* the way's free floor at the side of its middle: out both ways until not free */
                float a = mid, b = mid; int ok = 1;
                vec3 c = { c0.x + px * mid, c0.y + py * mid, c0.z - 40.f };
                int fr = spot_free(c);
                if (fr < 0) { logf_("bots: fork: no placement check, left open"); return 0; }
                if (!fr) continue;
                for (int k = 1; k < 16; k++) { vec3 q = { c0.x + px * (mid - 250.f * k), c0.y + py * (mid - 250.f * k), c.z }; if (spot_free(q) != 1) break; a = mid - 250.f * k; if (k == 15) ok = 0; }
                for (int k = 1; k < 16; k++) { vec3 q = { c0.x + px * (mid + 250.f * k), c0.y + py * (mid + 250.f * k), c.z }; if (spot_free(q) != 1) break; b = mid + 250.f * k; if (k == 15) ok = 0; }
                if (!ok) continue;   /* no wall on a side: not a corridor here */
                /* the line itself must stay open: the closed way is wholly on its own side */
                if ((g_forks[f].left && a < 300.f) || (!g_forks[f].left && b > -300.f)) continue;
                /* barricades come in 500s: an opening 250 over leaves a gap minions fit through */
                if (fmodf(b - a + 1.f, 500.f) > 2.f) continue;
                /* as few barricades as anywhere, and of those the deepest (nearest the rift): minions
                   walk into the closed way, find the block late and walk back out (the user's tip) */
                if (b - a < bw - 1.f || (fabsf((b - a) - bw) < 1.f && t > g_fork_t[f])) { bw = b - a; g_fork_t[f] = t; g_fork_a[f] = a; g_fork_b[f] = b; }
            }
            if (bw > 2600.f) { logf_("bots: fork %d: no narrow place to close it, left open", f); continue; }
            g_fork_state[f] = 1; g_fork_next[f] = 0;
            logf_("bots: fork %d: closing it at %.0f%% of the way, %.0f wide (%d barricades)", f, g_fork_t[f] * 100.f, bw + 500.f, (int)((bw + 499.f) / 500.f) + 1);
        }
        vec3 c0 = entry_point(g_fork_t[f], &dx, &dy); px = -dy; py = dx;
        /* each barricade next to where the last one really went (the game snaps them to its grid,
           so the planned 500 steps can drift and leave a barricade-wide hole) */
        static float last_off[MAX_FORKS]; static int have_last[MAX_FORKS];
        for (int tries = 0; tries < 8; tries++)
        {
            float off = have_last[f] ? last_off[f] + 500.f : g_fork_a[f];
            if (tries & 1) off += (tries & 2) ? -250.f : 250.f;   /* a miss: try a quarter step either way */
            if (off > g_fork_b[f] + 260.f) { g_fork_state[f] = 2; break; }
            vec3 c = { c0.x + px * off, c0.y + py * off, c0.z - 40.f };
            uint8_t pp[96] = {0};
            *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
            ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
            void *trap = *(void **)(pp + p_ret);
            if (trap)
            {
                int ol = find_prop(trap, L"Location");
                vec3 at = ol > 0 ? *(vec3 *)((uint8_t *)trap + ol) : c;
                last_off[f] = (at.x - c0.x) * px + (at.y - c0.y) * py; have_last[f] = 1;
                if (last_off[f] >= g_fork_b[f] - 1.f) g_fork_state[f] = 2;   /* reached the far wall */
                *where = at; return trap;
            }
            if (tries == 7) { g_fork_state[f] = 2; logf_("bots: fork %d: a barricade wouldn't fit at %.0f, stopped", f, off); }
        }
    }
    return 0;
}

/* ---- Funnelling: the game's own walkable floor (its navmesh), so the bots know every way to the
   rift, walked or not (the user: Banquet Hall has more ways than minions have walked). From it,
   barricade cuts that close the extra ways, so every set of warcamps' minions ends up in one area,
   and the kill zone goes there. RSingletonManager.HasValidPath(Start, End, out Distance) answers a
   path query; SnapToNavMesh(pos) puts a point onto the walkable floor. */
static void *g_nav_obj, *g_nav_hvp, *g_nav_snap;
static void *g_barr_tmpl;   /* a bot's barricade trap template (for the game's placement answers) */
static int spot_code(void *tmpl, vec3 c);
static int spot_snap(void *tmpl, vec3 c, vec3 *out);
static void *g_nav_tr; static int g_nav_te = -1, g_nav_ts, g_nav_tret;
static void *g_nav_ft; static int g_nav_fe = -1, g_nav_fs, g_nav_fr;
static int g_nav_hs = -1, g_nav_he, g_nav_hd, g_nav_hr, g_nav_sp = -1, g_nav_sl, g_nav_su, g_nav_sr;
static int nav_init(void)
{
    static int done;
    if (done) return g_nav_hvp != 0;
    done = 1;
    static const wchar_t *names[] = { L"RSingletonManager_0", L"RSingletonManager_1", L"Default__RSingletonManager" };
    for (int k = 0; k < 3 && !g_nav_hvp; k++)
    {
        void *o = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, names[k], 0);
        void *f = o ? find_func(o, L"HasValidPath") : 0;
        if (!f) continue;
        g_nav_obj = o; g_nav_hvp = f;
        g_nav_hs = fn_parm_off(f, L"Start"); g_nav_he = fn_parm_off(f, L"End"); g_nav_hd = fn_parm_off(f, L"Distance"); g_nav_hr = fn_parm_off(f, L"ReturnValue");
        g_nav_snap = find_func(o, L"SnapToNavMesh");
        if (g_nav_snap) { g_nav_sp = fn_parm_off(g_nav_snap, L"pos"); g_nav_sl = fn_parm_off(g_nav_snap, L"navLayer"); g_nav_su = fn_parm_off(g_nav_snap, L"usePath"); g_nav_sr = fn_parm_off(g_nav_snap, L"ReturnValue"); }
        g_nav_tr = find_func(o, L"Trace");
        if (g_nav_tr) { g_nav_te = fn_parm_off(g_nav_tr, L"TraceEnd"); g_nav_ts = fn_parm_off(g_nav_tr, L"TraceStart"); g_nav_tret = fn_parm_off(g_nav_tr, L"ReturnValue"); if (g_nav_te < 0 || g_nav_tret < 0) g_nav_tr = 0; }
        g_nav_ft = find_func(o, L"FastTrace");
        if (g_nav_ft) { g_nav_fe = fn_parm_off(g_nav_ft, L"TraceEnd"); g_nav_fs = fn_parm_off(g_nav_ft, L"TraceStart"); g_nav_fr = fn_parm_off(g_nav_ft, L"ReturnValue"); if (g_nav_fe < 0 || g_nav_fs < 0 || g_nav_fr < 0) g_nav_ft = 0; }
        logf_("funnel: wall traces %s", g_nav_ft ? "found" : "not found");
        logf_("funnel: path checks on %ls (start@%d end@%d dist@%d ret@%d; snap %s)", names[k], g_nav_hs, g_nav_he, g_nav_hd, g_nav_hr, g_nav_snap ? "found" : "not found");
    }
    if (!g_nav_hvp || g_nav_hs < 0 || g_nav_he < 0 || g_nav_hd < 0 || g_nav_hr < 0) { g_nav_hvp = 0; logf_("funnel: no path checks found"); }
    return g_nav_hvp != 0;
}
/* Actor.FastTrace(TraceEnd, TraceStart): True when no wall is in between. HasValidPath only tells
   whether the two points are on connected floor at all (any limit above 0 answered yes for far-apart
   points), so neighbouring cells with a wall between them looked linked: the trace tells them apart. */
static float g_nav_fz = 100.f; static int g_nav_fuse;   /* trace height; whether traces are used */
/* Actor.Trace gives the actor hit, so what blocks can be told apart: whatever is hit over ground
   minions walk (a volume, a decoration) isn't a wall; those classes are ignored after the test. */
static void *g_nav_ign[8]; static int g_nav_nign;
static void *nav_hit(vec3 a, vec3 b)
{
    uint8_t q[256] = {0};
    a.z += g_nav_fz; b.z += g_nav_fz;
    *(vec3 *)(q + g_nav_te) = b; if (g_nav_ts >= 0) *(vec3 *)(q + g_nav_ts) = a;
    static int o_loc = -2; if (o_loc == -2) o_loc = find_prop(g_nav_obj, L"Location");
    vec3 keep = {0};
    if (o_loc >= 0) { keep = *(vec3 *)((uint8_t *)g_nav_obj + o_loc); *(vec3 *)((uint8_t *)g_nav_obj + o_loc) = a; }
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_nav_obj, g_nav_tr, q, 0);
    if (o_loc >= 0) *(vec3 *)((uint8_t *)g_nav_obj + o_loc) = keep;
    return *(void **)(q + g_nav_tret);
}
__attribute__((unused)) static int nav_clear(vec3 a, vec3 b)
{
    if (g_nav_tr && g_nav_fuse)
    {
        void *h = nav_hit(a, b);
        if (!h) return 1;
        void *cls = *(void **)((uint8_t *)h + 0x50);
        for (int k = 0; k < g_nav_nign; k++) if (g_nav_ign[k] == cls) return 1;
        return 0;
    }
    if (!g_nav_ft || !g_nav_fuse) return 1;
    uint8_t q[128] = {0};
    a.z += g_nav_fz; b.z += g_nav_fz;   /* about waist high: over kerbs, under walls */
    *(vec3 *)(q + g_nav_fe) = b; *(vec3 *)(q + g_nav_fs) = a;
    /* called this way, execFastTrace takes TraceStart as left out and starts at the actor's own
       Location (seen in the game's code: every trace started at the manager, so all hit). The
       manager is a bookkeeping actor that never moves: its Location is set to the start for the
       call and put back after. */
    static int o_loc = -2; if (o_loc == -2) o_loc = find_prop(g_nav_obj, L"Location");
    vec3 keep = {0};
    if (o_loc >= 0) { keep = *(vec3 *)((uint8_t *)g_nav_obj + o_loc); *(vec3 *)((uint8_t *)g_nav_obj + o_loc) = a; }
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_nav_obj, g_nav_ft, q, 0);
    if (o_loc >= 0) *(vec3 *)((uint8_t *)g_nav_obj + o_loc) = keep;
    return (q[g_nav_fr] & 1) != 0;
}
/* HasValidPath's Distance goes in, not out (execHasValidPath passes it by value to the path query):
   a path no longer than that, it seems (0 answered no to everything). */
static int nav_path(vec3 a, vec3 b, float maxd)
{
    uint8_t q[128] = {0};
    *(vec3 *)(q + g_nav_hs) = a; *(vec3 *)(q + g_nav_he) = b; *(float *)(q + g_nav_hd) = maxd;
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_nav_obj, g_nav_hvp, q, 0);
    return (q[g_nav_hr] & 1) != 0;
}
static int nav_snap(vec3 p, vec3 *out)
{
    if (!g_nav_snap || g_nav_sp < 0 || g_nav_sr < 0) { *out = p; return 1; }
    uint8_t q[128] = {0};
    *(vec3 *)(q + g_nav_sp) = p;
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(g_nav_obj, g_nav_snap, q, 0);
    *out = *(vec3 *)(q + g_nav_sr);
    return out->x != 0.f || out->y != 0.f || out->z != 0.f;
}
/* the floor as a grid of cells (500 apart, wider on big maps), joined where the game walks from one
   to the next directly */
#define FN_MAX 10000
static int g_fn_w, g_fn_h, g_fn_n, g_fn_ready;
static float g_fn_x0, g_fn_y0, g_fn_step;
static vec3 g_fn_pos[FN_MAX];
static unsigned char g_fn_ok[FN_MAX], g_fn_edge[FN_MAX], g_fn_blk[FN_MAX]; static signed char g_fn_code[FN_MAX];   /* code: the game's answer for a barricade there */   /* edge: 1 to the +x cell, 2 to the +y cell */
static float g_fn_dr[FN_MAX], g_fn_dg[4][FN_MAX];
static int g_fn_pr[FN_MAX], g_fn_start[4], g_fn_ng, g_fn_rift = -1;
static unsigned char g_fn_common[FN_MAX];
static vec3 g_door_decoy[8]; static int g_door_decoy_ok[8];   /* decoy spots, two per way in (planned) */
static float g_fn_snapoff[FN_MAX][2];   /* how far off its line the game snaps a barricade at a point (-1 not asked) */
#define FN_MAXCUT 16
static struct { int n, horiz, partial; int cell[24]; } g_cuts[FN_MAXCUT];   /* partial: a wall from one side (cell[0] at the wall) */
static int g_fm_path[400], g_fm_n;   /* the shared route through the kill zone (after the funnel and its walls) */
static int g_ncuts, g_cut_state[FN_MAXCUT];
static int g_funnel;   /* cuts chosen: the minions will walk where the grid says, not where they did */
static int g_funnel_dry = 0;
static int g_fn_cut_wave = 1;   /* the round (0-based) the funnel's cuts are due from */
static int g_fn_planned;   /* the funnel has been planned (or found not needed) */
/* When the rift loses points: which minions are near it and where they stand, so a run's log shows
   which way they got in. */
static void leak_report(void)
{
    if (g_fn_rift < 0) return;
    vec3 r = g_fn_pos[g_fn_rift];
    char out[600]; int len = 0, shown = 0, nnear = 0;
    for (int l = 0; l < 16; l++)
    {
        wchar_t ln[24]; swprintf(ln, 24, L"RLane_%d", l);
        void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, ln, 0);
        int om = lane ? find_prop(lane, L"Minions") : -1;
        if (om <= 0) continue;
        TArray *ar = (TArray *)((uint8_t *)lane + om);
        for (int i = 0; i < ar->num && i < 200; i++)
        {
            void *m = ((void **)ar->data)[i];
            if (!m) continue;
            int op = find_prop(m, L"Pawn");
            void *pw = op > 0 ? *(void **)((uint8_t *)m + op) : m;
            if (!pw) continue;
            int ol = find_prop(pw, L"Location");
            if (ol <= 0) continue;
            vec3 a = *(vec3 *)((uint8_t *)pw + ol);
            float dx = a.x - r.x, dy = a.y - r.y;
            if (dx * dx + dy * dy > 3000.f * 3000.f) continue;
            nnear++;
            if (shown < 5 && len < (int)sizeof out - 80)
            {
                char nm[64] = "?"; obj_name(pw, nm, sizeof nm);
                len += snprintf(out + len, sizeof out - len, " %s@%.0f,%.0f", nm, a.x, a.y);
                shown++;
            }
        }
    }
    logf_("leak: %d minions within 3000 of the rift (%.0f %.0f):%s", nnear, r.x, r.y, len ? out : " none");
}
/* how many ways in (sets of warcamps 3000+ apart) */
static int fn_doors(void)
{
    float gx[8], gy[8]; int ng = 0;
    for (int i = 0; i < g_nrifts; i++)
    {
        if (!g_rift_wc[i]) continue;
        int j = 0; for (; j < ng; j++) { float dx = g_rift_loc[i][0] - gx[j], dy = g_rift_loc[i][1] - gy[j]; if (dx * dx + dy * dy < 3000.f * 3000.f) break; }
        if (j == ng && ng < 8) { gx[ng] = g_rift_loc[i][0]; gy[ng] = g_rift_loc[i][1]; ng++; }
    }
    return ng;
}   /* plan and write it down, build nothing (until a plan is checked) */
static int fn_nb(int c, int d)   /* neighbour in direction d (0 +x, 1 -x, 2 +y, 3 -y) through an edge, or -1 */
{
    int x = c % g_fn_w, y = c / g_fn_w;
    switch (d)
    {
    case 0: return x + 1 < g_fn_w && (g_fn_edge[c] & 1) ? c + 1 : -1;
    case 1: return x > 0 && (g_fn_edge[c - 1] & 1) ? c - 1 : -1;
    case 2: return y + 1 < g_fn_h && (g_fn_edge[c] & 2) ? c + g_fn_w : -1;
    default: return y > 0 && (g_fn_edge[c - g_fn_w] & 2) ? c - g_fn_w : -1;
    }
}
static void fn_dijkstra(int s, float *D, int *pr)
{
    static int heap[FN_MAX * 4]; int hn = 0;
    for (int k = 0; k < g_fn_n; k++) { D[k] = 1e30f; if (pr) pr[k] = -1; }
    if (s < 0 || g_fn_blk[s]) return;
    D[s] = 0; heap[hn++] = s;
    while (hn)
    {
        /* pop the nearest (a plain binary heap on D) */
        int u = heap[0]; heap[0] = heap[--hn];
        for (int i = 0;;)
        {
            int l = 2 * i + 1, r = l + 1, m = i;
            if (l < hn && D[heap[l]] < D[heap[m]]) m = l;
            if (r < hn && D[heap[r]] < D[heap[m]]) m = r;
            if (m == i) break;
            int t = heap[i]; heap[i] = heap[m]; heap[m] = t; i = m;
        }
        for (int d = 0; d < 4; d++)
        {
            int v = fn_nb(u, d);
            if (v < 0 || g_fn_blk[v]) continue;
            float nd = D[u] + g_fn_step;
            if (nd >= D[v] - 0.5f) continue;
            D[v] = nd; if (pr) pr[v] = u;
            if (hn < FN_MAX * 4)
            {
                int i = hn++; heap[i] = v;
                while (i > 0 && D[heap[(i - 1) / 2]] > D[heap[i]]) { int p = (i - 1) / 2, t = heap[p]; heap[p] = heap[i]; heap[i] = t; i = p; }
            }
        }
    }
}
static int fn_at(float x, float y)
{
    int i = (int)floorf((x - g_fn_x0) / g_fn_step + 0.5f), j = (int)floorf((y - g_fn_y0) / g_fn_step + 0.5f);
    if (i < 0 || j < 0 || i >= g_fn_w || j >= g_fn_h) return -1;
    return j * g_fn_w + i;
}
/* Where minions have walked on this map over all runs so far (omdu_walked_<map>.txt, "x y count",
   the trails added up). Floor the game won't take a barricade on (the strips beside a corridor, a
   stage, decoration) and no minion has ever walked is a wall to the planner: the funnel's blocks
   then close a corridor as a player would (Throne Room: two barricades, the user). */
#define WALKED_MAX 6000
static float g_wk_x[WALKED_MAX], g_wk_y[WALKED_MAX]; static int g_wk_c[WALKED_MAX], g_wk_n = -1; static long g_wk_total;
static int walked_file(char *out, size_t n)
{
    spotfile_name();
    if (!g_spotfile[0]) return 0;
    snprintf(out, n, "%s", g_spotfile);
    char *b = strstr(out, "omdu_botspots_"); if (!b) return 0;
    char map[96]; snprintf(map, sizeof map, "%s", b + 14); char *dot = strrchr(map, '.'); if (dot) *dot = 0;
    snprintf(b, n - (b - out), "omdu_walked_%s.txt", map);
    return 1;
}
static void walked_load(void)
{
    if (g_wk_n >= 0) return;
    g_wk_n = 0; g_wk_total = 0;
    char fn[MAX_PATH]; if (!walked_file(fn, sizeof fn)) return;
    FILE *f = fopen(fn, "r"); if (!f) return;
    char line[128];
    while (fgets(line, sizeof line, f) && g_wk_n < WALKED_MAX)
    {
        float x, y; int c;
        if (line[0] == '#' || sscanf(line, "%f %f %d", &x, &y, &c) != 3) continue;
        g_wk_x[g_wk_n] = x; g_wk_y[g_wk_n] = y; g_wk_c[g_wk_n] = c; g_wk_n++; g_wk_total += c;
    }
    fclose(f);
}
static int walked_at(float x, float y, float r)
{
    int best = 0;
    for (int i = 0; i < g_wk_n; i++) { float dx = g_wk_x[i] - x, dy = g_wk_y[i] - y; if (dx * dx + dy * dy <= r * r && g_wk_c[i] > best) best = g_wk_c[i]; }
    return best;
}
/* Blocks the game wouldn't build where planned: a barricade asked for on the line landed well off
   it (the trap grid there snaps it elsewhere: Throne Room's loop exit, where it closed the wrong way).
   Each such block's middle is kept per map (omdu_badcuts_<map>.txt) and the plan leaves it out. */
static float g_bad_x[64], g_bad_y[64]; static int g_bad_n = -1;
static int badcuts_file(char *out, size_t n)
{
    if (!walked_file(out, n)) return 0;
    char *b = strstr(out, "omdu_walked_"); if (!b) return 0;
    char rest[128]; snprintf(rest, sizeof rest, "%s", b + 12);
    snprintf(b, n - (b - out), "omdu_badcuts_%s", rest);
    return 1;
}
static void badcuts_load(void)
{
    if (g_bad_n >= 0) return;
    g_bad_n = 0;
    char fn[MAX_PATH]; if (!badcuts_file(fn, sizeof fn)) return;
    FILE *f = fopen(fn, "r"); if (!f) return;
    char line[128];
    while (fgets(line, sizeof line, f) && g_bad_n < 64)
        if (line[0] != '#' && sscanf(line, "%f %f", &g_bad_x[g_bad_n], &g_bad_y[g_bad_n]) == 2) g_bad_n++;
    fclose(f);
}
static int badcut_near(float x, float y)
{
    badcuts_load();
    for (int i = 0; i < g_bad_n; i++) { float dx = g_bad_x[i] - x, dy = g_bad_y[i] - y; if (dx * dx + dy * dy < 450.f * 450.f) return 1; }
    return 0;
}
/* Where the minions really walk: every 2 s of fighting each minion's floor-grid point gets counted,
   written to omdu_trail_<map>_<port>.txt ("x y count") each wave. Drawn over the floor map it shows
   the route they take, the kill zone or not. */
static unsigned short g_trail[FN_MAX];
static void trail_sample(int wave)
{
    if (!g_fn_n) return;
    for (int l = 0; l < 16; l++)
    {
        wchar_t ln[24]; swprintf(ln, 24, L"RLane_%d", l);
        void *lane = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, ln, 0);
        int om = lane ? find_prop(lane, L"Minions") : -1;
        if (om <= 0) continue;
        TArray *ar = (TArray *)((uint8_t *)lane + om);
        for (int i = 0; i < ar->num && i < 200; i++)
        {
            void *m = ((void **)ar->data)[i];
            if (!m) continue;
            int op = find_prop(m, L"Pawn");
            void *pw = op > 0 ? *(void **)((uint8_t *)m + op) : m;
            int ol = pw ? find_prop(pw, L"Location") : -1;
            if (ol <= 0) continue;
            vec3 a = *(vec3 *)((uint8_t *)pw + ol);
            int c = fn_at(a.x, a.y);
            if (c >= 0 && g_trail[c] < 60000) g_trail[c]++;
        }
    }
    static int written = -1;
    static ULONGLONG wr_at;
    ULONGLONG now = GetTickCount64();
    if (written == wave && now < wr_at) return;
    written = wave; wr_at = now + 20000;
    spotfile_name();
    if (!g_spotfile[0]) return;
    char fnm[MAX_PATH]; snprintf(fnm, sizeof fnm, "%s", g_spotfile);
    char *b = strstr(fnm, "omdu_botspots_"); if (!b) return;
    char map[96]; snprintf(map, sizeof map, "%s", b + 14); char *dot = strrchr(map, '.'); if (dot) *dot = 0;
    snprintf(b, sizeof fnm - (b - fnm), "omdu_trail_%s_%d.txt", map, g_log_port);
    FILE *f = fopen(fnm, "w");
    if (!f) return;
    fprintf(f, "# minion counts per floor point (every 2 s of fighting), up to wave %d\n", wave);
    for (int c = 0; c < g_fn_n; c++) if (g_trail[c]) fprintf(f, "%.0f %.0f %d\n", g_fn_pos[c].x, g_fn_pos[c].y, g_trail[c]);
    fclose(f);
    /* and this run's added to the map's walked record */
    walked_load();
    char wf[MAX_PATH];
    if (walked_file(wf, sizeof wf) && (f = fopen(wf, "w")))
    {
        static unsigned char used[WALKED_MAX];
        memset(used, 0, sizeof used);
        fprintf(f, "# where minions walked on this map, all runs (x y count)\n");
        for (int c = 0; c < g_fn_n; c++)
        {
            if (!g_trail[c]) continue;
            int add = g_trail[c];
            for (int i = 0; i < g_wk_n; i++) { float dx = g_wk_x[i] - g_fn_pos[c].x, dy = g_wk_y[i] - g_fn_pos[c].y; if (!used[i] && dx * dx + dy * dy <= 125.f * 125.f) { used[i] = 1; add += g_wk_c[i]; break; } }
            fprintf(f, "%.0f %.0f %d\n", g_fn_pos[c].x, g_fn_pos[c].y, add);
        }
        for (int i = 0; i < g_wk_n; i++) if (!used[i]) fprintf(f, "%.0f %.0f %d\n", g_wk_x[i], g_wk_y[i], g_wk_c[i]);
        fclose(f);
    }
}
/* How much of the stretch around c (1500 either way along the walk) is a corridor a zigzag maze fits
   in: walls on both sides 1000-2600 apart. 0..7. A kill zone out on open floor builds no rows (Banquet
   Hall: one row, the rest of the coin spread as floor traps). */
static int fn_corridor(int c)
{
    int e = c; for (int k = 0; k < 4 && g_fn_pr[e] >= 0; k++) e = g_fn_pr[e];
    float ax = g_fn_pos[e].x - g_fn_pos[c].x, ay = g_fn_pos[e].y - g_fn_pos[c].y, l = sqrtf(ax * ax + ay * ay);
    if (l < 1.f) return 0;
    ax /= l; ay /= l;
    int good = 0;
    for (int t = -3; t <= 3; t++)
    {
        float cx = g_fn_pos[c].x + ax * 500.f * t, cy = g_fn_pos[c].y + ay * 500.f * t, w = 0;
        int open = 1;
        for (int sd = -1; sd <= 1; sd += 2)
            for (float d = 125.f; d <= 3000.f; d += 125.f)
            {
                int q = fn_at(cx - ay * d * sd, cy + ax * d * sd);
                if (q < 0 || !g_fn_ok[q]) { w += d; break; }
                if (d >= 3000.f) open = 0;
            }
        if (open && w >= 1000.f && w <= 2600.f) good++;
    }
    return good;
}
static int fn_cell_near(float x, float y, int need_dr)
{
    int b = -1; float bd = 1e30f;
    for (int c = 0; c < g_fn_n; c++)
    {
        if (!g_fn_ok[c] || g_fn_blk[c] || (need_dr && g_fn_dr[c] > 1e29f)) continue;
        float dx = g_fn_pos[c].x - x, dy = g_fn_pos[c].y - y, d = dx * dx + dy * dy;
        if (d < bd) { bd = d; b = c; }
    }
    return b;
}
/* with the cells in g_fn_blk closed: every set's walk to the rift. -1 if a set can't reach it, else the
   length of the shared walk (the furthest-out cell every set's shortest walk passes) */
static float fn_eval(void)
{
    fn_dijkstra(g_fn_rift, g_fn_dr, g_fn_pr);
    for (int g = 0; g < g_fn_ng; g++) if (g_fn_dr[g_fn_start[g]] > 1e29f) return -1;
    for (int c = 0; c < g_fn_n; c++) g_fn_common[c] = g_fn_dr[c] < 1e29f;
    for (int g = 0; g < g_fn_ng; g++)
    {
        fn_dijkstra(g_fn_start[g], g_fn_dg[g], 0);
        float lim = g_fn_dr[g_fn_start[g]] + 0.5f * g_fn_step;   /* on one of its shortest walks (a grid has many of equal length) */
        for (int c = 0; c < g_fn_n; c++) if (g_fn_dg[g][c] + g_fn_dr[c] > lim) g_fn_common[c] = 0;
    }
    /* the shared walk, counted where traps go: a step of floor that takes no barricade (stairs, a
       stage) counts a fifth. A shared walk down stairs held no traps and lost wave 1 (Throne Room,
       autotest), so the plan picks blocks that share the walk over trap floor */
    int mc = -1;
    for (int c = 0; c < g_fn_n; c++) if (g_fn_common[c] && (mc < 0 || g_fn_dr[c] > g_fn_dr[mc])) mc = c;
    if (mc < 0) return 0;
    float m = 0;
    for (int c = mc, n = 0; c >= 0 && n < FN_MAX; c = g_fn_pr[c], n++)
    {
        int p2 = g_fn_pr[c];
        float d = p2 >= 0 ? g_fn_dr[c] - g_fn_dr[p2] : 0.f;
        m += g_fn_code[c] == 0 ? d : 0.2f * d;
    }
    return m;
}
/* how near a cell is to a spawn or the rift, in cells (cuts stay clear of both) */
static int fn_near_end(int c)
{
    float lim = 1500.f;
    if (g_fn_rift >= 0) { float dx = g_fn_pos[c].x - g_fn_pos[g_fn_rift].x, dy = g_fn_pos[c].y - g_fn_pos[g_fn_rift].y; if (dx * dx + dy * dy < lim * lim) return 1; }
    for (int g = 0; g < g_fn_ng; g++) { int s = g_fn_start[g]; float dx = g_fn_pos[c].x - g_fn_pos[s].x, dy = g_fn_pos[c].y - g_fn_pos[s].y; if (dx * dx + dy * dy < lim * lim) return 1; }
    return 0;
}
/* the run of floor across the way at c (along x if horiz, else y), wall to wall: up to 7 cells */
#define FN_SEGMAX 16
/* Can a row of barricades cover these points? A barricade is two points wide: a point that takes none
   (broken planks, a ledge's edge) is covered by one on the point beside it, so it may sit next to one
   that takes a barricade, never two in a row (Throne Room: the user blocks over the planks so). */
static int fn_coverable(const int *pt, int n)
{
    for (int q = 0; q < n; q++)
    {
        int c = g_fn_code[pt[q]];
        if (c == 0) continue;
        if (c == 7 || c == 8 || c < 0) return 0;
        int l = q > 0 && g_fn_code[pt[q - 1]] == 0, r = q + 1 < n && g_fn_code[pt[q + 1]] == 0;
        if (!l && !r) return 0;
    }
    return 1;
}
static int fn_segment(int c, int horiz, int *out)
{
    int n = 0, a = c, b = c, lim = (int)(3000.f / g_fn_step);
    if (lim > FN_SEGMAX - 1) lim = FN_SEGMAX - 1;
    int dpos = horiz ? 0 : 2, dneg = horiz ? 1 : 3;
    for (;;) { int v = fn_nb(a, dneg); if (v < 0 || g_fn_blk[v]) break; a = v; if (++n >= lim) return 0; }
    for (;;) { int v = fn_nb(b, dpos); if (v < 0 || g_fn_blk[v]) break; b = v; if (++n >= lim) return 0; }
    int k = 0;
    for (int v = a; ; v = fn_nb(v, dpos)) { out[k++] = v; if (v == b || k >= FN_SEGMAX) break; }
    return fn_coverable(out, k) ? k : 0;
}
static int fn_bars(int n) { return (int)((n * g_fn_step + 499.f) / 500.f); }   /* barricades a run of n points takes */
static int walked_near(vec3 c, float rad);
static void funnel_plan(void)
{
    static int done;
    if (done || !g_barr_tmpl) return;   /* (the barricade's template comes with a bot's first trap) */
    done = 1; g_fn_planned = 1;
    if (!nav_init() || g_kz_rift < 0) return;
    /* the sets of warcamps (each a way in; 3000 apart or more) */
    float gx[4], gy[4], gz[4]; int ng = 0;
    for (int i = 0; i < g_nrifts; i++)
    {
        if (!g_rift_wc[i]) continue;
        int j = 0;
        for (; j < ng; j++) { float dx = g_rift_loc[i][0] - gx[j], dy = g_rift_loc[i][1] - gy[j]; if (dx * dx + dy * dy < 3000.f * 3000.f) break; }
        if (j == ng && ng < 4) { gx[ng] = g_rift_loc[i][0]; gy[ng] = g_rift_loc[i][1]; gz[ng] = g_rift_loc[i][2]; ng++; }
    }
    if (ng < 2) { logf_("funnel: one way in, nothing to funnel"); return; }
    /* when each door opens (omdu_lanes_<map>.txt, from earlier matches): the cuts wait for the round
       before the second one */
    {
        int gw[4] = { 99, 99, 99, 99 };
        spotfile_name();
        char fn[MAX_PATH]; snprintf(fn, sizeof fn, "%s", g_spotfile);
        char *b = strstr(fn, "omdu_botspots_");
        if (b)
        {
            char map[96]; snprintf(map, sizeof map, "%s", b + 14);
            snprintf(b, sizeof fn - (b - fn), "omdu_lanes_%s", map);
            FILE *f = fopen(fn, "r");
            int l, w; float lx, ly;
            if (f)
            {
                while (fscanf(f, "lane %d wave %d from %f %f\n", &l, &w, &lx, &ly) == 4)
                {
                    int bj = -1; float bd = 6000.f * 6000.f;
                    for (int j = 0; j < ng; j++) { float dx = lx - gx[j], dy = ly - gy[j], d = dx * dx + dy * dy; if (d < bd) { bd = d; bj = j; } }
                    if (bj >= 0 && w < gw[bj]) gw[bj] = w;
                }
                fclose(f);
            }
        }
        int w1 = 99, w2 = 99;
        for (int j = 0; j < ng; j++) { if (gw[j] < w1) { w2 = w1; w1 = gw[j]; } else if (gw[j] < w2) w2 = gw[j]; }
        g_fn_cut_wave = w2 < 99 ? (w2 - 1 > 0 ? w2 - 1 : 0) : 1;
        logf_("funnel: doors open in wave %d and %d: the funnel's cuts from round %d", w1, w2, g_fn_cut_wave + 1);
    }
    /* the grid over everything walked, the warcamps and the rift */
    float x0 = g_rift_loc[g_kz_rift][0], x1 = x0, y0 = g_rift_loc[g_kz_rift][1], y1 = y0;
    for (int k = 0; k < g_nspots; k++) { if (g_spots[k].x < x0) x0 = g_spots[k].x; if (g_spots[k].x > x1) x1 = g_spots[k].x; if (g_spots[k].y < y0) y0 = g_spots[k].y; if (g_spots[k].y > y1) y1 = g_spots[k].y; }
    for (int j = 0; j < ng; j++) { if (gx[j] < x0) x0 = gx[j]; if (gx[j] > x1) x1 = gx[j]; if (gy[j] < y0) y0 = gy[j]; if (gy[j] > y1) y1 = gy[j]; }
    x0 -= 1500.f; y0 -= 1500.f; x1 += 1500.f; y1 += 1500.f;
    /* every 250: the game's walkable floor (SnapToNavMesh lands on the point itself) and its answer
       for a barricade there. Off the floor (walls, pillars, outside) the snap lands elsewhere. */
    float step = 250.f;
    while ((int)((x1 - x0) / step + 1) * (int)((y1 - y0) / step + 1) > FN_MAX) step += 125.f;
    g_fn_step = step; g_fn_x0 = x0; g_fn_y0 = y0;
    g_fn_w = (int)((x1 - x0) / step + 1); g_fn_h = (int)((y1 - y0) / step + 1); g_fn_n = g_fn_w * g_fn_h;
    LARGE_INTEGER f0, t0, t1; QueryPerformanceFrequency(&f0); QueryPerformanceCounter(&t0);
    int nok = 0, ned = 0, nfree = 0;
    for (int c = 0; c < g_fn_n; c++)
    {
        vec3 p = { x0 + step * (c % g_fn_w), y0 + step * (c / g_fn_w), g_rift_loc[g_kz_rift][2] };
        /* the floor height to look at: the nearest walked spot's (or a warcamp's) */
        float bd = 1e30f;
        for (int k = 0; k < g_nspots; k++) { float dx = g_spots[k].x - p.x, dy = g_spots[k].y - p.y, d = dx * dx + dy * dy; if (d < bd) { bd = d; p.z = g_spots[k].z; } }
        for (int j = 0; j < ng; j++) { float dx = gx[j] - p.x, dy = gy[j] - p.y, d = dx * dx + dy * dy; if (d < bd) { bd = d; p.z = gz[j]; } }
        vec3 s;
        g_fn_ok[c] = 0; g_fn_edge[c] = 0; g_fn_blk[c] = 0; g_fn_code[c] = -1; g_fn_snapoff[c][0] = g_fn_snapoff[c][1] = -1.f;
        if (nav_snap(p, &s) && fabsf(s.x - p.x) <= step * 0.52f && fabsf(s.y - p.y) <= step * 0.52f && fabsf(s.z - p.z) < 700.f)
        {
            g_fn_ok[c] = 1; g_fn_pos[c] = s; nok++;
            vec3 q = s; q.z -= 40.f;
            g_fn_code[c] = (signed char)spot_code(g_barr_tmpl, q);
            if (!g_fn_code[c]) nfree++;
        }
    }
    /* floor that takes no barricade and no minion has ever walked (with enough runs on record): a wall */
    walked_load();
    int nwall = 0;
    if (g_wk_total >= 300)
        for (int c = 0; c < g_fn_n; c++)
        {
            if (!g_fn_ok[c] || g_fn_code[c] == 0 || g_fn_code[c] == 8) continue;
            vec3 a = g_fn_pos[c];
            int nearkey = 0;
            { float dx = a.x - g_rift_loc[g_kz_rift][0], dy = a.y - g_rift_loc[g_kz_rift][1]; if (dx * dx + dy * dy < 1500.f * 1500.f) nearkey = 1; }
            for (int j = 0; j < ng && !nearkey; j++) { float dx = a.x - gx[j], dy = a.y - gy[j]; if (dx * dx + dy * dy < 1500.f * 1500.f) nearkey = 1; }
            if (nearkey || walked_at(a.x, a.y, 180.f) > 0) continue;
            /* only the strips beside trap floor (the planks' stone edges): a whole stretch of stone floor
               is a way the minions just haven't taken yet (Throne Room: the walk down from the left
               loop to the rift was walled off, the block went beside it and did nothing) */
            int beside = 0, ci = c % g_fn_w, cj = c / g_fn_w;
            for (int dj = -1; dj <= 1 && !beside; dj++)
                for (int di = -1; di <= 1; di++)
                {
                    int ii = ci + di, jj = cj + dj;
                    if ((!di && !dj) || ii < 0 || jj < 0 || ii >= g_fn_w || jj >= g_fn_h) continue;
                    int v = jj * g_fn_w + ii;
                    if (g_fn_ok[v] && g_fn_code[v] == 0) { beside = 1; break; }
                }
            if (!beside) continue;
            int across = 0;   /* (and no wider than a strip: stone on the far side too is a stone floor) */
            for (int d = 0; d < 4; d++)
            {
                int ii = ci + (d == 0) - (d == 1), jj = cj + (d == 2) - (d == 3);
                if (ii < 0 || jj < 0 || ii >= g_fn_w || jj >= g_fn_h) continue;
                int v = jj * g_fn_w + ii, v2 = (jj + (d == 2) - (d == 3)) * g_fn_w + ii + (d == 0) - (d == 1);
                if (g_fn_ok[v] && g_fn_code[v] != 0 && g_fn_code[v] != 8 && v2 >= 0 && v2 < g_fn_n && g_fn_ok[v2] && g_fn_code[v2] != 0 && g_fn_code[v2] != 8) across = 1;
            }
            if (across) continue;
            g_fn_ok[c] = 0; nfree -= 0; nok--; nwall++;
        }
    if (nwall) logf_("funnel: %d floor points take no barricade and no minion has walked them (%ld steps on record): walls to the plan", nwall, g_wk_total);
    /* Floor the minions have walked is floor, whatever the probe said (Throne Room: the ramp from the
       left loop down to the rift had no points, so the plan thought that way closed and its block went
       beside it, doing nothing): such a point gets the height of the floor points around it. */
    walked_load();
    int nadd = 0;
    if (g_wk_total >= 300)
        for (int c = 0; c < g_fn_n; c++)
        {
            if (g_fn_ok[c]) continue;
            float px = x0 + step * (c % g_fn_w), py = y0 + step * (c / g_fn_w);
            if (walked_at(px, py, 150.f) < 2) continue;
            float zs = 0; int nz = 0, ci = c % g_fn_w, cj = c / g_fn_w;
            for (int dj = -2; dj <= 2; dj++)
                for (int di = -2; di <= 2; di++)
                {
                    int ii = ci + di, jj = cj + dj;
                    if (ii < 0 || jj < 0 || ii >= g_fn_w || jj >= g_fn_h) continue;
                    int v = jj * g_fn_w + ii;
                    if (g_fn_ok[v] && g_fn_ok[v] != 2) { zs += g_fn_pos[v].z; nz++; }
                }
            if (!nz) continue;
            g_fn_ok[c] = 2;   /* (2: from the walk record; counted as floor below) */
            g_fn_pos[c] = (vec3){ px, py, zs / nz };
            vec3 q = g_fn_pos[c]; q.z -= 40.f;
            int code = spot_code(g_barr_tmpl, q);
            g_fn_code[c] = (signed char)(code < 0 ? 3 : code);
            nok++; nadd++;
        }
    for (int c = 0; c < g_fn_n; c++) if (g_fn_ok[c] == 2) g_fn_ok[c] = 1;
    if (nadd) logf_("funnel: %d points the probe missed but minions walk: floor", nadd);
    /* neighbouring floor points are linked (a wall between two is at least a point thick: off the floor) */
    for (int c = 0; c < g_fn_n; c++)
    {
        if (!g_fn_ok[c]) continue;
        int x = c % g_fn_w, y = c / g_fn_w;
        if (x + 1 < g_fn_w && g_fn_ok[c + 1] && fabsf(g_fn_pos[c + 1].z - g_fn_pos[c].z) < 260.f) { g_fn_edge[c] |= 1; ned++; }
        if (y + 1 < g_fn_h && g_fn_ok[c + g_fn_w] && fabsf(g_fn_pos[c + g_fn_w].z - g_fn_pos[c].z) < 260.f) { g_fn_edge[c] |= 2; ned++; }
    }
    QueryPerformanceCounter(&t1);
    logf_("funnel: floor grid %dx%d at %.0f: %d points on the floor (%d take a barricade), %d links (%.0f ms)", g_fn_w, g_fn_h, step, nok, nfree, ned, 1000.0 * (t1.QuadPart - t0.QuadPart) / f0.QuadPart);
    if (nok < 50 || nfree < 20) { logf_("funnel: the floor grid doesn't look right: not used"); return; }
    g_fn_ready = 1;
    for (int c = 0; c < g_fn_n; c++) g_fn_dr[c] = 0;
    g_fn_rift = fn_cell_near(g_rift_loc[g_kz_rift][0], g_rift_loc[g_kz_rift][1], 0);
    fn_dijkstra(g_fn_rift, g_fn_dr, g_fn_pr);
    g_fn_ng = 0;
    for (int j = 0; j < ng; j++)
    {
        int s = fn_cell_near(gx[j], gy[j], 1);
        if (s < 0) continue;
        float dx = g_fn_pos[s].x - gx[j], dy = g_fn_pos[s].y - gy[j];
        logf_("funnel: way in %d from %.0f %.0f: starts at %.0f %.0f (%.0f off), %.0f to the rift", g_fn_ng, gx[j], gy[j], g_fn_pos[s].x, g_fn_pos[s].y, sqrtf(dx * dx + dy * dy), g_fn_dr[s]);
        g_fn_start[g_fn_ng++] = s;
    }
    if (g_fn_ng < 2) { logf_("funnel: under two ways in reach the rift on the grid"); g_fn_ready = 0; return; }
    float m = fn_eval();
    logf_("funnel: as built, every way in shares the last %.0f to the rift", m);
    /* Funnel (the user's way of making fights easier): close ways in only so the doors end up in one
       corridor. A cut counts by how much more of their walk the doors share, per barricade (not by
       how much longer they walk: lengthening is the kill zone's job); full cuts wall to wall only, no
       one-barricade nudges; of the cuts nearly as good as the best, the one nearest the route the
       doors take afterwards, so a closed way is closed where it leaves the route, not deep inside it
       (minions walk in and turn back). */
    int bars = 0;
    for (int round = 0; round < FN_MAXCUT && bars < 18; round++)
    {
        m = fn_eval();
        float u0 = 0; for (int g = 0; g < g_fn_ng; g++) u0 += g_fn_dr[g_fn_start[g]] - m;
        if (u0 < 1.f) break;   /* every door already shares its whole walk */
        static int path[FN_MAX], tried[FN_MAX][2]; int np = 0;
        static unsigned char seen[FN_MAX]; memset(seen, 0, g_fn_n); memset(tried, 0, sizeof(int) * 2 * g_fn_n);
        for (int g = 0; g < g_fn_ng; g++) for (int c = g_fn_start[g]; c >= 0 && np < FN_MAX; c = g_fn_pr[c]) if (!seen[c]) { seen[c] = 1; path[np++] = c; }
        static struct { int n, h, seg[FN_SEGMAX]; float gain, dist; } cl[512]; int ncl = 0; float best = 0;
        for (int k = 0; k < np; k++)
        {
            int c = path[k];
            if (fn_near_end(c)) continue;
            for (int h = 0; h < 2; h++)
            {
                if (tried[c][h]) continue;
                int seg[FN_SEGMAX]; int n = fn_segment(c, h, seg);
                if (n <= 0) continue;
                for (int q = 0; q < n; q++) tried[seg[q]][h] = 1;
                int nb_ = fn_bars(n), bad = 0;
                for (int q = 0; q < n; q++) if (fn_near_end(seg[q])) bad = 1;
                { vec3 mid = g_fn_pos[seg[n / 2]]; if (badcut_near(mid.x, mid.y)) bad = 1; }

                if (bad || bars + nb_ > 18) continue;
                for (int q = 0; q < n; q++) g_fn_blk[seg[q]] = 1;
                float m2 = fn_eval();
                float u2 = 0, dmin = 1e30f;
                if (m2 >= 0)
                {
                    for (int g = 0; g < g_fn_ng; g++) u2 += g_fn_dr[g_fn_start[g]] - m2;
                    for (int g = 0; g < g_fn_ng; g++) for (int r = g_fn_start[g], z = 0; r >= 0 && z < FN_MAX; r = g_fn_pr[r], z++)
                        for (int q = 0; q < n; q++) { float dx = g_fn_pos[r].x - g_fn_pos[seg[q]].x, dy = g_fn_pos[r].y - g_fn_pos[seg[q]].y, d = dx * dx + dy * dy; if (d < dmin) dmin = d; }
                }
                for (int q = 0; q < n; q++) g_fn_blk[seg[q]] = 0;
                if (m2 < 0) continue;   /* a door would be shut out */
                /* more shared walk over trap floor is the point; less walk apart counts half */
                float gain = ((m2 - m) + 0.5f * (u0 - u2)) / nb_;
                if (gain < 400.f || ncl >= 512) continue;
                cl[ncl].n = n; cl[ncl].h = h; memcpy(cl[ncl].seg, seg, sizeof(int) * n); cl[ncl].gain = gain; cl[ncl].dist = dmin; ncl++;
                if (gain > best) best = gain;
            }
        }
        int bi = -1;
        /* the best per barricade; of near ties (within 5%), the one nearest the route the doors take after */
        for (int k = 0; k < ncl; k++) if (cl[k].gain >= best * 0.95f && (bi < 0 || cl[k].dist < cl[bi].dist)) bi = k;
        if (bi < 0) break;
        for (int q = 0; q < cl[bi].n; q++) g_fn_blk[cl[bi].seg[q]] = 1;
        m = fn_eval();
        g_cuts[g_ncuts].n = cl[bi].n; g_cuts[g_ncuts].horiz = 0; memcpy(g_cuts[g_ncuts].cell, cl[bi].seg, sizeof(int) * cl[bi].n);
        g_cuts[g_ncuts].horiz = cl[bi].h;
        logf_("funnel: cut %d: %d points across at %.0f %.0f .. %.0f %.0f (%d barricades): the doors now share the last %.0f", g_ncuts, cl[bi].n,
              g_fn_pos[cl[bi].seg[0]].x, g_fn_pos[cl[bi].seg[0]].y, g_fn_pos[cl[bi].seg[cl[bi].n - 1]].x, g_fn_pos[cl[bi].seg[cl[bi].n - 1]].y, fn_bars(cl[bi].n), m);
        g_ncuts++; bars += fn_bars(cl[bi].n);
    }
    m = fn_eval();
    for (int g = 0; g < g_fn_ng; g++) logf_("funnel: door %d walks %.0f to the rift, the last %.0f shared", g, g_fn_dr[g_fn_start[g]], m);
    /* The kill zone's maze where the halls are too wide for zigzag rows (Banquet Hall): walls of
       barricades from one side partway across, leaving a gap, so the shared route turns round them
       (the user's U-turns). On the first stretch of the shared route (up to 9000 of walk, not within
       1500 of the rift); each wall 3+ barricades and 500+ more walk a barricade; up to 20. */
    {
        int mb = 0;
        for (int round = 0; round < 10 && mb < 20 && g_ncuts < FN_MAXCUT; round++)
        {
            float m0 = fn_eval();
            int mc = -1; for (int c = 0; c < g_fn_n; c++) if (g_fn_common[c] && !g_fn_blk[c] && (mc < 0 || g_fn_dr[c] > g_fn_dr[mc])) mc = c;
            if (mc < 0) break;
            static int st[FN_MAX]; int ns = 0;
            for (int c = mc; c >= 0 && ns < FN_MAX && g_fn_dr[mc] - g_fn_dr[c] <= 9000.f; c = g_fn_pr[c]) if (!fn_near_end(c)) st[ns++] = c;
            float best = 0; int bn = 0, bh = 0, bseg[24];
            static unsigned char tried[FN_MAX][2]; memset(tried, 0, sizeof tried[0] * g_fn_n);
            for (int k = 0; k < ns; k++)
            {
                int c = st[k];
                for (int h = 0; h < 2; h++)
                {
                    if (tried[c][h]) continue;
                    /* the whole run of floor across the route here */
                    int run[64], n = 0, a = c, dp = h ? 0 : 2, dn = h ? 1 : 3;
                    for (int z = 0; z < 40; z++) { int v = fn_nb(a, dn); if (v < 0 || g_fn_blk[v]) break; a = v; }
                    for (int v = a; v >= 0 && n < 64 && !g_fn_blk[v]; v = fn_nb(v, dp)) run[n++] = v;
                    int pos = -1; for (int q = 0; q < n; q++) { tried[run[q]][h] = 1; if (run[q] == c) pos = q; }
                    if (pos < 0 || n < 9) continue;
                    for (int side = 0; side < 2; side++)
                        for (int len = 6; len <= n - 3 && len * g_fn_step <= 3500.f; len += 2)
                        {
                            int s0 = side ? n - len : 0;
                            if (pos < s0 || pos >= s0 + len) continue;
                            int bad = !fn_coverable(run + s0, len);
                            if (bad) continue;
                            /* no half-block strip between the barricades and a wall beside them: it takes
                               no trap and is no lane (the user: "half a block from the wall"). A strip
                               of a whole block or more is a lane; one point (250) is the half block. */
                            int nearw = 0;
                            for (int q = s0; q < s0 + len; q++)
                                for (int sd = 0; sd < 2; sd++)
                                {
                                    int v = run[q], dir = h ? (sd ? 2 : 3) : (sd ? 0 : 1), free_ = 0;
                                    for (int z = 0; z < 3; z++) { v = fn_nb(v, dir); if (v < 0) break; free_++; }
                                    if (free_ == 1) nearw++;
                                }
                            if (nearw * 10 > len * 3) continue;
                            int nb_ = fn_bars(len);
                            if (mb + nb_ > 20) break;
                            for (int q = s0; q < s0 + len; q++) g_fn_blk[run[q]] = 1;
                            float m2 = fn_eval();
                            for (int q = s0; q < s0 + len; q++) g_fn_blk[run[q]] = 0;
                            if (m2 < 0) continue;
                            float gain = (m2 - m0) / nb_;
                            if (gain > best)
                            {
                                best = gain; bn = len; bh = h;
                                for (int q = 0; q < len; q++) bseg[q] = side ? run[n - 1 - q] : run[q];   /* from the wall out */
                            }
                        }
                }
            }
            fn_eval();
            if (best < 500.f || !bn) break;
            for (int q = 0; q < bn; q++) g_fn_blk[bseg[q]] = 1;
            g_cuts[g_ncuts].n = bn; g_cuts[g_ncuts].horiz = bh; g_cuts[g_ncuts].partial = 1; memcpy(g_cuts[g_ncuts].cell, bseg, sizeof(int) * bn);
            float m2 = fn_eval();
            logf_("funnel: maze wall %d: %d barricades from %.0f %.0f to %.0f %.0f: the shared walk %.0f (+%.0f a barricade)", g_ncuts, fn_bars(bn),
                  g_fn_pos[bseg[0]].x, g_fn_pos[bseg[0]].y, g_fn_pos[bseg[bn - 1]].x, g_fn_pos[bseg[bn - 1]].y, m2, best);
            g_ncuts++; mb += fn_bars(bn);
        }
        /* the route through it, for the floor and wall traps */
        float mm = fn_eval();
        int mc = -1; for (int c = 0; c < g_fn_n; c++) if (g_fn_common[c] && !g_fn_blk[c] && (mc < 0 || g_fn_dr[c] > g_fn_dr[mc])) mc = c;
        g_fm_n = 0;
        for (int c = mc; c >= 0 && g_fm_n < 400 && g_fn_dr[mc] - g_fn_dr[c] <= 12000.f; c = g_fn_pr[c]) if (!fn_near_end(c)) g_fm_path[g_fm_n++] = c;
        logf_("funnel: the kill zone's route: %d points, the shared walk %.0f", g_fm_n, mm);
    }
    /* the plan next to the floor map, for drawing it offline (omdu_funnelplan_<map>.txt) */
    spotfile_name();
    if (g_spotfile[0])
    {
        char fn[MAX_PATH]; snprintf(fn, sizeof fn, "%s", g_spotfile);
        char *b = strstr(fn, "omdu_botspots_");
        if (b)
        {
            memcpy(b, "omdu_funnelpla", 14);   /* omdu_funnelpla + n_<map>.txt below */
            char tail[MAX_PATH]; snprintf(tail, sizeof tail, "n_%s", b + 14); snprintf(b + 14, sizeof fn - (b + 14 - fn), "%s", tail);
            FILE *f = fopen(fn, "w");
            if (f)
            {
                for (int k = 0; k < g_ncuts; k++) for (int q = 0; q < g_cuts[k].n; q++) fprintf(f, "cut %d %.0f %.0f\n", k, g_fn_pos[g_cuts[k].cell[q]].x, g_fn_pos[g_cuts[k].cell[q]].y);
                for (int g = 0; g < g_fn_ng; g++) for (int c = g_fn_start[g], n = 0; c >= 0 && n < FN_MAX; c = g_fn_pr[c], n++) fprintf(f, "path %d %.0f %.0f\n", g, g_fn_pos[c].x, g_fn_pos[c].y);
                fclose(f);
            }
        }
    }
    /* a plan only for now: checked against the map before the bots build it */
    if (g_ncuts && g_funnel_dry)
    {
        logf_("funnel: plan only (%d cuts), nothing built", g_ncuts);
        g_ncuts = 0; g_fn_ready = 0;
        for (int c = 0; c < g_fn_n; c++) g_fn_blk[c] = 0;
        return;
    }
    if (g_ncuts)
    {
        g_funnel = 1;
        g_nforks = 0;   /* forks came from the old walks: the cuts decide the way now */
        for (int g = 0; g < g_fn_ng; g++) logf_("funnel: way in %d walks %.0f to the rift now", g, g_fn_dr[g_fn_start[g]]);
        /* One decoy barricade per way in, for the sappers (they go for the nearest barricade on their
           way): on the route the minions take now, a few thousand in from the door, on trap floor,
           well away from every block so its blast hits none of them (the user's picture: one out on
           each way, near the openings). */
        for (int g = 0; g < g_fn_ng && g < 4; g++)
        {
            g_door_decoy_ok[2 * g] = g_door_decoy_ok[2 * g + 1] = 0;
            float walked = 0, next = 2500.f; int prev = -1, j = 0, longest = 1;
            for (int o = 0; o < g_fn_ng; o++) if (g_fn_dr[g_fn_start[o]] > g_fn_dr[g_fn_start[g]]) longest = 0;
            int want = longest && g_fn_ng > 1 ? 2 : 1;   /* a second one only on the longest way in */
            for (int c = g_fn_start[g], n = 0; c >= 0 && n < FN_MAX && j < want; prev = c, c = g_fn_pr[c], n++)
            {
                if (prev >= 0) walked += g_fn_step;
                if (walked < next) continue;
                if (g_fn_dr[c] < 4000.f) break;            /* not by the rift */
                if (g_fn_code[c] != 0) continue;
                int nearcut = 0;
                for (int k = 0; k < g_ncuts && !nearcut; k++)
                    for (int q = 0; q < g_cuts[k].n; q++)
                    {
                        float dx = g_fn_pos[g_cuts[k].cell[q]].x - g_fn_pos[c].x, dy = g_fn_pos[g_cuts[k].cell[q]].y - g_fn_pos[c].y;
                        if (dx * dx + dy * dy < 1800.f * 1800.f) { nearcut = 1; break; }
                    }
                for (int o = 0; o < 2 * g + j && !nearcut; o++)   /* (and apart from the other decoys) */
                    if (g_door_decoy_ok[o]) { float dx = g_door_decoy[o].x - g_fn_pos[c].x, dy = g_door_decoy[o].y - g_fn_pos[c].y; if (dx * dx + dy * dy < 3000.f * 3000.f) nearcut = 1; }
                if (nearcut) continue;
                g_door_decoy[2 * g + j] = g_fn_pos[c]; g_door_decoy_ok[2 * g + j] = 1; j++;
                logf_("funnel: way in %d: a decoy barricade for the sappers at %.0f %.0f (%.0f in from the door)", g, g_fn_pos[c].x, g_fn_pos[c].y, walked);
                next = walked + 6000.f;   /* a second one further on, on a long way in */
            }
        }
    }
    else logf_("funnel: no cut makes the ways in share more of their walk");
}
/* near where the grid says minions will walk now (a way in's shortest walk after the cuts) */
static int pred_near(vec3 c, float rad)
{
    if (!g_funnel) return 0;
    for (int g = 0; g < g_fn_ng; g++)
        for (int k = g_fn_start[g], n = 0; k >= 0 && n < FN_MAX; k = g_fn_pr[k], n++)
        { float dx = g_fn_pos[k].x - c.x, dy = g_fn_pos[k].y - c.y; if (dx * dx + dy * dy < rad * rad && fabsf(g_fn_pos[k].z - c.z) < 1000.f) return 1; }
    return 0;
}
static int spot_free(vec3 c);
/* Builds the cuts: each one's real opening from the game (free barricade middles along its line, at
   its front, middle and back), then barricades every 500 from wall to wall. One barricade a call. */
/* Builds the cuts and maze walls, one barricade a call. The game snaps a barricade (512 wide) to its
   trap grid, so each next barricade goes 512 on from where the last one really went (a fixed spacing
   from planned spots left holes and overlaps: Banquet Hall, "code 8" = the last barricade in the way),
   and a line starts flush with its wall: after the first barricade one more is tried towards the wall,
   so no half-block strip is left where no trap fits (the user). */
static vec3 g_cut_s[FN_MAXCUT]; static float g_cut_ux[FN_MAXCUT], g_cut_uy[FN_MAXCUT], g_cut_len[FN_MAXCUT], g_cut_t[FN_MAXCUT];
static int g_cut_back[FN_MAXCUT]; static float g_cut_first[FN_MAXCUT]; static ULONGLONG g_cut_wait[FN_MAXCUT];
static vec3 g_cut_pos[FN_MAXCUT][16]; static int g_cut_np[FN_MAXCUT];   /* where each barricade really went (to patch holes) */
/* When a cut or wall is due, so round 1's coin isn't all barricades (the user): the funnel's cuts
   from the round before the second door opens (round 2 if that's not known yet), the maze walls one
   more each round (the first in round 1). */
static int cut_due(int k)
{
    int w = g_bot_last_wave < 0 ? 0 : g_bot_last_wave;
    /* The funnel's blocks go down first, before any maze wall: the game refuses a barricade that
       closes the last way to the rift, and with a maze wall already standing that refused one was the
       block's last piece (a gap left in the block). Built first, a refused piece is a maze wall's, and
       a gap in a maze wall costs little. A block is a few barricades, so round 1's coin isn't all gone. */
    if (!g_cuts[k].partial) return 1;
    for (int q = 0; q < g_ncuts; q++) if (!g_cuts[q].partial && g_cut_state[q] != 2) return 0;
    /* a maze wall goes up in a build break only: mid-fight the minions and heroes standing on its line
       push a barricade sideways (the game won't place on them) and the wall gets a gap (autotest) */
    if (g_bot_on_break != 1 && g_cut_state[k] == 0) return 0;
    /* two walls in the first break, one more each break after: without the second wall the minions
       skipped the whole trap loop in wave 1 (autotest), so it can't wait for the second break */
    int j = 0; for (int q = 0; q < k; q++) if (g_cuts[q].partial) j++;
    return j <= w + 1;
}
static float g_cut_back_t(int k) { return g_cut_first[k] - 512.f; }
/* Decoys (the user): zappers go for the nearest barricade on their way, so two spare barricades a few
   trap squares in front of each finished block, on the gates' side, draw them off the block itself.
   Rebuilt like the block's own when blown up. */
static int g_cut_hit[FN_MAXCUT];   /* a barricade of the block was destroyed and patched */
static vec3 g_decoy_pos[FN_MAXCUT][2]; static int g_decoy_n[FN_MAXCUT], g_decoy_tried[FN_MAXCUT];
static void *cut_try(void *pawn, void *place, int p_item, int p_loc, int p_ret, void *item, int k, float t, float *tact, vec3 *where)
{
    static const float sl[5] = { 0.f, 128.f, -128.f, 256.f, -256.f };
    /* the first one may slide to fit the opening; the rest go right next to the last (a 256 slide
       lands on the next 512 step and leaves a half-block gap the minions walk through) */
    int nsl = g_cut_np[k] > 0 ? 3 : 5;
    for (int i = 0; i < nsl; i++)
    {
        vec3 c = g_cut_s[k]; c.x += g_cut_ux[k] * (t + sl[i]); c.y += g_cut_uy[k] * (t + sl[i]);
        uint8_t pp[96] = {0};
        *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
        void *trap = *(void **)(pp + p_ret);
        if (trap)
        {
            static int o_loc = -2; if (o_loc == -2) o_loc = find_prop(trap, L"Location");
            vec3 a = o_loc >= 0 ? *(vec3 *)((uint8_t *)trap + o_loc) : c;
            *tact = (a.x - g_cut_s[k].x) * g_cut_ux[k] + (a.y - g_cut_s[k].y) * g_cut_uy[k];
            *where = a;
            return trap;
        }
    }
    return 0;
}
/* Decoys come last (the user: block the other ways, maze the chokepoint, trap it, then more maze and
   the decoys; sappers hardly come in wave 1, so not before wave 2). */
static int g_maze_full;   /* (defined with the maze below) */
static int g_decoy_turn, g_ddecoy_tries[8]; static vec3 g_ddecoy_at[8];
static int decoy_spot_due(int g)
{
    if (!g_door_decoy_ok[g] || g_ddecoy_tries[g] > 6) return 0;
    if (g_ddecoy_tries[g] == 0) return 1;
    return spot_code(g_barr_tmpl, g_ddecoy_at[g]) == 0;   /* (it's gone: the spot is free again) */
}
static int decoy_due(void)
{
    /* off for now: the blocks have to work first (the user: "we should not be focusing on decoys if
       they can't even block off alt routes") */
    if (1) return 0;
    if (!g_funnel || g_bot_last_wave < 1 || g_bot_on_break != 1) return 0;   /* (from the break after wave 1) */
    for (int k = 0; k < g_ncuts; k++) if (!g_cuts[k].partial && g_cut_state[k] != 2) return 0;   /* (the blocks; maze walls may come with them) */
    for (int g = 0; g < 2 * g_fn_ng && g < 8; g++) if (decoy_spot_due(g)) return 1;
    return 0;
}
static void *place_cut(void *pawn, void *place, int p_item, int p_loc, int p_ret, void *item, vec3 *where)
{
    /* holes first: a barricade of a cut or wall that's gone (blown up by the minions) goes back */
    for (int k = 0; k < g_ncuts; k++)
        for (int q = 0; q < g_cut_np[k]; q++)
        {
            vec3 c = g_cut_pos[k][q]; c.z -= 40.f;
            if (spot_code(g_barr_tmpl, c) != 0) continue;   /* still standing (or nothing would go there) */
            uint8_t pp[96] = {0};
            *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
            ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
            if (*(void **)(pp + p_ret)) { *where = c; g_cut_hit[k] = 1; logf_("funnel: patched a hole in %s %d at %.0f %.0f", g_cuts[k].partial ? "wall" : "cut", k, c.x, c.y); return *(void **)(pp + p_ret); }
        }
    for (int k = 0; k < g_ncuts; k++)
        for (int q = 0; q < g_decoy_n[k]; q++)
        {
            vec3 c = g_decoy_pos[k][q]; c.z -= 40.f;
            if (spot_code(g_barr_tmpl, c) != 0) continue;
            uint8_t pp[96] = {0};
            *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
            ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
            if (*(void **)(pp + p_ret)) { *where = c; logf_("funnel: rebuilt decoy %d of cut %d at %.0f %.0f", q, k, c.x, c.y); return *(void **)(pp + p_ret); }
        }
    /* the decoys out on the ways in: last of all (decoy_due), and again when one is blown up */
    if (g_decoy_turn)
        for (int g = 0; g < 2 * g_fn_ng && g < 8; g++)
        {
            if (!decoy_spot_due(g)) continue;
            static const float sl[5][2] = { {0, 0}, {256, 0}, {-256, 0}, {0, 256}, {0, -256} };
            for (int i = 0; i < 5; i++)
            {
                vec3 c = g_door_decoy[g]; c.x += sl[i][0]; c.y += sl[i][1]; c.z -= 40.f;
                uint8_t pp[96] = {0};
                *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
                ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
                if (*(void **)(pp + p_ret))
                {
                    *where = c; g_ddecoy_at[g] = c; g_ddecoy_tries[g]++;
                    logf_("funnel: way in %d: decoy barricade %s at %.0f %.0f", g / 2, g_ddecoy_tries[g] > 1 ? "rebuilt" : "up", c.x, c.y);
                    return *(void **)(pp + p_ret);
                }
            }
            g_ddecoy_tries[g]++;
        }
    for (int k = 0; k < g_ncuts; k++)
    {
        if (g_cuts[k].partial || g_cut_state[k] != 2 || g_decoy_tried[k] >= 2 || g_cut_np[k] < 1) continue;
        /* decoys only for a block the minions have blown a hole in (sappers come that way): on the
           others they're coin wasted (the user: "doesn't need double layers, it's just a waste") */
        if (!g_cut_hit[k] || 1) continue;   /* (replaced by one decoy out on each way in, below) */
        /* which side the gates are on: the side whose floor is the longer walk to the rift */
        float L = g_cut_len[k], px = -g_cut_uy[k], py = g_cut_ux[k];
        float mx = g_cut_s[k].x + g_cut_ux[k] * 0.5f * L, my = g_cut_s[k].y + g_cut_uy[k] * 0.5f * L;
        int ca = fn_at(mx + px * 1536.f, my + py * 1536.f), cb = fn_at(mx - px * 1536.f, my - py * 1536.f);
        float da = ca >= 0 && g_fn_ok[ca] ? g_fn_dr[ca] : -1.f, db = cb >= 0 && g_fn_ok[cb] ? g_fn_dr[cb] : -1.f;
        if (da > 1e29f) da = -1.f;
        if (db > 1e29f) db = -1.f;
        if (da < 0 && db < 0) { g_decoy_tried[k] = 2; logf_("funnel: cut %d: no floor in front of it for decoys", k); continue; }
        float sgn = da >= db ? 1.f : -1.f;
        int j = g_decoy_tried[k]++;
        float along = (j == 0 ? 0.25f : 0.75f) * L;
        static const float off[3] = { 1536.f, 1280.f, 1792.f };   /* ~3 squares out, clear of the block (the user: "a few full trap squares closer to the gates") */
        static const float sl[3] = { 0.f, 256.f, -256.f };
        for (int i = 0; i < 3; i++)
            for (int m = 0; m < 3; m++)
            {
                vec3 c = g_cut_s[k];
                c.x += g_cut_ux[k] * (along + sl[m]) + sgn * px * off[i];
                c.y += g_cut_uy[k] * (along + sl[m]) + sgn * py * off[i];
                uint8_t pp[96] = {0};
                *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
                ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
                void *trap = *(void **)(pp + p_ret);
                if (trap)
                {
                    static int o_loc = -2; if (o_loc == -2) o_loc = find_prop(trap, L"Location");
                    vec3 a2 = o_loc >= 0 ? *(vec3 *)((uint8_t *)trap + o_loc) : c;
                    if (g_decoy_n[k] < 2) g_decoy_pos[k][g_decoy_n[k]++] = a2;
                    *where = a2;
                    logf_("funnel: cut %d: decoy %d at %.0f %.0f, %.0f in front (the gates' side)", k, j, a2.x, a2.y, off[i]);
                    return trap;
                }
            }
        logf_("funnel: cut %d: decoy %d didn't fit", k, j);
    }
    for (int k = 0; k < g_ncuts; k++)
    {
        if (g_cut_state[k] == 2 || !cut_due(k)) continue;
        if (g_cut_state[k] == 0)
        {
            g_cut_state[k] = 1; g_cut_t[k] = 0.f; g_cut_back[k] = 0;
            int n = g_cuts[k].n, h = g_cuts[k].horiz;
            if (g_cuts[k].partial)
            {
                /* a wall from one side: from its wall end (cell[0]) out */
                vec3 a = g_fn_pos[g_cuts[k].cell[0]], b = g_fn_pos[g_cuts[k].cell[n - 1]];
                float dx = b.x - a.x, dy = b.y - a.y, l = sqrtf(dx * dx + dy * dy);
                if (l < 1.f) { g_cut_state[k] = 2; continue; }
                g_cut_s[k] = a; g_cut_s[k].z -= 40.f; g_cut_ux[k] = dx / l; g_cut_uy[k] = dy / l; g_cut_len[k] = l;
                logf_("funnel: wall %d: %.0f long from %.0f %.0f", k, l, a.x, a.y);
            }
            else
            {
                float cx = 0, cy = 0, cz = 0;
                for (int q = 0; q < n; q++) { cx += g_fn_pos[g_cuts[k].cell[q]].x; cy += g_fn_pos[g_cuts[k].cell[q]].y; cz += g_fn_pos[g_cuts[k].cell[q]].z; }
                cx /= n; cy /= n; cz /= n;
                /* the narrowest opening along the line or 250 in front or behind it (a doorway is
                   narrow only in its frame) */
                float half = 0.5f * g_fn_step * n + 1000.f, lo = 1e9f, hi = -1e9f, dep = 0; int ok = 1, found = 0;
                for (int depth = -1; depth <= 1 && ok; depth++)
                {
                    int fr[64]; int m = 0;
                    for (float t = -half; t <= half + 1.f && m < 64; t += 250.f)
                    {
                        vec3 p = { h ? cx + t : cx + depth * 250.f, h ? cy + depth * 250.f : cy + t, cz - 40.f };
                        int f = spot_free(p); if (f < 0) { ok = 0; break; }
                        fr[m++] = f;
                    }
                    if (!ok) break;
                    int mid = m / 2;
                    if (!fr[mid]) { int b = -1; for (int d = 1; d < 6 && b < 0; d++) { if (mid - d >= 0 && fr[mid - d]) b = mid - d; else if (mid + d < m && fr[mid + d]) b = mid + d; } if (b < 0) continue; mid = b; }
                    int a = mid, z = mid;
                    while (a > 0 && fr[a - 1]) a--;
                    while (z < m - 1 && fr[z + 1]) z++;
                    if (a == 0 || z == m - 1) continue;   /* no wall seen at this depth: open floor */
                    float l2 = -half + 250.f * a, h2 = -half + 250.f * z;
                    if (!found || h2 - l2 < hi - lo) { lo = l2; hi = h2; dep = depth * 250.f; found = 1; }
                }
                if (!ok || !found || hi - lo > 3000.f) { g_cut_state[k] = 2; logf_("funnel: cut %d: no closable opening found there, left out", k); continue; }
                if (h) cy += dep; else cx += dep;
                g_cut_s[k].x = h ? cx + lo : cx; g_cut_s[k].y = h ? cy : cy + lo; g_cut_s[k].z = cz - 40.f;
                g_cut_ux[k] = h ? 1.f : 0.f; g_cut_uy[k] = h ? 0.f : 1.f; g_cut_len[k] = hi - lo;
                logf_("funnel: cut %d: opening %.0f wide, from %.0f %.0f %.0f along %.0f %.0f", k, hi - lo + 512.f, g_cut_s[k].x, g_cut_s[k].y, g_cut_s[k].z, g_cut_ux[k], g_cut_uy[k]);
            }
        }
        /* one more towards the wall after the first (flush with it), then on along the line */
        float tact;
        if (g_cut_back[k] == 1)
        {
            g_cut_back[k] = 2;
            void *bar = cut_try(pawn, place, p_item, p_loc, p_ret, item, k, g_cut_back_t(k), &tact, where);
            if (bar == (void *)-1) return 0;
            if (bar) { if (g_cut_np[k] < 16) g_cut_pos[k][g_cut_np[k]++] = *where; return bar; }
        }
        while (g_cut_t[k] <= g_cut_len[k] + 200.f)
        {
            float t = g_cut_t[k];
            void *bar = cut_try(pawn, place, p_item, p_loc, p_ret, item, k, t, &tact, where);
            if (bar == (void *)-1) return 0;   /* (sold back: the block is given up) */
            ULONGLONG nw = GetTickCount64();
            if (!bar && g_cut_np[k] > 0 && t <= g_cut_len[k] && (!g_cut_wait[k] || nw < g_cut_wait[k]))
            {
                /* inside the line and refused for something in the way (a hero, a minion): try again
                   on later passes before calling it a gap */
                vec3 c = g_cut_s[k]; c.x += g_cut_ux[k] * t; c.y += g_cut_uy[k] * t;
                if (spot_code(g_barr_tmpl, c) == 8) { if (!g_cut_wait[k]) g_cut_wait[k] = nw + 20000; return 0; }
            }
            if (bar)
            {
                g_cut_wait[k] = 0;
                if (g_cut_np[k] < 16) g_cut_pos[k][g_cut_np[k]++] = *where;
                if (!g_cut_back[k])
                {
                    g_cut_back[k] = 1; g_cut_first[k] = tact;
                    /* The trap grid here may run at 45 degrees (Throne Room's left corridor head: the
                       user's two barricades sit on a diagonal). The first barricade's turn shows it;
                       the rest of the block then goes along the barricade's own line, through it. */
                    static int o_rot = -2; if (o_rot == -2) o_rot = find_prop(bar, L"Rotation");
                    if (o_rot >= 0)
                    {
                        int yaw = ((int32_t *)((uint8_t *)bar + o_rot))[1] & 0xffff;
                        int r = yaw % 16384;
                        if (r > 4096 && r < 12288)   /* (about 45 degrees off the axes) */
                        {
                            /* the barricade faces across the way it closes: its line runs at right
                               angles to its facing (the user's pair at the corridor head: turned 225,
                               the two along -0.71 0.71) */
                            float ang = (float)yaw * 6.2831853f / 65536.f;
                            float nx = -sinf(ang), ny = cosf(ang);
                            if (nx * g_cut_ux[k] + ny * g_cut_uy[k] < 0) { nx = -nx; ny = -ny; }
                            float rest = g_cut_len[k] - tact;
                            g_cut_s[k] = *where; g_cut_s[k].z -= 40.f;
                            g_cut_ux[k] = nx; g_cut_uy[k] = ny;
                            g_cut_first[k] = 0.f; tact = 0.f;
                            g_cut_len[k] = rest > 512.f ? rest : 512.f;
                            logf_("funnel: cut %d: the trap grid runs diagonally here (barricade turned %d); the block follows it from %.0f %.0f along %.2f %.2f",
                                  k, yaw * 360 / 65536, where->x, where->y, nx, ny);
                        }
                    }
                }
                g_cut_t[k] = tact + 512.f;
                return bar;
            }
            {
                vec3 c = g_cut_s[k]; c.x += g_cut_ux[k] * t; c.y += g_cut_uy[k] * t;
                int code = spot_code(g_barr_tmpl, c);
                /* something standing there (a minion, a hero, a dropped object): the spot is kept and
                   filled as soon as it's free, like a blown-up barricade (closing the way is what
                   matters most) */
                if (code == 8 && t <= g_cut_len[k] && g_cut_np[k] < 16) { g_cut_pos[k][g_cut_np[k]++] = (vec3){ c.x, c.y, c.z + 40.f }; }
                logf_("funnel: %s %d: no barricade fits %.0f along (at %.0f %.0f %.0f, the game says %d): %s",
                      g_cuts[k].partial ? "wall" : "cut", k, t, c.x, c.y, c.z, code,
                      code >= 3 && code <= 6 ? (t <= g_cut_len[k] && walked_at(c.x, c.y, 200.f) > 0 ? "no-build floor minions walk: a gap is left" : "the wall's there (no gap)")
                      : code == 7 ? "it would close the last way to the rift: a gap is left" : code == 8 ? "something's in the way: filled as soon as it's free" : "a gap is left");
            }
            g_cut_t[k] = t + 512.f;
        }
        g_cut_state[k] = 2;
        for (int g = 0; g < g_fn_ng; g++)
        {
            int okp = nav_path(g_fn_pos[g_fn_start[g]], g_fn_pos[g_fn_rift], 1e7f);
            if (!okp) logf_("funnel: %s %d done: way in %d CAN'T REACH THE RIFT", g_cuts[k].partial ? "wall" : "cut", k, g);
        }
    }
    return 0;
}
/* From the break after wave 1, more maze walls wait until the round's traps are in (the user: block
   the other ways, maze the chokepoint, trap it, then build the maze up); set while choosing. */
static int g_walls_later;
static int cuts_pending(void)
{
    for (int k = 0; k < g_ncuts; k++)
    {
        if (g_cut_state[k] != 2 && cut_due(k) && (!g_cuts[k].partial || !g_walls_later)) return 1;
        for (int q = 0; q < g_cut_np[k]; q++) { vec3 c = g_cut_pos[k][q]; c.z -= 40.f; if (spot_code(g_barr_tmpl, c) == 0) return 1; }
    }
    return 0;
}

/* Several ways in (Banquet Hall: two lanes from two sets of warcamps that meet only in the rift's
   room): the walked spots as a graph (neighbours within 700 on about the same floor) and the shortest
   walk to the rift from each set of warcamps. A spot on every set's shortest walk (within 1500) is
   passed by all the minions: the kill zone goes there, or one lane goes undefended. */
static float g_kz_min_along = -1e9f;   /* maze rows before this are on one lane only: left out */
static float g_wd[1200], g_wdr[1200];
static void walk_dist(int s, float *D)
{
    static unsigned char done[1200];
    for (int k = 0; k < g_nspots; k++) { D[k] = 1e30f; done[k] = 0; }
    D[s] = 0;
    for (;;)
    {
        int u = -1; float bu = 1e29f;
        for (int k = 0; k < g_nspots; k++) if (!done[k] && D[k] < bu) { bu = D[k]; u = k; }
        if (u < 0) break;
        done[u] = 1;
        for (int v = 0; v < g_nspots; v++)
        {
            if (done[v]) continue;
            float dx = g_spots[v].x - g_spots[u].x, dy = g_spots[v].y - g_spots[u].y, d2 = dx * dx + dy * dy;
            if (d2 > 700.f * 700.f || fabsf(g_spots[v].z - g_spots[u].z) > 250.f) continue;
            float nd = bu + sqrtf(d2);
            if (nd < D[v]) D[v] = nd;
        }
    }
}
static int nearest_spot(float x, float y, float maxd)
{
    int b = -1; float bd = maxd * maxd;
    for (int k = 0; k < g_nspots; k++) { float dx = g_spots[k].x - x, dy = g_spots[k].y - y, d = dx * dx + dy * dy; if (d < bd) { bd = d; b = k; } }
    return b;
}
/* 1 in common[] for spots every set of warcamps' minions pass; g_wdr = walk to the rift. Returns
   the number of sets of warcamps that walk to the rift (under 2: nothing marked) */
static int lane_merge(unsigned char *common)
{
    if (g_nspots < 200 || g_kz_rift < 0) return 0;
    float gx[4], gy[4]; int ng = 0;
    for (int i = 0; i < g_nrifts; i++)
    {
        if (!g_rift_wc[i]) continue;
        int j = 0;
        for (; j < ng; j++) { float dx = g_rift_loc[i][0] - gx[j], dy = g_rift_loc[i][1] - gy[j]; if (dx * dx + dy * dy < 3000.f * 3000.f) break; }
        if (j == ng && ng < 4) { gx[ng] = g_rift_loc[i][0]; gy[ng] = g_rift_loc[i][1]; ng++; }
    }
    if (ng < 2) return ng;
    int rs = nearest_spot(g_rift_loc[g_kz_rift][0], g_rift_loc[g_kz_rift][1], 2500.f);
    if (rs < 0) return 0;
    walk_dist(rs, g_wdr);
    for (int k = 0; k < g_nspots; k++) common[k] = g_wdr[k] < 1e29f;
    int used = 0;
    for (int j = 0; j < ng; j++)
    {
        int s0 = nearest_spot(gx[j], gy[j], 2500.f);
        if (s0 < 0 || g_wdr[s0] > 1e29f) continue;   /* no walk seen from there yet */
        walk_dist(s0, g_wd);
        for (int k = 0; k < g_nspots; k++) if (g_wd[k] + g_wdr[k] > g_wdr[s0] + 1500.f) common[k] = 0;
        used++;
    }
    logf_("route: %d sets of warcamps, %d walking to the rift seen", ng, used);
    return used;
}

/* The kill zone: a point 35-65% of the way from where the minions come in to the rift (on the lane
   or where minions walked), the one with the most trap grids around (walls and ceilings double: a
   corridor), away from any fork. Its axis is the way the minions walk there: the main direction of
   the walked spots around it, else the entry-to-rift line. */
static void pick_kill_zone(void)
{
    if (g_has_kz || g_nspots <= 0) return;
    /* several ways in: the kill zone goes where the funnel sends them, so the funnel first (it needs
       the barricade's template, which comes with a bot's first trap) */
    if (!g_fn_planned && g_nrifts > 0 && fn_doors() >= 2) return;
    load_grids();
    if (g_ngrids[0] + g_ngrids[1] + g_ngrids[2] <= 0) return;
    load_lanes();
    find_forks();
    if (g_nlanes <= 0 || g_kz_rift < 0) return;
    /* candidates: where minions walked (on the floor they walk on); the lane's own points (which can
       sit up on ledges and ramps) only if too few were walked in the forward stretch */
    static vec3 cand[1600]; int nc = 0, nfwd = 0;
    for (int k = 0; k < g_nspots && nc < 1600; k++) { cand[nc++] = g_spots[k]; float pr = entry_progress(g_spots[k]); if (pr >= 0.2f && pr <= 0.65f) nfwd++; }
    if (nfwd < 20) for (int l = 0; l < g_nlanes; l++) for (float t = 0; t <= 1.f && nc < 1600; t += 0.005f) { float dx, dy; cand[nc++] = route_point(l, t, &dx, &dy); }
    /* our team's guardian zones in front of the rift */
    static vec3 zones[32]; int nzones = 0;
    {
        float rift_p = entry_progress(*(vec3 *)g_rift_loc[g_kz_rift]);
        int off_loc = -1, off_team = -1;
        for (int z = 0; z < 48 && nzones < 32; z++)
        {
            wchar_t nm[32]; swprintf(nm, 32, L"RGuardianZone_%d", z);
            void *zone = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
            if (!zone) continue;
            if (off_loc < 0) { off_loc = find_prop(zone, L"Location"); off_team = find_prop(zone, L"GuardianTeam"); }
            if (off_loc < 0) break;
            if (g_kz_team >= 0 && off_team >= 0 && *(int32_t *)((uint8_t *)zone + off_team) != g_kz_team) continue;
            vec3 zp = *(vec3 *)((uint8_t *)zone + off_loc);
            if (entry_progress(zp) > rift_p - 0.02f) continue;
            zones[nzones++] = zp;
        }
    }
    /* more than one way in: only where all of them have joined, and as far from the rift there as
       leaves room for a maze (1500+ of walk to the rift) */
    static unsigned char common[1200]; int merged = 0, ncom = 0; float mrg = 0, gridc = 0;
    static int cand_cell[1600];
    funnel_plan();
    if (g_fn_ready && g_fn_ng >= 2)
    {
        /* the game's floor grid (after any cuts): where every way in's walk is shared */
        nc = 0;
        for (int c = 0; c < g_fn_n; c++)
            if (g_fn_common[c] && !g_fn_blk[c]) { ncom++; if (g_fn_dr[c] > mrg) mrg = g_fn_dr[c]; if (g_fn_dr[c] >= 1500.f && g_fn_code[c] == 0 && nc < 1600) {   /* (on trap floor: not stairs) */ cand_cell[nc] = c; cand[nc++] = g_fn_pos[c]; } }
        if (nc) { merged = 2; gridc = 1; logf_("route: on the floor grid the ways in share the last %.0f (%d cells)", mrg, ncom); }
        else { for (int k = 0; k < g_nspots && nc < 1600; k++) cand[nc++] = g_spots[k]; logf_("route: on the floor grid the ways in only meet at the rift: one is defended"); }
    }
    /* (the meeting point from walked spots alone put the maze in the room before the rift on Banquet
       Hall, with a gap straight to it: off until the floor grid works, so multi-way maps defend the
       way in the old pick finds) */
    else if (0 && lane_merge(common) >= 2)
    {
        nc = 0;
        for (int k = 0; k < g_nspots; k++) if (common[k]) { ncom++; if (g_wdr[k] > mrg) mrg = g_wdr[k]; if (g_wdr[k] >= 1500.f && nc < 1600) cand[nc++] = g_spots[k]; }
        if (nc) { merged = 1; logf_("route: the ways in meet %.0f of walk before the rift (%d spots all pass)", mrg, ncom); }
        else { nc = 0; for (int k = 0; k < g_nspots && nc < 1600; k++) cand[nc++] = g_spots[k]; logf_("route: the ways in only meet at the rift: one is defended"); }
    }
    float best = -1e9f, bp = 0; vec3 at = cand[0]; int found = 0, atc = -1;
    for (int k = 0; k < nc; k++)
    {
        float pr = entry_progress(cand[k]);
        if (!merged && (pr < 0.35f || pr > 0.65f)) continue;
        if (merged == 2) goto scored;   /* a floor grid cell: the game's own floor, nothing to check */
        /* only floor the minions really walk on: 4+ walked spots close by at the same height (a few
           sampled high up are fliers or jumps, and a lane point can sit on a ledge) */
        int dense = 0;
        for (int q = 0; q < g_nspots && dense < 4; q++)
        {
            float qx = g_spots[q].x - cand[k].x, qy = g_spots[q].y - cand[k].y;
            if (qx * qx + qy * qy < 450.f * 450.f && fabsf(g_spots[q].z - cand[k].z) < 150.f) dense++;
        }
        if (dense < 4) continue;
        /* and on the main floor there, not a smaller layer above it (a ledge or balcony a few walk
           over, fliers): within 200 of the middle height of everything walked around it */
        {
            float zs[256]; int nz = 0;
            for (int q = 0; q < g_nspots && nz < 256; q++)
            {
                float qx = g_spots[q].x - cand[k].x, qy = g_spots[q].y - cand[k].y;
                if (qx * qx + qy * qy < 900.f * 900.f) zs[nz++] = g_spots[q].z;
            }
            if (nz >= 5) { qsort(zs, nz, sizeof zs[0], cmp_float); if (fabsf(cand[k].z - zs[nz / 2]) > 200.f) continue; }
        }
        scored:;
        float score = 0;
        for (int s = 0; s < 3; s++)
            for (int g = 0; g < g_ngrids[s]; g++)
            {
                float ex = g_grids[s][g].loc.x - cand[k].x, ey = g_grids[s][g].loc.y - cand[k].y, ez = g_grids[s][g].loc.z - cand[k].z;
                if (ex * ex + ey * ey < 900.f * 900.f && fabsf(ez) < 800.f) score += s ? 2.f : 1.f;
            }
        if (merged == 2) score += fminf(g_fn_dr[cand_cell[k]], 4000.f) / 800.f + 2.5f * fn_corridor(cand_cell[k]);
        else if (merged) { int q = nearest_spot(cand[k].x, cand[k].y, 10.f); if (q >= 0) score += fminf(g_wdr[q], 4000.f) / 400.f; }   /* earlier: room for the maze (up to 4000 of walk) */
        else score -= fabsf(pr - 0.5f) * 6.f;
        /* next to one of our guardian zones in front of the rift: the guardian becomes part of the maze */
        if (0 && nzones) { float zb = 0;   /* (pulling it to a guardian zone put it up on the entry ledge on The Baths: off for now) */ for (int z = 0; z < nzones; z++) { float zx = zones[z].x - cand[k].x, zy = zones[z].y - cand[k].y, zd = zx * zx + zy * zy;
                        if (zd < 1500.f * 1500.f && fabsf(zones[z].z - cand[k].z) < 600.f) { float b = 6.f * (1.f - sqrtf(zd) / 1500.f); if (b > zb) zb = b; } } score += zb; }
        if (score > best) { best = score; at = cand[k]; bp = pr; found = 1; atc = merged == 2 ? cand_cell[k] : -1; }
    }
    if (!found) return;
    /* the walking axis */
    vec3 e = g_lanes[0].p[0]; float *r = g_rift_loc[g_kz_rift];
    float ax = r[0] - e.x, ay = r[1] - e.y, al = sqrtf(ax * ax + ay * ay); ax /= al; ay /= al;
    float sxx = 0, sxy = 0, syy = 0; int nw = 0;
    for (int k = 0; k < g_nspots; k++)
    {
        float dx = g_spots[k].x - at.x, dy = g_spots[k].y - at.y;
        if (dx * dx + dy * dy > 1500.f * 1500.f || fabsf(g_spots[k].z - at.z) > 400.f) continue;
        sxx += dx * dx; sxy += dx * dy; syy += dy * dy; nw++;
    }
    int merged_axis = 0;
    if (merged == 2 && atc >= 0)
    {
        /* the grid's walk on towards the rift, 3-4 cells on */
        int c = atc; for (int k = 0; k < 4 && g_fn_pr[c] >= 0; k++) c = g_fn_pr[c];
        float dx = g_fn_pos[c].x - at.x, dy = g_fn_pos[c].y - at.y, l = sqrtf(dx * dx + dy * dy);
        if (l > 1.f) { ax = dx / l; ay = dy / l; merged_axis = 1; }
    }
    else if (merged)
    {
        /* where all the ways in have joined, the walked spots around come from every way: the axis is
           the shared walk on towards the rift instead (the shared spots 500-2000 further on) */
        int q0 = nearest_spot(at.x, at.y, 10.f); float sx = 0, sy = 0; int ns = 0;
        if (q0 >= 0)
            for (int k = 0; k < g_nspots; k++)
                if (common[k] && g_wdr[k] < g_wdr[q0] - 500.f && g_wdr[k] > g_wdr[q0] - 2000.f)
                { float dx = g_spots[k].x - at.x, dy = g_spots[k].y - at.y, l = sqrtf(dx * dx + dy * dy); if (l > 1.f) { sx += dx / l; sy += dy / l; ns++; } }
        float l = sqrtf(sx * sx + sy * sy);
        if (ns >= 3 && l > 0.5f) { ax = sx / l; ay = sy / l; merged_axis = 1; }
    }
    if (nw >= 8 && !merged_axis)
    {
        float ang = 0.5f * atan2f(2.f * sxy, sxx - syy), px = cosf(ang), py = sinf(ang);
        if (px * ax + py * ay < 0) { px = -px; py = -py; }   /* pointing towards the rift */
        ax = px; ay = py;
    }
    g_kz_dx = ax; g_kz_dy = ay;
    if (merged == 2 && atc >= 0)
    {
        float mn = 0;
        for (int c = 0; c < g_fn_n; c++)
            if (g_fn_common[c] && !g_fn_blk[c] && g_fn_dr[c] >= g_fn_dr[atc])
            { float a = (g_fn_pos[c].x - at.x) * ax + (g_fn_pos[c].y - at.y) * ay; if (a < mn) mn = a; }
        g_kz_min_along = mn - 250.f;
        logf_("grids: the ways in meet %.0f before the kill zone (maze rows from there on)", -mn);
    }
    else if (merged)
    {
        /* the maze starts where the ways in have joined: rows before that block one way only */
        int q0 = nearest_spot(at.x, at.y, 10.f); float mn = 0;
        for (int k = 0; k < g_nspots; k++)
            if (common[k] && q0 >= 0 && g_wdr[k] >= g_wdr[q0])
            { float a = (g_spots[k].x - at.x) * ax + (g_spots[k].y - at.y) * ay; if (a < mn) mn = a; }
        g_kz_min_along = mn - 250.f;
        logf_("grids: the ways in meet %.0f before the kill zone (maze rows from there on)", -mn);
    }
    g_kz = at; g_has_kz = 1;
    logf_("grids: kill zone at %.0f %.0f %.0f, %.0f%% of the way in, minions walking %.2f %.2f (%s; score %.1f; %d guardian zones in front)", at.x, at.y, at.z, bp * 100.f, ax, ay, merged_axis ? (gridc ? "the floor grid's walk on" : "the shared walk on") : nw >= 8 ? "from where they walked" : "entry to rift", best, nzones);
}

/* A channel, the way a player builds it: the kill zone's floor is closed with barricades across its
   whole width except one lane, a floor trap wide, along the wall with the most trap grids; the
   minions all walk that lane, over the floor traps put in it, past the wall traps beside it and
   under the ceiling traps over it. Barricades are 500 wide (as floor traps); the lane is never
   built on, so the way stays open (a closed way makes the minions break barricades instead). */
#define CH_ROWS 8
#define CH_STEPS 16
static unsigned char g_maze_tried[CH_ROWS][CH_STEPS];
static int g_maze_placed, g_maze_full, g_ch_ready;
static int maze_expand(void);
static float g_ch_lane, g_ch_far;   /* side offsets: the lane's middle, the far wall */
static float g_ch_wl, g_ch_wr; static int g_ch_ok;   /* the walls' side offsets; both known */
static void channel_setup(void)
{
    if (g_ch_ready) return;
    g_ch_ready = 1;
    float px = -g_kz_dy, py = g_kz_dx;   /* + side: left of the walking direction */
    float wl = 1e9f, wr = -1e9f; int nl = 0, nr = 0;
    for (int g = 0; g < g_ngrids[1]; g++)
    {
        float dx = g_grids[1][g].loc.x - g_kz.x, dy = g_grids[1][g].loc.y - g_kz.y;
        float along = dx * g_kz_dx + dy * g_kz_dy, side = dx * px + dy * py;
        if (fabsf(along) > 1200.f || fabsf(side) > 2500.f || fabsf(g_grids[1][g].loc.z - g_kz.z) > 900.f) continue;
        if (side > 0) { if (side < wl) wl = side; nl++; } else { if (side > wr) wr = side; nr++; }
    }
    g_ch_wl = wl; g_ch_wr = wr; g_ch_ok = nl > 0 && nr > 0 && wl - wr > 1100.f && wl - wr < 4000.f;
    if (g_fm_n > 0) g_ch_ok = 0;   /* the funnel's walls are the maze: its route takes the traps */
    if (!nl) wl = 1000.f;
    if (!nr) wr = -1000.f;
    int s = nl >= nr ? 1 : -1;   /* the lane along the wall with more wall grids */
    float wall = s > 0 ? wl : wr, other = s > 0 ? wr : wl;
    g_ch_lane = wall - s * 250.f; g_ch_far = other;
    logf_("bots: channel: walls %.0f and %.0f to the sides, the lane at %.0f (%d / %d wall grids)", wl, wr, g_ch_lane, nl, nr);
}
/* A zigzag through the kill zone, the way a player builds it (the user's sketch): rows of barricades
   across the corridor 1000 apart, each from one wall towards the other but stopping a barricade's
   width (500) short of it, the next row from the other wall. The minions snake from gap to gap over
   the floor traps between the rows. Only built where both walls are known (a wrong wall could
   close the way, and then they break barricades instead). */
/* Rows every 1000 along the kill zone, from 3000 before its middle to 2000 after: rows 2-4 are the
   maze proper (the narrow part); the others (and a row 2-4 out in a wider room) are its expansion,
   built one at a time once the maze's trap spots are full (the user's build: a bigger maze before
   spreading traps around). g_row_ok: the row can be built; g_row_on: it is part of the maze now. */
#define ZZ_ROWS 8
/* each row's place along the kill zone: every 1000 from 3000 before its middle, unless the floor
   there doesn't make a row (a door frame, the start of a room): then up to 500 further out */
static float g_row_along[ZZ_ROWS] = { -3000.f, -2000.f, -1000.f, 0.f, 1000.f, 2000.f, 3000.f, 4000.f };
#define ZZ_ALONG(r) (g_row_along[r])
#define ZZ_CORRIDOR2(r, r2) (0.5f * (g_row_along[r] + g_row_along[r2]))   /* between row r and the next one in the maze */
static unsigned char g_row_ok[ZZ_ROWS] = { 0, 0, 1, 1, 1, 0, 0, 0 }, g_row_on[ZZ_ROWS] = { 0, 0, 1, 1, 1, 0, 0, 0 }, g_row_exp[ZZ_ROWS], g_row_flip[ZZ_ROWS];
static int g_row_nl[ZZ_ROWS], g_row_nr[ZZ_ROWS];   /* walked spots at each row's ends */
/* the next row after r that is in the maze (rows out in a room in between are stepped over), or -1 */
static int next_on(int r) { for (int k = r + 1; k < ZZ_ROWS; k++) if (g_row_on[k]) return k; return -1; }
static float g_row_l[ZZ_ROWS], g_row_r[ZZ_ROWS];
/* Opens the next expansion row, next to the maze, the entrance side first. 1 if one opened. */
static int g_maze_full;
static int row_gap_left(int r);
static vec3 entry_point(float t, float *dx, float *dy);
/* how far towards the rift the maze may grow: not up to the rift, nor into a fork the bots close
   (a row there could shut the last way) */
static float maze_stop(void)
{
    float stop = 1e9f;
    if (g_kz_rift >= 0)
    {
        float *rl = g_rift_loc[g_kz_rift];
        stop = (rl[0] - g_kz.x) * g_kz_dx + (rl[1] - g_kz.y) * g_kz_dy - 1500.f;
    }
    for (int f = 0; f < g_nforks; f++)
    {
        float dx, dy; vec3 c = entry_point(g_forks[f].t0, &dx, &dy);
        float a = (c.x - g_kz.x) * g_kz_dx + (c.y - g_kz.y) * g_kz_dy - 800.f;
        if (a > 0.f && a < stop) stop = a;
    }
    return stop;
}
/* the stretch along the kill zone the maze has or may still get (rows in it, or that can join it):
   kept free of floor traps outside the maze, which would block its later rows */
static int maze_span(float *amin, float *amax)
{
    float stop = maze_stop(); *amin = 1e9f; *amax = -1e9f;
    for (int r = 0; r < ZZ_ROWS; r++)
        if (g_row_on[r] || (g_row_ok[r] && g_row_exp[r] && ZZ_ALONG(r) <= stop))
        { if (ZZ_ALONG(r) < *amin) *amin = ZZ_ALONG(r); if (ZZ_ALONG(r) > *amax) *amax = ZZ_ALONG(r); }
    return *amin < 1e8f;
}
static int maze_expand(void)
{
    /* the entrance side first, then on towards the rift (the user: room to maze backwards too) */
    static const int order[] = { 1, 4, 0, 5, 6, 7 };
    float stop = maze_stop();
    for (int k = 0; k < (int)(sizeof order / sizeof order[0]); k++)
    {
        int r = order[k];
        if (!g_row_ok[r] || !g_row_exp[r] || g_row_on[r]) continue;
        if (ZZ_ALONG(r) > stop) continue;
        /* next to the maze: the nearest row that can be built on either side is in it. A row out in a
           room (can't be built) is stepped over, so the maze goes on past it */
        int nb = -1;
        for (int d = -1; d <= 1 && nb < 0; d += 2)
            for (int q = r + d; q >= 0 && q < ZZ_ROWS; q += d)
            {
                if (!g_row_ok[q]) continue;
                if (g_row_on[q] && fabsf(ZZ_ALONG(q) - ZZ_ALONG(r)) <= 2600.f) nb = q;
                break;
            }
        if (nb < 0) continue;
        /* rows alternate their gap: over a stepped-over row both may be odd or even. Flip this one's
           gap when minions walk both its ends (a gap where none walk would close the way) */
        if (row_gap_left(r) == row_gap_left(nb) && g_row_nl[r] && g_row_nr[r]) g_row_flip[r] ^= 1;
        g_row_on[r] = 1; g_maze_full = 0;
        logf_("bots: the maze's spots are full: adding row %d (%.0f to %.0f across, next to row %d)", r, g_row_r[r], g_row_l[r], nb);
        return 1;
    }
    return 0;
}
/* whether row r's gap is at its + (left) wall: rows alternate, unless flipped to where minions walk */
static int row_gap_left(int r) { return ((r & 1) != 0) ^ g_row_flip[r]; }
/* between the maze's first and last row (its corridors) */
static int in_maze_corridors(vec3 c)
{
    if (!g_ch_ok) return 0;
    int first = -1, last = -1;
    for (int r = 0; r < ZZ_ROWS; r++) if (g_row_on[r]) { if (first < 0) first = r; last = r; }
    if (first < 0 || first == last) return 0;
    float along = (c.x - g_kz.x) * g_kz_dx + (c.y - g_kz.y) * g_kz_dy;
    return along > ZZ_ALONG(first) + 100.f && along < ZZ_ALONG(last) - 100.f;
}
/* walked spots below or beside a wall or ceiling spot (any height within 1000) */
static int walked_near_xy(vec3 c, float rad)
{
    int n = 0;
    for (int k = 0; k < g_nspots; k++) { float dx = g_spots[k].x - c.x, dy = g_spots[k].y - c.y; if (dx * dx + dy * dy < rad * rad && fabsf(g_spots[k].z - c.z) < 1000.f) n++; }
    return n;
}
/* walked spots near a point (where minions have actually gone) */
static int walked_near(vec3 c, float rad)
{
    int n = 0;
    for (int k = 0; k < g_nspots; k++) { float dx = g_spots[k].x - c.x, dy = g_spots[k].y - c.y; if (dx * dx + dy * dy < rad * rad && fabsf(g_spots[k].z - c.z) < 300.f) n++; }
    return n;
}
/* One row's own walls: the wall grids level with it (within 400 along). A row out in a room
   beyond the narrow part has its walls far apart (or none found): a row there only partly closes
   the room, with ways round both ends, so it is left out. */
static void *g_last_tmpl;   /* the trap template of the kind being placed (GetTrapTemplate) */
/* Whether the game would take this trap here, without placing it: RTrapGridManager.GetTrapPlacement
   (placing False) answers TPP_None (0) for a free spot, else the problem (a wall, no floor, ...). */
/* The game's answer for a trap of this template here: TrapPlacementProblem (0 none, 1 cost, 2 trap
   limit, 3 not allowed, 4 invalid wall, 5 invalid floor, 6 invalid ceiling, 7 blocks the path,
   8 object, 9/10 warcamp); -1 without the check. */
static int spot_code(void *tmpl, vec3 c)
{
    static void *mgr, *fn; static int o_t = -2, o_pl, o_pos, o_team, o_ret;
    if (o_t == -2)
    {
        mgr = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RTrapGridManager_0", 0);
        fn = mgr ? find_func(mgr, L"GetTrapPlacement") : 0;
        o_t = fn ? fn_parm_off(fn, L"trapTemplateInfo") : -1;
        o_pl = fn ? fn_parm_off(fn, L"placing") : -1; o_pos = fn ? fn_parm_off(fn, L"trapPos") : -1;
        o_team = fn ? fn_parm_off(fn, L"trapGridTeam") : -1; o_ret = fn ? fn_parm_off(fn, L"ReturnValue") : -1;
        logf_("bots: placement check %s (template@%d placing@%d pos@%d team@%d ret@%d)", o_t >= 0 && o_pos >= 0 && o_ret >= 0 ? "found" : "not found", o_t, o_pl, o_pos, o_team, o_ret);
    }
    if (o_t < 0 || o_pos < 0 || o_ret < 0 || !tmpl) return -1;
    uint8_t q[256] = {0};
    *(void **)(q + o_t) = tmpl; *(vec3 *)(q + o_pos) = c;
    if (o_team >= 0) *(int32_t *)(q + o_team) = g_kz_team;
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mgr, fn, q, 0);
    return q[o_ret];
}
/* The same, and where the game would really put it: GetTrapPlacement's trapPos is an out parameter
   (flags Parm|OutParm), set to the spot snapped to the trap grid. A barricade asked for on a line can
   land up to ~400 to the side (Throne Room's loop exit: into the next passage). */
__attribute__((unused)) static int spot_snap(void *tmpl, vec3 c, vec3 *out)
{
    static void *mgr, *fn; static int o_t = -2, o_pos, o_team, o_ret;
    if (o_t == -2)
    {
        mgr = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, L"RTrapGridManager_0", 0);
        fn = mgr ? find_func(mgr, L"GetTrapPlacement") : 0;
        o_t = fn ? fn_parm_off(fn, L"trapTemplateInfo") : -1;
        o_pos = fn ? fn_parm_off(fn, L"trapPos") : -1;
        o_team = fn ? fn_parm_off(fn, L"trapGridTeam") : -1; o_ret = fn ? fn_parm_off(fn, L"ReturnValue") : -1;
    }
    *out = c;
    if (o_t < 0 || o_pos < 0 || o_ret < 0 || !tmpl) return -1;
    uint8_t q[256] = {0};
    *(void **)(q + o_t) = tmpl; *(vec3 *)(q + o_pos) = c;
    if (o_team >= 0) *(int32_t *)(q + o_team) = g_kz_team;
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(mgr, fn, q, 0);
    *out = *(vec3 *)(q + o_pos);
    return q[o_ret];
}
static int spot_free(vec3 c)
{
    int r = spot_code(g_last_tmpl, c);
    return r < 0 ? -1 : r == 0;
}
/* The floor map for working out the ways in offline (omdu_floormap_<map>.txt next to the walked
   spots): every 250 over the walked area, the game's answer for a barricade there and whether it is on
   its walkable floor. Written once per map and server run, at the first trap a bot places. */
/* What has been built on this map (omdu_build_<map>_<port>.txt): every placed trap of the common
   kinds with its spot and team, rewritten as the match goes on. A player's own funnel and maze show
   the bots how it's done (the user: "I blocked off an area to funnel them"). */
/* Which way in sends minions from which wave (omdu_lanes_<map>.txt, the earliest wave kept): the
   doors open one after another (Banquet Hall's second door later), and the bots build for the open
   ones first (the user: "prioritize what gates go down first and from where the enemy spawns"). */
static void lane_seen(int l, void *lane, int wave)
{
    static int first[16] = { -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1 }, loaded;
    spotfile_name();
    if (!g_spotfile[0] || l < 0 || l >= 16) return;
    char fn[MAX_PATH]; snprintf(fn, sizeof fn, "%s", g_spotfile);
    char *b = strstr(fn, "omdu_botspots_"); if (!b) return;
    char map[96]; snprintf(map, sizeof map, "%s", b + 14);
    snprintf(b, sizeof fn - (b - fn), "omdu_lanes_%s", map);
    float lx[16] = {0}, ly[16] = {0};
    if (!loaded)
    {
        loaded = 1;
        FILE *f = fopen(fn, "r");
        if (f) { int ll, w; float x, y; while (fscanf(f, "lane %d wave %d from %f %f\n", &ll, &w, &x, &y) == 4) if (ll >= 0 && ll < 16 && (first[ll] < 0 || w < first[ll])) first[ll] = w; fclose(f); }
    }
    if (first[l] >= 0 && first[l] <= wave) return;
    first[l] = wave;
    /* where the lane comes in: its path end away from our rift */
    for (int k = 0; k < 16; k++)
    {
        wchar_t ln[24]; swprintf(ln, 24, L"RLane_%d", k);
        void *ln_o = k == l ? lane : ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, ln, 0);
        int on = ln_o ? find_prop(ln_o, L"PathNodes") : -1;
        if (on < 0) continue;
        TArray *a = (TArray *)((uint8_t *)ln_o + on);
        if (a->num < 1 || !a->data) continue;
        void *n0 = ((void **)a->data)[0], *n1 = ((void **)a->data)[a->num - 1];
        int ol = n0 ? find_prop(n0, L"Location") : -1;
        if (ol < 0 || !n1) continue;
        vec3 p0 = *(vec3 *)((uint8_t *)n0 + ol), p1 = *(vec3 *)((uint8_t *)n1 + ol);
        float *r = g_kz_rift >= 0 ? g_rift_loc[g_kz_rift] : 0;
        int far1 = r && (p1.x - r[0]) * (p1.x - r[0]) + (p1.y - r[1]) * (p1.y - r[1]) > (p0.x - r[0]) * (p0.x - r[0]) + (p0.y - r[1]) * (p0.y - r[1]);
        lx[k] = far1 ? p1.x : p0.x; ly[k] = far1 ? p1.y : p0.y;
    }
    FILE *f = fopen(fn, "w");
    if (f) { for (int k = 0; k < 16; k++) if (first[k] >= 0) fprintf(f, "lane %d wave %d from %.0f %.0f\n", k, first[k], lx[k], ly[k]); fclose(f); }
    logf_("route: lane %d (from %.0f %.0f) has minions from wave %d", l, lx[l], ly[l], wave);
}
static void build_dump(int wave)
{
    static int last = -1;
    if (wave == last) return;
    last = wave;
    spotfile_name();
    if (!g_spotfile[0]) return;
    char fn[MAX_PATH]; snprintf(fn, sizeof fn, "%s", g_spotfile);
    char *b = strstr(fn, "omdu_botspots_"); if (!b) return;
    char map[96]; snprintf(map, sizeof map, "%s", b + 14); char *dot = strrchr(map, '.'); if (dot) *dot = 0;
    const char *port = g_sab_file[0] && strrchr(g_sab_file, '_') ? strrchr(g_sab_file, '_') + 1 : "x";
    char pt[16]; snprintf(pt, sizeof pt, "%s", port); dot = strrchr(pt, '.'); if (dot) *dot = 0;
    if (g_log_port) snprintf(b, sizeof fn - (b - fn), "omdu_build_%s_%d.txt", map, g_log_port);   /* (both match servers run "team 1" in their own world) */
    else snprintf(b, sizeof fn - (b - fn), "omdu_build_%s_team%d.txt", map, g_kz_team);
    FILE *f = fopen(fn, "w");
    if (!f) return;
    static const wchar_t *kinds[] = { L"RTrapBarricade", L"RTrapBarricadeGreatWall", L"RTrapSpikes", L"RTrapTar", L"RTrapBrimstone",
                                      L"RTrapArrowWall", L"RTrapWallBlades", L"RTrapBallistaCeiling", L"RTrapGrinder", L"RTrapSpikeWall",
                                      L"RTrapAcidSprayer", L"RTrapNapthaSprayer", L"RTrapTeslaCoil", L"RTrapFloorScorcher", L"RTrapFlip" };
    int off_loc = -1, n = 0;
    fprintf(f, "# wave %d, the bots' team here %d\n", wave, g_kz_team);
    for (size_t k = 0; k < sizeof kinds / sizeof *kinds; k++)
        for (int i = 0, miss = 0; i < 400 && miss < 40; i++)
        {
            wchar_t nm[64]; swprintf(nm, 64, L"%ls_%d", kinds[k], i);
            void *t = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
            if (!t) { miss++; continue; }
            miss = 0;
            if (off_loc < 0) off_loc = find_prop(t, L"Location");
            if (off_loc < 0) break;
            vec3 l = *(vec3 *)((uint8_t *)t + off_loc);
            if (l.x == 0.f && l.y == 0.f) continue;   /* a template or not placed */
            fprintf(f, "%ls %.0f %.0f %.0f %d\n", kinds[k] + 5, l.x, l.y, l.z, call_int(t, L"GetTeamNum", 0, 0) & 0xff);
            n++;
        }
    fclose(f);
    logf_("build: %d traps written to %s", n, fn);
}
static void floormap_dump(void)
{
    static int done;
    if (done || !g_barr_tmpl || g_nspots <= 0 || g_kz_rift < 0) return;
    done = 1;
    spotfile_name();
    if (!g_spotfile[0]) return;
    char fn[MAX_PATH]; snprintf(fn, sizeof fn, "%s", g_spotfile);
    char *b = strstr(fn, "omdu_botspots_"); if (!b) return;
    memcpy(b, "omdu_floormap_", 14);
    float x0 = g_rift_loc[g_kz_rift][0], x1 = x0, y0 = g_rift_loc[g_kz_rift][1], y1 = y0;
    for (int k = 0; k < g_nspots; k++) { if (g_spots[k].x < x0) x0 = g_spots[k].x; if (g_spots[k].x > x1) x1 = g_spots[k].x; if (g_spots[k].y < y0) y0 = g_spots[k].y; if (g_spots[k].y > y1) y1 = g_spots[k].y; }
    for (int i = 0; i < g_nrifts; i++) { if (g_rift_loc[i][0] < x0) x0 = g_rift_loc[i][0]; if (g_rift_loc[i][0] > x1) x1 = g_rift_loc[i][0]; if (g_rift_loc[i][1] < y0) y0 = g_rift_loc[i][1]; if (g_rift_loc[i][1] > y1) y1 = g_rift_loc[i][1]; }
    x0 -= 1500.f; y0 -= 1500.f; x1 += 1500.f; y1 += 1500.f;
    float step = 250.f;
    while (((x1 - x0) / step + 1) * ((y1 - y0) / step + 1) > 9000.f) step += 125.f;
    FILE *f = fopen(fn, "w");
    if (!f) return;
    nav_init();
    LARGE_INTEGER f0, t0, t1; QueryPerformanceFrequency(&f0); QueryPerformanceCounter(&t0);
    fprintf(f, "# x y zguess | snapped x y z (0 0 0: off the walkable floor) | barricade code at zguess-40 | at snapped z-40\n");
    for (int i = 0; i < g_nrifts; i++) fprintf(f, "# %s %.0f %.0f %.0f\n", g_rift_wc[i] ? "warcamp" : "rift", g_rift_loc[i][0], g_rift_loc[i][1], g_rift_loc[i][2]);
    /* our team's guardian spots and the wall and ceiling trap grids (what a route passes counts) */
    {
        int off_loc = -1, off_team = -1;
        for (int z = 0; z < 48; z++)
        {
            wchar_t nm[32]; swprintf(nm, 32, L"RGuardianZone_%d", z);
            void *zone = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
            if (!zone) continue;
            if (off_loc < 0) { off_loc = find_prop(zone, L"Location"); off_team = find_prop(zone, L"GuardianTeam"); }
            if (off_loc < 0) break;
            vec3 zp = *(vec3 *)((uint8_t *)zone + off_loc);
            fprintf(f, "# guardian %.0f %.0f %.0f %d\n", zp.x, zp.y, zp.z, off_team >= 0 ? *(int32_t *)((uint8_t *)zone + off_team) : -1);
        }
        fprintf(f, "# team %d\n", g_kz_team);
        load_grids();
        for (int sf = 0; sf < 3; sf++) for (int g = 0; g < g_ngrids[sf]; g++)
            fprintf(f, "# grid %d %.0f %.0f %.0f\n", sf, g_grids[sf][g].loc.x, g_grids[sf][g].loc.y, g_grids[sf][g].loc.z);
    }
    int n = 0;
    for (float y = y0; y <= y1; y += step)
        for (float x = x0; x <= x1; x += step)
        {
            vec3 p = { x, y, g_rift_loc[g_kz_rift][2] }; float bd = 1e30f;
            for (int k = 0; k < g_nspots; k++) { float dx = g_spots[k].x - x, dy = g_spots[k].y - y, d = dx * dx + dy * dy; if (d < bd) { bd = d; p.z = g_spots[k].z; } }
            vec3 s = {0}; if (g_nav_snap) nav_snap(p, &s);
            vec3 q1 = p; q1.z -= 40.f; vec3 q2 = s; q2.z -= 40.f;
            int c1 = spot_code(g_barr_tmpl, q1), c2 = (s.x != 0.f || s.y != 0.f) ? spot_code(g_barr_tmpl, q2) : -2;
            fprintf(f, "%.0f %.0f %.0f %.0f %.0f %.0f %d %d\n", x, y, p.z, s.x, s.y, s.z, c1, c2);
            n++;
        }
    fclose(f);
    QueryPerformanceCounter(&t1);
    logf_("floormap: %d points every %.0f written to %s (%.0f ms)", n, step, fn, 1000.0 * (t1.QuadPart - t0.QuadPart) / f0.QuadPart);
}
/* A row's real opening, from the game itself: barricade middles every 250 across the row; the
   free run around the minions' line is the floor between the walls. 1 with its two end middles. */
static int row_opening1(float along, float *lo, float *hi);
/* The opening a whole row has to fill: a barricade is 500 deep, so the floor must be free at the
   row's front, middle and back; the opening is where all three are free. A row across a doorway
   would otherwise see the room's floor past the door frame and put its gap behind the frame, out
   of the minions' way (the way then closed). */
static int row_opening(float along, float *lo, float *hi)
{
    float l0, h0, l1, h1, l2, h2;
    if (!row_opening1(along - 250.f, &l0, &h0) || !row_opening1(along, &l1, &h1) || !row_opening1(along + 250.f, &l2, &h2)) return 0;
    *lo = fmaxf(l0, fmaxf(l1, l2)); *hi = fminf(h0, fminf(h1, h2));
    return *hi > *lo;
}
static int row_opening1(float along, float *lo, float *hi)
{
    /* 4500 to either side: a room after the narrow part can be close to 4000 wide (The Baths' main
       room), and an opening with no wall seen on a side is open floor, not a row */
    #define RO_N 37
    float px = -g_kz_dy, py = g_kz_dx;
    int free_[RO_N]; int any = 0;
    for (int k = 0; k < RO_N; k++)
    {
        float side = -4500.f + 250.f * k;
        vec3 c = g_kz; c.x += g_kz_dx * along + px * side; c.y += g_kz_dy * along + py * side; c.z -= 40.f;
        free_[k] = spot_free(c);
        if (free_[k] < 0) return 0;
        any |= free_[k];
    }
    if (!any) return 0;
    int mid = RO_N / 2;   /* side 0: the minions' line */
    if (!free_[mid]) { int b = -1; for (int d = 1; d < 13 && b < 0; d++) { if (mid - d >= 0 && free_[mid - d]) b = mid - d; else if (mid + d < RO_N && free_[mid + d]) b = mid + d; } if (b < 0) return 0; mid = b; }
    int a = mid, z = mid;
    while (a > 0 && free_[a - 1]) a--;
    while (z < RO_N - 1 && free_[z + 1]) z++;
    if (a == 0 || z == RO_N - 1) return 0;   /* no wall found on a side: open floor */
    *lo = -4500.f + 250.f * a; *hi = -4500.f + 250.f * z;
    return 1;
    #undef RO_N
}
static int row_walls(float along, float *wl, float *wr)
{
    float px = -g_kz_dy, py = g_kz_dx, l = 1e9f, r = -1e9f; int nl = 0, nr = 0;
    for (int g = 0; g < g_ngrids[1]; g++)
    {
        float dx = g_grids[1][g].loc.x - g_kz.x, dy = g_grids[1][g].loc.y - g_kz.y;
        float a = dx * g_kz_dx + dy * g_kz_dy, sd = dx * px + dy * py;
        if (fabsf(a - along) > 400.f || fabsf(sd) > 3000.f || fabsf(g_grids[1][g].loc.z - g_kz.z) > 900.f) continue;
        if (sd > 0) { if (sd < l) l = sd; nl++; } else { if (sd > r) r = sd; nr++; }
    }
    *wl = l; *wr = r;
    return nl > 0 && nr > 0 && l - r > 1100.f && l - r < 2600.f;
}
static void *place_barricade(void *pawn, void *place, int p_item, int p_loc, int p_ret, void *item, vec3 *where)
{
    channel_setup();
    if (g_fm_n > 0) { if (!g_maze_full++) logf_("bots: the funnel's walls are the maze: no zigzag rows"); return 0; }
    float px = -g_kz_dy, py = g_kz_dx;
    int attempts = 0;
    static unsigned char out_done[ZZ_ROWS], row_exact[ZZ_ROWS];
    unsigned char *row_ok = g_row_ok; float *row_l = g_row_l, *row_r = g_row_r;
    /* every row's opening first: with the game's own answer, a row works wherever it finds walls on
       both sides, even a corridor two barricades wide (one barricade a row, alternating sides) */
    static int rows_done;
    if (!rows_done)
    {
        rows_done = 1;
        int exact_ok = 0;
        for (int r = 0; r < ZZ_ROWS; r++)
        {
            float along = ZZ_ALONG(r), lo, hi;
            int base = r >= 2 && r <= 4;
            g_row_on[r] = 0; g_row_exp[r] = 0;
            int found = row_opening(along, &lo, &hi);
            /* not here: a little further out (away from the maze's middle row) */
            if (!found && r != 3)
                for (int k = 1; k <= 2 && !found; k++)
                {
                    float a2 = along + (r > 3 ? 250.f : -250.f) * k;
                    if (row_opening(a2, &lo, &hi)) { found = 1; along = g_row_along[r] = a2; logf_("bots: zigzag row %d: moved to %.0f along", r, a2); }
                }
            if (found)
            {
                /* from the game: the end middles sit a half barricade off the walls */
                row_l[r] = hi + 250.f; row_r[r] = lo - 250.f; row_exact[r] = 1;
                float w = row_l[r] - row_r[r];
                if (base && w >= 1000.f && w <= 2600.f) { row_ok[r] = 1; g_row_on[r] = 1; exact_ok++; }
                else if (w >= 1000.f && w <= 4600.f) { row_ok[r] = 1; g_row_exp[r] = 1; }   /* wider: an expansion */
                else row_ok[r] = 0;
                logf_("bots: zigzag row %d: the game's opening %.0f to %.0f%s", r, row_r[r], row_l[r],
                      !row_ok[r] ? " (too wide or narrow: left out)" : g_row_exp[r] ? " (an expansion, for later)" : "");
            }
            else if (g_ch_ok && base)
            {
                row_ok[r] = r == 3 ? 1 : row_walls(along, &row_l[r], &row_r[r]);   /* the middle row is the kill zone's own */
                if (r == 3) { row_l[r] = g_ch_wl; row_r[r] = g_ch_wr; }
                g_row_on[r] = row_ok[r];
                logf_("bots: zigzag row %d: walls %.0f and %.0f%s", r, row_l[r], row_r[r], row_ok[r] ? "" : " (out in a room: left out)");
            }
            else row_ok[r] = 0;
        }
        for (int r = 0; r < ZZ_ROWS; r++)
            if (row_ok[r] && ZZ_ALONG(r) < g_kz_min_along)
            {
                if (g_row_on[r] && row_exact[r]) exact_ok--;
                row_ok[r] = 0; g_row_on[r] = 0;
                logf_("bots: zigzag row %d: before the ways in meet, left out", r);
            }
        /* each row's gap goes where minions have walked: a gap no minion reaches (behind a door
           frame, in a dead corner) closes the way. With no walked spot at either end, no row. */
        for (int r = 0; r < ZZ_ROWS; r++)
        {
            if (!row_ok[r]) continue;
            float along = ZZ_ALONG(r);
            vec3 cl = g_kz, cr = g_kz;
            cl.x += g_kz_dx * along + px * (row_l[r] - 250.f); cl.y += g_kz_dy * along + py * (row_l[r] - 250.f);
            cr.x += g_kz_dx * along + px * (row_r[r] + 250.f); cr.y += g_kz_dy * along + py * (row_r[r] + 250.f);
            int nl = walked_near(cl, 450.f) + pred_near(cl, 600.f), nr = walked_near(cr, 450.f) + pred_near(cr, 600.f);
            g_row_nl[r] = nl; g_row_nr[r] = nr;
            int want_left = (r & 1) != 0;
            if (want_left && !nl && nr) g_row_flip[r] = 1;
            else if (!want_left && !nr && nl) g_row_flip[r] = 1;
            else if (!nl && !nr && g_nspots > 50) { if (g_row_on[r] && row_exact[r]) exact_ok--; row_ok[r] = 0; g_row_on[r] = 0; }
            logf_("bots: zigzag row %d: %d / %d walked spots at its ends%s", r, nl, nr, !row_ok[r] ? ": no way through seen, left out" : g_row_flip[r] ? ": gap moved to the other end" : "");
        }
        /* no row in the narrow part (a map whose kill zone is out on open floor, Banquet Hall): start
           the maze from the expansion row nearest the kill zone that minions walk through, and grow
           it from there like any other maze */
        if (!exact_ok && !g_ch_ok)
        {
            int b = -1; float stop = maze_stop();
            for (int r = 0; r < ZZ_ROWS; r++)
                if (row_ok[r] && g_row_exp[r] && row_exact[r] && ZZ_ALONG(r) <= stop && (g_row_nl[r] || g_row_nr[r] || g_nspots <= 50)
                    && (b < 0 || fabsf(ZZ_ALONG(r)) < fabsf(ZZ_ALONG(b)))) b = r;
            if (b >= 0)
            {
                g_row_on[b] = 1; g_row_exp[b] = 0; exact_ok = 1;
                logf_("bots: no row in the narrow part: the maze starts at row %d (%.0f along, %.0f to %.0f across)", b, ZZ_ALONG(b), row_r[b], row_l[b]);
            }
        }
        if (exact_ok && !g_ch_ok)
        {
            /* the corridor's walls for the floor traps between the rows: the narrowest row's */
            int b = -1; for (int r = 0; r < ZZ_ROWS; r++) if (g_row_on[r] && (b < 0 || row_l[r] - row_r[r] < row_l[b] - row_r[b])) b = r;
            g_ch_wl = row_l[b]; g_ch_wr = row_r[b]; g_ch_ok = 1;
        }
    }
    if (!g_ch_ok) { if (!g_maze_full++) logf_("bots: no zigzag: no row with walls on both sides"); return 0; }
    for (int r = 0; r < ZZ_ROWS && r < CH_ROWS; r++)
    {
        float along = ZZ_ALONG(r);
        if (!row_ok[r] || !g_row_on[r]) continue;
        float from = row_gap_left(r) ? row_r[r] : row_l[r], to = row_gap_left(r) ? row_l[r] : row_r[r], step = from > to ? -500.f : 500.f;
        /* the wall spots only tell roughly where the wall is: a row's starting end may have floor past
           it (a gap there makes two ways through). Try barricades further out on that side, until
           one doesn't fit: that is the wall. */
        if (row_exact[r]) out_done[r] = 3;   /* the game told us where the walls are */
        while (out_done[r] < 3)
        {
            int o = out_done[r]++;
            float side = from + step * 0.5f - step * (1 + o);   /* 500, 1000, 1500 past the first spot, wall-ward */
            vec3 c = g_kz; c.x += g_kz_dx * along + px * side; c.y += g_kz_dy * along + py * side; c.z -= 40.f;
            uint8_t pp[96] = {0};
            *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
            ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
            if (*(void **)(pp + p_ret)) { g_maze_placed++; *where = c; logf_("bots: zigzag row %d reaches further than the wall spots (%.0f)", r, side); return *(void **)(pp + p_ret); }
            out_done[r] = 3;   /* the wall: done on this side */
            if (++attempts >= 8) return 0;
        }
        for (int n = 0; n < CH_STEPS; n++)
        {
            if (g_maze_tried[r][n]) continue;
            g_maze_tried[r][n] = 1;
            float side = from + step * 0.5f + step * n;   /* barricade middles: 250 off the wall, then every 500 */
            if (fabsf(to - side) < 750.f) { for (int q = n; q < CH_STEPS; q++) g_maze_tried[r][q] = 1; break; }   /* leave the gap */
            vec3 c = g_kz; c.x += g_kz_dx * along + px * side; c.y += g_kz_dy * along + py * side; c.z -= 40.f;
            uint8_t pp[96] = {0};
            *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
            ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
            if (*(void **)(pp + p_ret)) { g_maze_placed++; *where = c; return *(void **)(pp + p_ret); }
            if (++attempts >= 8) return 0;
        }
    }
    if (!g_maze_full++) logf_("bots: the zigzag is done (%d barricades)", g_maze_placed);
    return 0;
}
/* Floor trap spots in the zigzag: each row's gap (every minion walks through it), then across the
   corridors between and around the rows; without a zigzag, the lane line. Which spot a trap takes
   goes by what it does, in the order the minions meet them (the user's build):
     role 0, first (brimstone): the earliest spots, so minions burn through the rest;
     role 1, tar: the spot nearest a wall trap's line of fire, so slowed minions take more shots;
     role 2, the rest (spikes...): the latest spots, after the tar.
   Each spot is tried once per build stop (g_ch_floor_next = 0 clears them). */
static int g_ch_floor_next;
static vec3 g_walltraps[32]; static int g_nwalltraps;
/* The floor spots on the minions' way through the zigzag, nothing off it: the cell in front of the
   first row's gap, each row's gap, the corridor between two rows (wall to wall: minions cross it from
   one gap to the other), and the cell behind the last row's gap. Without a zigzag, the lane line. */
/* The floor spots on the minions' way through the zigzag, in the order they walk them (*order):
   each row's gap, then the corridor after it from that gap across to the next row's gap; the cells
   just in front of the first row and behind the last one are outside the maze (*outside). Without a
   zigzag, the lane line. */
static int floor_spot_at(int q, float *along, float *side, int *order, int *outside)
{
    *outside = 0;
    if (!g_ch_ok)
    {
        if (q >= 12) return 0;
        *along = -2750.f + 500.f * q; *side = g_ch_lane; *order = q; return 1;
    }
    int first = -1, last = -1;
    for (int r = 0; r < ZZ_ROWS; r++) if (g_row_on[r]) { if (first < 0) first = r; last = r; }
    if (first < 0) return 0;
    #define ROW_ALONG(r) ZZ_ALONG(r)
    #define GAP_SIDE(r) (g_row_l[r] ? (row_gap_left(r) ? g_row_l[r] - 250.f : g_row_r[r] + 250.f) : ((r) & 1 ? g_ch_wl - 250.f : g_ch_wr + 250.f))
    int n = 0, ord = 0;
    if (q == n++) { *along = ROW_ALONG(first) - 500.f; *side = GAP_SIDE(first); *order = -1; *outside = 1; return 1; }
    for (int r = first; r <= last; r++)
    {
        if (!g_row_on[r]) continue;
        if (q == n++) { *along = ROW_ALONG(r); *side = GAP_SIDE(r); *order = ord; return 1; }
        ord++;
        int r2 = next_on(r);
        if (r < last && r2 > 0)
        {
            float wl = g_row_l[r] && g_row_l[r2] ? fminf(g_row_l[r], g_row_l[r2]) : g_ch_wl;
            float wr = g_row_r[r] && g_row_r[r2] ? fmaxf(g_row_r[r], g_row_r[r2]) : g_ch_wr;
            /* across the corridor from this row's gap to the next one's */
            float from = GAP_SIDE(r), to = GAP_SIDE(r2), step = to > from ? 500.f : -500.f;
            int cells = (int)((wl - wr) / 500.f + 0.01f);
            for (int k = 0; k < cells; k++)
            {
                float sd = from + step * k;
                if (sd > wl - 249.f || sd < wr + 249.f) break;
                if (q == n++) { *along = ZZ_CORRIDOR2(r, r2); *side = sd; *order = ord + k; return 1; }
            }
            ord += cells;
        }
    }
    if (q == n++) { *along = ROW_ALONG(last) + 500.f; *side = GAP_SIDE(last); *order = 1000; *outside = 1; return 1; }
    return 0;
    #undef ROW_ALONG
    #undef GAP_SIDE
}
/* Which spot a trap takes, by what it does (the user's build): brimstone (role 0) the first spots
   inside the maze, so minions burn through the rest; tar (role 1) the spot nearest a wall trap's
   line of fire, so slowed minions take more shots; spikes and the rest (role 2) the last spots
   inside the maze, before the next gap. Spots outside the maze only once those are taken. Each
   spot is tried once per build stop (g_ch_floor_next = 0 clears them). */
/* A floor trap there would take a funnel block's or maze wall's barricade spot (built later, or to be
   rebuilt): the game then shifts or refuses that barricade and the wall gets a gap the minions walk
   through, past the traps (Banquet Hall, autotest: maze wall 2 got one at a trap). */
static int near_cut(vec3 c)
{
    for (int k = 0; k < g_ncuts; k++)
        for (int q = 0; q < g_cuts[k].n; q++)
        {
            vec3 w = g_fn_pos[g_cuts[k].cell[q]];
            float dx = w.x - c.x, dy = w.y - c.y;
            if (dx * dx + dy * dy < 420.f * 420.f && fabsf(w.z - c.z) < 400.f) return 1;
        }
    return 0;
}
static int channel_floor_spot_role(vec3 *v, int role)
{
    static unsigned char tried[64];
    if (g_ch_floor_next == 0) { memset(tried, 0, sizeof tried); g_ch_floor_next = 1; }   /* a new build stop */
    if (g_fm_n > 0 && !g_ch_ok)
    {
        /* no zigzag rows: the funnel's route through the kill zone, every 500 in walking order
           (brimstone earliest, tar by a wall trap, the rest last), off the maze walls */
        int best = -1; float bscore = 1e30f;
        for (int q = 0; q < 64 && 2 * q < g_fm_n; q++)
        {
            if (tried[q]) continue;
            vec3 c = g_fn_pos[g_fm_path[2 * q]];
            if (near_cut(c)) { tried[q] = 1; continue; }
            float score = role == 0 ? (float)q : role == 2 ? -(float)q : 1e9f;
            if (role == 1)
            {
                for (int w = 0; w < g_nwalltraps; w++) { float dx = g_walltraps[w].x - c.x, dy = g_walltraps[w].y - c.y, d = dx * dx + dy * dy; if (fabsf(g_walltraps[w].z - c.z) < 900.f && d < score) score = d; }
                if (score > 1200.f * 1200.f) score = 1e8f + (float)q;
            }
            if (score < bscore) { bscore = score; best = q; }
        }
        if (best < 0) return 0;
        tried[best] = 1;
        *v = g_fn_pos[g_fm_path[2 * best]]; v->z -= 40.f;
        return 1;
    }
    if (!g_ch_ready) return 0;
    float px = -g_kz_dy, py = g_kz_dx;
    int best = -1; float bscore = 1e30f, ba = 0, bs = 0;
    for (int q = 0; q < 64; q++)
    {
        float along, side; int order, outside; int r = floor_spot_at(q, &along, &side, &order, &outside);
        if (r == 0) break;
        if (r < 0 || tried[q]) continue;
        float score;
        if (role == 0) score = (float)order;
        else if (role == 2) score = -(float)order;
        else
        {
            /* in front of a wall trap: the nearest one's distance, from the spot's middle */
            vec3 c = g_kz; c.x += g_kz_dx * along + px * side; c.y += g_kz_dy * along + py * side;
            score = 1e9f;
            for (int w = 0; w < g_nwalltraps; w++)
            {
                float dx = g_walltraps[w].x - c.x, dy = g_walltraps[w].y - c.y, d = dx * dx + dy * dy;
                if (fabsf(g_walltraps[w].z - c.z) < 900.f && d < score) score = d;
            }
            if (score > 1200.f * 1200.f) score = 1e8f + (float)order;   /* no wall trap near: early in the maze */
        }
        if (outside) score += 1e12f;   /* outside the maze: last */
        if (score < bscore) { bscore = score; best = q; ba = along; bs = side; }
    }
    if (best < 0) return 0;
    tried[best] = 1;
    *v = g_kz; v->x += g_kz_dx * ba + px * bs; v->y += g_kz_dy * ba + py * bs; v->z -= 40.f;
    return 1;
}
/* Place on the nearest grid of this surface to the kill zone: each grid tried at its centre and
   then at offsets (8 tries a grid, cycled), within 1600 of the kill zone. Returns the trap or 0. */
static int g_ch_ready; static float g_ch_lane;
static void channel_setup(void);
/* How far a grid is from where the traps should go: the channel's lane once there is one (its length
   through the kill zone), else the kill zone's middle. */
static float grid_dist2(vec3 g)
{
    if (g_fm_n > 0 && !g_ch_ok)
    {
        /* beside the funnel's route through the kill zone, the earlier on it the better */
        float bd = 1e30f; int bi = 0;
        for (int k = 0; k < g_fm_n; k++) { vec3 p = g_fn_pos[g_fm_path[k]]; float ex = p.x - g.x, ey = p.y - g.y, d = ex * ex + ey * ey; if (fabsf(p.z - g.z) < 900.f && d < bd) { bd = d; bi = k; } }
        if (bd > 900.f * 900.f) return 1e12f;   /* not beside the route */
        return bd + 4000.f * bi;
    }
    float dx = g.x - g_kz.x, dy = g.y - g_kz.y;
    if (!g_ch_ready) return dx * dx + dy * dy;
    float along = dx * g_kz_dx + dy * g_kz_dy, side = dx * -g_kz_dy + dy * g_kz_dx - g_ch_lane;
    float over = fabsf(along) > 1250.f ? fabsf(along) - 1250.f : 0.f;
    if (g_ch_ok)
    {
        /* zigzag: the walls of the corridors between the rows. There minions walk from one row's gap
           across to the next row's gap, straight at or away from the side walls, so a wall trap there
           has them in front of it for its whole reach (a trap beside a gap is only passed) */
        float bestc = 1e9f; int have = 0;
        for (int r = 0; r + 1 < ZZ_ROWS; r++)
            if (g_row_on[r] && next_on(r) > 0) { float c = fabsf(along - ZZ_CORRIDOR2(r, next_on(r))); if (c < bestc) bestc = c; have = 1; }
        if (!have)   /* a single row: the floor just before and after it, where minions turn to its gap */
            for (int r = 0; r < ZZ_ROWS; r++)
                if (g_row_on[r]) { float r0 = ZZ_ALONG(r), c = fminf(fabsf(along - (r0 - 500.f)), fabsf(along - (r0 + 500.f))); if (c < bestc) bestc = c; have = 1; }
        /* only the maze's own walls: a wall further out to the side is in another room */
        float sd0 = side + g_ch_lane, mwl = g_ch_wl, mwr = g_ch_wr;
        for (int r = 0; r < ZZ_ROWS; r++) if (g_row_on[r] && g_row_l[r]) { if (g_row_l[r] > mwl) mwl = g_row_l[r]; if (g_row_r[r] < mwr) mwr = g_row_r[r]; }
        if (sd0 > mwl + 300.f || sd0 < mwr - 300.f) return 1e12f;
        /* nor past either end of the maze: wall and ceiling traps further out only see minions walking
           by (36 ceiling ballistas spread round the rooms at difficulty 5) */
        float amin = 1e9f, amax = -1e9f;
        for (int r = 0; r < ZZ_ROWS; r++) if (g_row_on[r]) { if (ZZ_ALONG(r) < amin) amin = ZZ_ALONG(r); if (ZZ_ALONG(r) > amax) amax = ZZ_ALONG(r); }
        if (amin < 1e8f && (along < amin - 1000.f || along > amax + 1000.f)) return 1e12f;
        /* and the nearer the maze's entrance the better: the traps start on the minions sooner */
        float early = (along + 3000.f) * 100.f;
        if (have) return bestc * bestc * 4.f + over * over * 4.f + 0.05f * side * side + early;
        return over * over * 4.f + 0.05f * side * side + early;   /* either wall along the zone */
    }
    return over * over + side * side;
}
/* A wall trap shoots straight out from its wall: behind a zigzag row's barricades (the row starts at
   that wall, so the barricades stand right in front of it) it only hits barricades. Such spots are
   left out; next to a row's gap, or between rows, the minions walk right in front of it. */
static int wall_blocked(vec3 g, int t)
{
    if (!g_ch_ok) return 0;
    static const float slide[8] = { 0, 250, -250, 500, -500, 125, -125, 750 };
    float dx = g.x - g_kz.x + g_kz_dx * slide[t & 7], dy = g.y - g_kz.y + g_kz_dy * slide[t & 7];
    float along = dx * g_kz_dx + dy * g_kz_dy, side = dx * -g_kz_dy + dy * g_kz_dx;
    for (int r = 0; r < ZZ_ROWS; r++)
    {
        if (!g_row_on[r] || fabsf(along - ZZ_ALONG(r)) > 450.f) continue;
        int from_left = !row_gap_left(r);   /* the barricades start at the wall opposite the gap */
        if ((side > 0) == from_left) return 1;
    }
    return 0;
}
static void *place_on_grid(void *pawn, void *place, int p_item, int p_loc, int p_ret, void *item, int surface, vec3 *where)
{
    channel_setup();
    static const float off[8][3] = { {0,0,0}, {200,0,0}, {-200,0,0}, {0,200,0}, {0,-200,0}, {0,0,150}, {200,200,0}, {-200,-200,0} };
    for (int pass = 0; pass < 6; pass++)
    {
        int bestg = -1; float bd = (2200.f + g_kz_grow) * (2200.f + g_kz_grow);
        for (int g = 0; g < g_ngrids[surface]; g++)
        {
            if (g_grids[surface][g].tries >= 8) continue;
            float d = grid_dist2(g_grids[surface][g].loc);
            if (surface == 1 && g_grids[surface][g].loc.z - g_kz.z > 700.f) continue;   /* a wall section up high: nothing walks there */
            if (d < bd && fabsf(g_grids[surface][g].loc.z - g_kz.z) < 900.f) { bd = d; bestg = g; }
        }
        if (bestg < 0) { if (maze_expand()) return 0; if (g_kz_grow < 1200.f) { g_kz_grow += 600.f; logf_("grids: the kill zone is full, widening to %.0f", 2200.f + g_kz_grow); } return 0; }
        int t = g_grids[surface][bestg].tries++;
        vec3 c = g_grids[surface][bestg].loc;
        if (surface == 1 && wall_blocked(c, t)) continue;
        /* only where minions have walked: a wall trap beside floor no minion crosses (a maze end, a
           corner past a gap) never fires */
        /* (between the maze's first and last row the minions cross every corridor wall to wall, even
           where the walk data from open floor shows none) */
        if (surface && g_nspots > 50 && !in_maze_corridors(c) && !walked_near_xy(c, surface == 1 ? 650.f : 500.f) && !pred_near(c, 700.f)) { g_grids[surface][bestg].tries = 8; continue; }
        if (surface == 1)
        {
            /* a wall trap shoots straight out, a couple of squares: it goes low on the wall, at the
               height the minions walk (the kill zone's floor + ~200), sliding along the wall */
            static const float slide[8] = { 0, 250, -250, 500, -500, 125, -125, 750 };
            c.x += g_kz_dx * slide[t]; c.y += g_kz_dy * slide[t];
            c.z = g_kz.z + 200.f + (t & 1 ? 50.f : 0.f);
        }
        else { c.x += off[t][0]; c.y += off[t][1]; if (surface == 0) c.z += off[t][2] * 0.f; }
        uint8_t pp[96] = {0};
        *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
        void *trap = *(void **)(pp + p_ret);
        if (trap)
        {
            g_grids[surface][bestg].tries--; *where = c;   /* a grid that takes traps: try it again */
            if (surface == 1 && g_nwalltraps < 32) g_walltraps[g_nwalltraps++] = c;   /* for the tar to go in front of */
            return trap;
        }
    }
    return 0;
}

static char g_rb_barr[8][16], g_rb_skip[8][16];   /* which of a bot's trap kinds is a barricade / left out */
static int g_forks_done;   /* the forks are closed (or can't be) */
static char g_rb_val[8][16];   /* how much a kind is worth to a bot: 3 kills, 2 unknown, 1 slows, 0 left out */
/* A player buys the traps that kill (spikes, brimstone, arrow walls) and only a little of what slows
   (tar, ice); pushers, launchers and the coin and mana traps only pay off placed with thought. */
static int trap_value(const char *n)
{
    static const char *kill[] = { "Spike", "Brimstone", "Arrow", "Blade", "Grinder", "Saw", "Acid", "Lava", "Shock", "Zapper",
                                  "Dart", "Boom", "Mace", "Ballista", "Cannon", "Flame", "Fire", "Poison", "Lightning", "Crusher" };
    static const char *slow[] = { "Tar", "Ice", "Frost", "Freeze", "Slow", "Web", "Snare" };
    static const char *skip[] = { "Flip", "Push", "Spring", "Steam", "Haymaker", "Coin", "Mana", "Heal", "Decoy", "Vent", "Launch" };
    for (size_t k = 0; k < sizeof skip / sizeof *skip; k++) if (strstr(n, skip[k])) return 0;
    for (size_t k = 0; k < sizeof slow / sizeof *slow; k++) if (strstr(n, slow[k])) return 1;
    for (size_t k = 0; k < sizeof kill / sizeof *kill; k++) if (strstr(n, kill[k])) return 3;
    return 2;
}
static int g_cut_only[8];
static void bot_place_trap(int i, void *bot, void *pawn)
{
    if (g_nspots < 0) find_spots();
    if (g_kz_team < 0) g_kz_team = call_int(bot, L"GetTeamNum", 0, 0) & 0xff;
    pick_kill_zone();
    if (g_nspots <= 0 || g_trap_tries[i] > 400) return;
    /* the team shares one trap limit (85): the bots leave room for the players (the user hit the limit
       while the bots spread floor traps), at most 55 for the team, and 25 a bot */
    {
        static int told[8];
        int o = find_prop(bot, L"PlayerReplicationInfo");
        void *pri = o > 0 ? *(void **)((uint8_t *)bot + o) : 0;
        int team = pri ? call_int(pri, L"GetTeamPlacedTrapCount", 0, 0) : -1;
        if (g_traps_placed[i] >= 25 || team >= 55)
        {
            if (!told[i]++) logf_("bots: bot %d stops placing traps (%d placed, the team has %d): room left for the players", i, g_traps_placed[i], team);
            return;
        }
        /* the maze walls still to come keep their share of the 25: at difficulty 5 the bots spent all 25
           on traps in round 1 and the third wall never went up (autotest) */
        int reserve = 0, nb2 = 0;
        for (int k = 0; k < g_ncuts; k++) if (g_cut_state[k] == 0) reserve += fn_bars(g_cuts[k].n);
        for (int b2 = 0; b2 < 8; b2++) { wchar_t bn2[32]; swprintf(bn2, 32, L"RBotController_%d", b2); void *bo = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, bn2, 0); if (bo && !is_boss_bot(bo)) nb2++; }
        if (nb2 < 1) nb2 = 1;
        g_cut_only[i] = g_traps_placed[i] >= 25 - (reserve + nb2 - 1) / nb2;
        static int told2[8];
        if (g_cut_only[i] && !told2[i]++) logf_("bots: bot %d keeps its last %d trap(s) for the maze walls still to come", i, 25 - g_traps_placed[i]);
    }
    int off_rbs = find_prop(bot, L"ResponsiveBehaviors");
    if (off_rbs < 0) return;
    TArray *a = (TArray *)((uint8_t *)bot + off_rbs);
    void *rbs[16]; int nrb = 0;
    for (int k = 0; k < a->num && nrb < 16 && a->data; k++)
    {
        void *rb = ((void **)a->data)[k];
        char c[64]; class_name(rb, c, sizeof c);
        if (!strcmp(c, "RBotRBPlaceTrap")) rbs[nrb++] = rb;
        /* Once: what the game's own trap behaviour holds (does it know of designed trap spots?),
           with the trap grid objects of the map. */
        static int looked;
        if (!strcmp(c, "RBotRBPlaceTrap") && !looked && g_off_children >= 0)
        {
            looked = 1;
            char an[64]; arch_name(rb, an, sizeof an);
            logf_("trap ai: behaviour %s, archetype %s", c, an);
            list_fields(rb, "bot trap behaviour");
            static const wchar_t *grids[] = { L"RTrapGridManager_0", L"RTrapGrid_0", L"RTrapGrid_1", L"RAIBlackboard_0" };
            for (int gi = 0; gi < 4; gi++)
            {
                void *go = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, grids[gi], 0);
                logf_("trap ai: %ls %p", grids[gi], go);
                if (go && gi < 3) list_fields(go, "trap grid");
            }
            int n = 0; for (int gi = 0; gi < 400; gi++) { wchar_t gn[32]; swprintf(gn, 32, L"RTrapGrid_%d", gi); if (((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, gn, 0)) n++; }
            logf_("trap ai: %d trap grids on the map", n);
        }
    }
    if (!nrb) return;
    int ri = -1;
    /* a mix: at most 3 of a kind a round, and a kind that keeps failing is skipped until the next stop */
    /* which trap kinds are barricades: once per bot, from each kind's item */
    static int barr_known[8];
    if (!barr_known[i])
    {
        void *gi = find_func(rbs[0], L"GetItem");
        int o_r = gi ? fn_parm_off(gi, L"ReturnValue") : -1;
        for (int c = 0; c < nrb && gi && o_r >= 0; c++)
        {
            uint8_t q[64] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(rbs[c], gi, q, 0);
            void *it = *(void **)(q + o_r); char nmb[64] = "-";
            if (it) { arch_name(it, nmb, sizeof nmb); if (!strcmp(nmb, "-")) class_name(it, nmb, sizeof nmb); }
            g_rb_barr[i][c] = strstr(nmb, "Barricade") != 0;
            g_rb_val[i][c] = g_rb_barr[i][c] ? 2 : trap_value(nmb);
            /* flip traps and the like only help aimed at a hazard, which the bots can't do: left out */
            g_rb_skip[i][c] = !g_rb_barr[i][c] && g_rb_val[i][c] == 0;
            logf_("bots: bot %d trap kind %d: %s, %s", i, c, nmb, g_rb_barr[i][c] ? "barricade" : g_rb_val[i][c] == 3 ? "kills (first)" : g_rb_val[i][c] == 1 ? "slows (a few)" : g_rb_val[i][c] == 0 ? "left out" : "other");
        }
        barr_known[i] = 1;
    }
    /* the barricade's trap template, once: the floor map and the funnel ask the game about it */
    if (!g_barr_tmpl)
        for (int k = 0; k < nrb && !g_barr_tmpl; k++)
        {
            if (!g_rb_barr[i][k]) continue;
            void *gt = find_func(rbs[k], L"GetTrapTemplate");
            if (!gt) continue;
            uint8_t tq[32] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(rbs[k], gt, tq, 0);
            int o = fn_parm_off(gt, L"ReturnValue"); void *tmpl = o >= 0 ? *(void **)(tq + o) : 0;
            if (tmpl) { char tn[96] = "-"; obj_name(tmpl, tn, sizeof tn); g_barr_tmpl = tmpl; logf_("bots: barricade template %s", tn); }
        }
    floormap_dump();
    funnel_plan();
    pick_kill_zone();   /* (waited for the funnel on maps with several ways in) */
    if (!g_has_kz) return;
    /* the channel's barricades come first: other traps would take their spots; from round 2 also
       the barricades closing a fork */
    g_walls_later = g_bot_last_wave >= 1;
    if (g_has_kz && (cuts_pending() || !g_maze_full || (!g_forks_done && g_bot_last_wave >= 1)))
        for (int c = 0; c < nrb; c++) if (g_rb_barr[i][c] && g_type_placed[i][c] < 24) { ri = c; break; }
    g_walls_later = 0;
    /* then the best kind that may still go this round: killers first (up to 8 a round), others (4)
       and slowers (2) once those are placed or failing; same worth: in turn */
    for (int want = 3; want >= 1 && ri < 0; want--)
        for (int t = 0; t < nrb && ri < 0; t++)
        {
            int c = (g_trap_rb_next[i] + t) % nrb;
            /* tar and the like go in with the killers (cheap, and what makes them hit more often) */
            int v = g_rb_val[i][c] == 1 ? 3 : g_rb_val[i][c];
            if (g_rb_skip[i][c] || g_rb_barr[i][c] || v != want) continue;
            int cap = g_rb_val[i][c] == 1 ? 2 : want == 3 ? 8 : 4;
            if (g_trap_fails[i][c] < 6 && g_type_placed[i][c] < cap) { ri = c; g_trap_rb_next[i] = c + 1; }
        }
    /* without a kill zone, barricades as before (a few in the open) */
    for (int t = 0; t < nrb && ri < 0 && !g_has_kz && !g_maze_full; t++) { int c = g_trap_rb_next[i]++ % nrb; if (g_rb_barr[i][c] && g_trap_fails[i][c] < 6 && g_type_placed[i][c] < 14) { ri = c; break; } }
    /* the round's traps are in: more maze */
    if (ri < 0 && g_has_kz && g_bot_last_wave >= 1 && cuts_pending())
        for (int c = 0; c < nrb; c++) if (g_rb_barr[i][c] && g_type_placed[i][c] < 24) { ri = c; break; }
    /* nothing else left to place this round: the decoys */
    g_decoy_turn = 0;
    if (ri < 0 && g_has_kz && decoy_due())
        for (int c = 0; c < nrb; c++) if (g_rb_barr[i][c]) { ri = c; g_decoy_turn = 1; break; }
    if (ri < 0) return;   /* every trap type keeps failing this round */
    void *rb = rbs[ri];
    void *getitem = find_func(rb, L"GetItem"), *place = find_func(pawn, L"PlaceTrap");
    if (!getitem || !place) { if (g_trap_tries[i]++ == 0) logf_("bots: GetItem %p / PlaceTrap %p not found", getitem, place); return; }
    uint8_t gp[64] = {0};
    ((process_event_t)(g_base + RVA_PROCESS_EVENT))(rb, getitem, gp, 0);
    int o_ret = fn_parm_off(getitem, L"ReturnValue");
    void *item = o_ret >= 0 ? *(void **)(gp + o_ret) : 0;
    if (!item) return;
    int p_item = fn_parm_off(place, L"curItemTrap"), p_loc = fn_parm_off(place, L"trapLocation"), p_ret = fn_parm_off(place, L"ReturnValue");
    if (p_item < 0 || p_loc < 0 || p_ret < 0) return;
    /* not enough coin for this one: wait (a try now would burn its spots and widen the zone for nothing) */
    {
        void *ca = find_func(pawn, L"CanAffordTrap");
        if (ca)
        {
            uint8_t q[32] = {0}; *(void **)q = item; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, ca, q, 0);
            int o = fn_parm_off(ca, L"ReturnValue");
            if (o >= 0 && !(*(uint32_t *)(q + o) & 1)) return;
        }
    }
    /* which surface: the trap template's PlaceFloor / PlaceWall / PlaceCeiling */
    int surface = 0;
    void *gt = find_func(rb, L"GetTrapTemplate");
    if (gt)
    {
        uint8_t tq[32] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(rb, gt, tq, 0);
        int o = fn_parm_off(gt, L"ReturnValue"); void *tmpl = o >= 0 ? *(void **)(tq + o) : 0;
        if (tmpl) { int fl = read_bool(tmpl, L"PlaceFloor"), wl = read_bool(tmpl, L"PlaceWall"), cl = read_bool(tmpl, L"PlaceCeiling");
            surface = fl == 1 ? 0 : wl == 1 ? 1 : cl == 1 ? 2 : 0; g_last_tmpl = tmpl; }
    }
    /* walk to the next spot first; build there once within ~500 units (or after 15 s, so the bots
       keep building if a spot can't be reached) */
    ULONGLONG tnow = GetTickCount64();
    static ULONGLONG build_until[8];
    if (tnow < build_until[i]) goto build;   /* arrived: build around here for a few seconds */
    if (!g_bot_has_goal[i])
    {
        g_bot_goal[i] = g_spots[g_spot_next[i] % g_nspots];
        if (g_has_kz) { g_bot_goal[i] = g_kz; g_bot_goal[i].x += (float)((i % 3) - 1) * 250.f; }   /* build in the kill zone */
        g_bot_has_goal[i] = bot_walk_to(i, bot, pawn, g_bot_goal[i]) ? 1 : 2;   /* 2: can't walk, build from afar */
        g_bot_goal_since[i] = tnow;
        if (g_bot_has_goal[i] == 1) return;
    }
    if (g_bot_has_goal[i] == 1 && pawn_dist2(pawn, g_bot_goal[i]) > 500.f * 500.f && tnow < g_bot_goal_since[i] + 15000) return;
    g_bot_has_goal[i] = 0;
    build_until[i] = tnow + 4000;
    memset(g_trap_fails[i], 0, sizeof g_trap_fails[i]);   /* a new stop: every kind may try again */
    g_ch_floor_next = 0;   /* and the zigzag's floor spots: ones still free take a trap now */
    for (int s2 = 1; s2 < 3; s2++) for (int g = 0; g < g_ngrids[s2] && g_ngrids[s2] > 0; g++) if (g_grids[s2][g].tries >= 8) g_grids[s2][g].tries = 4;
build:
    if (g_cut_only[i] && surface != 0) return;   /* (wall and ceiling traps too: the slots are the walls') */
    if (g_has_kz && surface == 0)
    {
        char bn[64]; arch_name(item, bn, sizeof bn); if (!strcmp(bn, "-")) class_name(item, bn, sizeof bn);
        g_rb_barr[i][ri] = strstr(bn, "Barricade") != 0;
        if (g_cut_only[i] && !(strstr(bn, "Barricade") && cuts_pending())) return;
        /* the funnel's cuts first: until they're up the minions walk round the kill zone */
        if (strstr(bn, "Barricade") && cuts_pending())
        {
            vec3 at; void *bar = place_cut(pawn, place, p_item, p_loc, p_ret, item, &at);
            g_trap_tries[i]++;
            if (bar) { g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++;
                       logf_("bots: bot %d placed %s (funnel cut) at %.0f %.0f %.0f (%d placed)", i, bn, at.x, at.y, at.z, g_traps_placed[i]); return; }
        }
        /* a fork waits for round 2: closing it first left no coin for traps in the first round */
        if (strstr(bn, "Barricade") && !g_forks_done && g_bot_last_wave >= 1)
        {
            vec3 at; void *bar = place_fork_block(pawn, place, p_item, p_loc, p_ret, item, &at);
            g_trap_tries[i]++;
            if (bar) { g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++;
                       logf_("bots: bot %d placed %s (closing a fork) at %.0f %.0f %.0f (%d placed)", i, bn, at.x, at.y, at.z, g_traps_placed[i]); return; }
            int left = 0; for (int f = 0; f < g_nforks; f++) if (g_fork_state[f] != 2) left++;
            if (!left || g_nforks <= 0) { g_forks_done = 1; if (g_nforks > 0) logf_("bots: forks closed as far as the game allows"); }
            else return;
        }
        if (strstr(bn, "Barricade") && !g_maze_full)
        {
            vec3 at; void *bar = place_barricade(pawn, place, p_item, p_loc, p_ret, item, &at);
            g_trap_tries[i]++;
            if (bar) { g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++;
                       logf_("bots: bot %d placed %s (maze, %d in the maze) at %.0f %.0f %.0f (%d placed)", i, bn, g_maze_placed, at.x, at.y, at.z, g_traps_placed[i]); }
            return;   /* a miss is a wall reached, not a failure */
        }
        /* a barricade goes only in the zigzag or a fork, never on a trap spot (in a gap it closes
           the way: the minions break through) */
        if (strstr(bn, "Barricade")) return;
        /* the channel's lane first: floor traps where every minion walks */
        channel_setup();
        int role = strstr(bn, "Brimstone") || strstr(bn, "Fire") || strstr(bn, "Flame") || strstr(bn, "Lava") ? 0
                 : g_rb_val[i][ri] == 1 ? 1 : 2;
        for (vec3 cv; channel_floor_spot_role(&cv, role); )
        {
            uint8_t cq[96] = {0};
            *(void **)(cq + p_item) = item; *(vec3 *)(cq + p_loc) = cv;
            ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, cq, 0);
            g_trap_tries[i]++;
            if (*(void **)(cq + p_ret))
            {
                g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++;
                logf_("bots: bot %d placed %s (floor, in the channel) at %.0f %.0f %.0f (%d placed)", i, bn, cv.x, cv.y, cv.z, g_traps_placed[i]);
                return;
            }
        }
        /* the maze's spots are taken: grow the maze before spreading floor traps around it */
        if (g_ch_ok && maze_expand())
            for (vec3 cv; channel_floor_spot_role(&cv, role); )
            {
                uint8_t cq[96] = {0};
                *(void **)(cq + p_item) = item; *(vec3 *)(cq + p_loc) = cv;
                ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, cq, 0);
                g_trap_tries[i]++;
                if (*(void **)(cq + p_ret))
                {
                    g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++;
                    logf_("bots: bot %d placed %s (floor, in the channel) at %.0f %.0f %.0f (%d placed)", i, bn, cv.x, cv.y, cv.z, g_traps_placed[i]);
                    return;
                }
            }
        /* the floor is one big grid per area: use the route points within 1200 of the kill zone */
        static int fnext[8];
        for (int t = 0; t < 6; t++)
        {
            int k = -1;
            for (int n = 0; n < g_nspots; n++)
            {
                int c = (fnext[i] + n) % g_nspots;
                float dx = g_spots[c].x - g_kz.x, dy = g_spots[c].y - g_kz.y;
                if (dx * dx + dy * dy < (1200.f + g_kz_grow) * (1200.f + g_kz_grow) && fabsf(g_spots[c].z - g_kz.z) < 600.f) { k = c; break; }
            }
            vec3 v;
            if (k < 0)
            {
                /* no walked spot here yet: points on the route itself around the kill zone */
                static int rnext;
                if (g_nlanes <= 0 || rnext >= 60) break;
                int q = rnext++; float t0 = route_where(g_kz, 0, 0, 0, 0);
                float tt = t0 + 0.006f * ((q / 3) % 2 ? -(q / 6 + 1) : (q / 6)), dx, dy;
                v = route_point(0, tt, &dx, &dy);
                float side = 250.f * ((q % 3) - 1); v.x += -dy * side; v.y += dx * side; v.z -= 40.f;
            }
            else { fnext[i] = k + 1; v = g_spots[k]; v.z -= 40.f; }
            if (g_fm_n > 0 && near_cut(v)) continue;
            if (g_ch_ready)
            {
                float ex = v.x - g_kz.x, ey = v.y - g_kz.y, along = ex * g_kz_dx + ey * g_kz_dy, side = ex * -g_kz_dy + ey * g_kz_dx;
                float mlo, mhi;
                if (g_ch_ok ? (maze_span(&mlo, &mhi) ? along >= mlo - 600.f && along <= mhi + 600.f : fabsf(along) <= 1300.f)
                            : (fabsf(along) <= 1100.f && fabsf(side - g_ch_lane) > 300.f)) continue;   /* the barricades go there (now or later) */
            }
            uint8_t pp[96] = {0};
            *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = v;
            ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
            g_trap_tries[i]++;
            if (*(void **)(pp + p_ret))
            {
                char fn[64]; arch_name(item, fn, sizeof fn); if (!strcmp(fn, "-")) class_name(item, fn, sizeof fn);
                g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++;
                logf_("bots: bot %d placed %s (floor, kill zone) at %.0f %.0f %.0f (%d placed)", i, fn, v.x, v.y, v.z, g_traps_placed[i]);
                return;
            }
        }
        g_trap_fails[i][ri]++;
        if (g_trap_fails[i][ri] >= 3 && maze_expand()) g_trap_fails[i][ri] = 0;
        else if (g_trap_fails[i][ri] >= 3 && g_kz_grow < 1200.f) { g_kz_grow += 600.f; g_trap_fails[i][ri] = 0; logf_("bots: the kill zone floor is full, widening to %.0f", 1200.f + g_kz_grow); }
        return;
    }
    if (g_has_kz && surface && g_ngrids[surface] > 0)
    {
        vec3 at; void *trap = place_on_grid(pawn, place, p_item, p_loc, p_ret, item, surface, &at);
        g_trap_tries[i]++;
        char gn[64]; arch_name(item, gn, sizeof gn); if (!strcmp(gn, "-")) class_name(item, gn, sizeof gn);
        if (trap) { g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++;
                    logf_("bots: bot %d placed %s (%s grid) at %.0f %.0f %.0f (%d placed)", i, gn, surface == 0 ? "floor" : surface == 1 ? "wall" : "ceiling", at.x, at.y, at.z, g_traps_placed[i]); return; }
        g_trap_fails[i][ri]++;
        static int lgf; if (lgf++ < 10) logf_("bots: bot %d found no %s grid spot for %s near the kill zone", i, surface == 0 ? "floor" : surface == 1 ? "wall" : "ceiling", gn);
        if (g_ngrids[surface] > 0) return;
    }
    for (int t = 0; t < 3; t++)   /* a few spots per try: walls and ceilings don't fit floor nodes */
    {
        vec3 v0 = g_spots[g_spot_next[i]++ % g_nspots], v;
        if (surface != 0)
        {
            /* walls and ceilings: PlaceTrap checks each guess itself, so try a few around the point
               (out to the sides at wall height, or straight up) until one takes */
            static const float dirs[4][2] = { {1, 0}, {0, 1}, {-1, 0}, {0, -1} };
            void *placed = 0; vec3 at = v0;
            for (int g = 0; g < (surface == 2 ? 34 : 16) && !placed; g++)
            {
                vec3 c = v0;
                if (surface == 1) { const float *d = dirs[g & 3]; float r = 300.f + 230.f * (g >> 2); c.x += d[0] * r; c.y += d[1] * r; c.z += 120.f; }
                else c.z += 300.f + 60.f * g;
                uint8_t pp[96] = {0};
                *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = c;
                ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
                placed = *(void **)(pp + p_ret); at = c;
            }
            g_trap_tries[i]++;
            char in2[64]; arch_name(item, in2, sizeof in2); if (!strcmp(in2, "-")) class_name(item, in2, sizeof in2);
            if (placed) { g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++; logf_("bots: bot %d placed %s (%s) at %.0f %.0f %.0f (%d placed)", i, in2, surface == 1 ? "wall" : "ceiling", at.x, at.y, at.z, g_traps_placed[i]); return; }
            g_trap_fails[i][ri]++;
            continue;
        }
        v = v0; v.z -= 40.f;   /* floor: the route point itself */
        uint8_t pp[96] = {0};
        *(void **)(pp + p_item) = item; *(vec3 *)(pp + p_loc) = v;
        ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, place, pp, 0);
        g_trap_tries[i]++;
        void *trap = *(void **)(pp + p_ret);
        char in[64]; arch_name(item, in, sizeof in); if (!strcmp(in, "-")) class_name(item, in, sizeof in);
        if (!trap) g_trap_fails[i][ri]++;
        if (trap) { g_trap_fails[i][ri] = 0; g_type_placed[i][ri]++; g_traps_placed[i]++; logf_("bots: bot %d placed %s (%s) at %.0f %.0f %.0f (%d placed)", i, in, surface == 0 ? "floor" : surface == 1 ? "wall" : "ceiling", v.x, v.y, v.z, g_traps_placed[i]); return; }
        if (g_trap_tries[i] <= 12)
        {
            int coin = -1, afford = -1;
            void *gc = find_func(bot, L"GetCoinAmount"), *ca = find_func(pawn, L"CanAffordTrap");
            if (gc) { uint8_t q[32] = {0}; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(bot, gc, q, 0); int o = fn_parm_off(gc, L"ReturnValue"); if (o >= 0) coin = *(int32_t *)(q + o); }
            if (ca) { uint8_t q[32] = {0}; *(void **)q = item; ((process_event_t)(g_base + RVA_PROCESS_EVENT))(pawn, ca, q, 0); int o = fn_parm_off(ca, L"ReturnValue"); if (o >= 0) afford = *(uint32_t *)(q + o) & 1; }
            logf_("bots: bot %d could not place %s at %.0f %.0f %.0f (coin %d, can afford %d)", i, in, v.x, v.y, v.z, coin, afford);
        }
    }
}

/* ---- Peaks for achievements that count "at once": every second, each player's PassiveStacks (the
 * hero's passive: Hogarth's ANGRY!, Bloodspike's Bloodbath) and AncestorSoulCount (Oziel's souls); the
 * highest seen is written with the stats as PeakPassiveStacks / PeakAncestorSoulCount. */
static void *g_peak_gri;
static struct { void *pri; int stacks, souls, info[2], maxed, at_max[2], act; } g_peaks[24];
static int g_npeaks, g_off_pstacks = -2, g_off_souls = -2, g_off_pinfo = -2;

static void peaks_setup(void *gri)
{
    uint8_t *info = *(uint8_t **)((uint8_t *)gri + OFF_ACTOR_WORLDINFO);
    if (!info || info[OFF_WORLDINFO_NET_MODE] == 3) return;
    g_peak_gri = gri;
}

static ULONGLONG g_peaks_next;
static void peaks_check(void)
{
    ULONGLONG *nextp = &g_peaks_next;
    if (!g_peak_gri || g_stats_written) return;
    ULONGLONG now = GetTickCount64();
    if (now < *nextp) return;
    *nextp = now + 1000;
    int arr = find_prop(g_peak_gri, L"PRIArray");
    if (arr < 0) return;
    void **pris = *(void ***)((uint8_t *)g_peak_gri + arr);
    int n = *(int32_t *)((uint8_t *)g_peak_gri + arr + 8);
    for (int i = 0; pris && i < n && i < 64; i++)
    {
        void *pri = pris[i];
        if (!pri) continue;
        if (g_off_pstacks == -2) { g_off_pstacks = find_prop(pri, L"PassiveStacks"); g_off_souls = find_prop(pri, L"AncestorSoulCount"); g_off_pinfo = find_prop(pri, L"PassiveStackInfos"); }
        int st = g_off_pstacks > 0 ? *(int32_t *)((uint8_t *)pri + g_off_pstacks) : 0, so = g_off_souls > 0 ? *(int32_t *)((uint8_t *)pri + g_off_souls) : 0;
        int k = 0; while (k < g_npeaks && g_peaks[k].pri != pri) k++;
        if (k == g_npeaks) { if (g_npeaks >= 24) continue; g_peaks[k].pri = pri; g_peaks[k].stacks = 0; g_peaks[k].souls = 0; g_peaks[k].info[0] = g_peaks[k].info[1] = 0; g_peaks[k].maxed = 0; g_peaks[k].at_max[0] = g_peaks[k].at_max[1] = 0; g_peaks[k].act = 0; g_npeaks++; }
        /* PassiveStackInfos[2]: { TemplateHolder PassiveObject (8 bytes); int StackCount } */
        /* generic resources (Oziel's souls, Temper's rage) live on the hero (RPawn.GenericResources[2],
           GenericResourceCurrent[2] / GenericResourceMax[2]); the player info's copies stay 0 on servers */
        static int off_ppri = -2, off_gc = -2, off_gm = -2, off_gr = -2, named[24];
        void *hero = 0;
        for (int h = 0; h < 16 && !hero; h++)
        {
            wchar_t hn[32]; swprintf(hn, 32, L"RPawnPlayer_%d", h);
            void *pw = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, hn, 0);
            if (!pw) continue;
            if (off_ppri == -2) { off_ppri = find_prop(pw, L"PlayerReplicationInfo"); off_gc = find_prop(pw, L"GenericResourceCurrent"); off_gm = find_prop(pw, L"GenericResourceMax"); off_gr = find_prop(pw, L"GenericResources"); }
            if (off_ppri > 0 && *(void **)((uint8_t *)pw + off_ppri) == pri) hero = pw;
        }
        /* buffs that show a stack count on the HUD (Bloodspike's Bloodbath from his right click, which
           decays): PRI.ARIArray[] (RActionReplicationInfo) with mShowStackCount, ActionCount = the stacks */
        static int off_ari = -2, off_acnt = -2, off_ad = -2, logged_act;
        if (off_ari == -2) off_ari = find_prop(pri, L"ARIArray");
        TArray *aa = off_ari > 0 ? (TArray *)((uint8_t *)pri + off_ari) : 0;
        /* Each stack is its own entry (28 entries of SecondarySelfBuff_Bloodspike for 22 Bloodbath, give
           or take the other buffs), so the stacks are the copies of one buff: the biggest group by
           mActionData. Or a single entry's ActionCount, for buffs that count in place. */
        void *grp[32]; int gn[32], ng = 0;
        for (int q = 0; aa && q < aa->num && q < 64 && aa->data; q++)
        {
            void *ari = ((void **)aa->data)[q];
            if (!ari) continue;
            if (off_acnt == -2) { off_acnt = find_prop(ari, L"ActionCount"); off_ad = find_prop(ari, L"mActionData"); }
            void *ad = off_ad > 0 ? *(void **)((uint8_t *)ari + off_ad) : 0;
            int c = off_acnt > 0 ? *(int32_t *)((uint8_t *)ari + off_acnt) : 0;
            if (c > 1 && c < 100000 && c > g_peaks[k].act) g_peaks[k].act = c;
            if (!ad) continue;
            int g = 0; while (g < ng && grp[g] != ad) g++;
            if (g == ng) { if (ng >= 32) continue; grp[ng] = ad; gn[ng++] = 0; }
            gn[g]++;
        }
        for (int g = 0; g < ng; g++)
            if (gn[g] > 1 && gn[g] > g_peaks[k].act)
            {
                g_peaks[k].act = gn[g];
                char an[64]; obj_name(grp[g], an, sizeof an);
                if (logged_act++ < 40 && gn[g] % 5 == 0) logf_("peaks: %d stacks of %s", gn[g], an);
            }
        /* the hero's passive stacks (Bloodspike's Bloodbath, Hogarth's ANGRY!): RPawnPlayer.PassiveStacks
           and each of RPawnPlayer.Passives[].Stacks (RPlayerPassive) */
        static int off_hps = -2, off_hpl = -2, off_pst = -2;
        if (hero)
        {
            if (off_hps == -2) { off_hps = find_prop(hero, L"PassiveStacks"); off_hpl = find_prop(hero, L"Passives"); }
            int hs = off_hps > 0 ? *(int32_t *)((uint8_t *)hero + off_hps) : 0;
            if (hs > 0 && hs < 100000 && hs > st) st = hs;
            TArray *pl = off_hpl > 0 ? (TArray *)((uint8_t *)hero + off_hpl) : 0;
            for (int q = 0; pl && q < pl->num && q < 8 && pl->data; q++)
            {
                void *pa = ((void **)pl->data)[q];
                if (!pa) continue;
                if (off_pst == -2) off_pst = find_prop(pa, L"Stacks");
                int ps = off_pst > 0 ? *(int32_t *)((uint8_t *)pa + off_pst) : 0;
                if (ps > 0 && ps < 100000 && ps > st) st = ps;
            }
        }
        for (int q = 0; hero && q < 2 && off_gc > 0; q++)
        {
            float f = *(float *)((uint8_t *)hero + off_gc + q * 4);
            int c = f > 0 && f < 100000.f ? (int)(f + 0.5f) : 0;
            if (c > g_peaks[k].info[q]) g_peaks[k].info[q] = c;
            /* times the bar reached its maximum (Temper's max rage); again only after dropping below 90% */
            float mx = off_gm > 0 ? *(float *)((uint8_t *)hero + off_gm + q * 4) : 0;
            if (mx > 0 && mx < 100000.f)
            {
                if (!g_peaks[k].at_max[q] && f >= mx - 0.5f) { g_peaks[k].at_max[q] = 1; g_peaks[k].maxed++; }
                else if (g_peaks[k].at_max[q] && f < mx * 0.9f) g_peaks[k].at_max[q] = 0;
            }
        }
        if (hero && off_gr > 0 && !named[k] && (g_peaks[k].info[0] || g_peaks[k].info[1]))
        {
            named[k] = 1;
            char n[2][64] = { "-", "-" };
            for (int q = 0; q < 2; q++)
            {
                void *res = *(void **)((uint8_t *)hero + off_gr + q * 8);
                int on = res ? find_prop(res, L"ResourceName") : -1;
                if (on > 0) name_entry_text(*(int32_t *)((uint8_t *)res + on), n[q], sizeof n[q]);
            }
            char pn[64]; obj_name(pri, pn, sizeof pn);
            logf_("peaks: %s's hero resources are \"%s\" and \"%s\"", pn, n[0], n[1]);
        }
        if (st > 100000) st = 0;   /* not a stack count */
        if (so > 100000) so = 0;
        if (st > g_peaks[k].stacks) g_peaks[k].stacks = st;
        if (so > g_peaks[k].souls) g_peaks[k].souls = so;

    }
}

/* The game's own achievement counters: the server lists feattasks.* in each player's character
 * section, and RSingletonManager.TaskTracker keeps one RTaskActive per player and task (made in
 * the transient package, numbered from 0). GETALL prints the TaskProto struct empty, so each is
 * read here: "OMDU-TASK <PlayerIndex>|<task name> = <value>". RTaskInfo holds only TaskTemplate
 * (the feattasks RTask), so the template is the struct's first 8 bytes. */
static void tasks_write(void *glog)
{
    logf_t logf = (logf_t)(g_base + RVA_LOGF);
    int o_proto = -1, o_idx = -1, o_val = -1, n = 0, miss = 0;
    for (int k = 0; k < 2000 && miss < 50; k++)
    {
        wchar_t nm[32]; swprintf(nm, 32, L"RTaskActive_%d", k);
        void *t = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
        if (!t) { miss++; continue; }
        miss = 0;
        if (o_proto < 0) { o_proto = find_prop(t, L"TaskProto"); o_idx = find_prop(t, L"PlayerIndex"); o_val = find_prop(t, L"CurrentValue"); }
        if (o_proto < 0 || o_idx < 0 || o_val < 0) { logf_("tasks: RTaskActive fields not found"); return; }
        float v = *(float *)((uint8_t *)t + o_val);
        int pi = *(int32_t *)((uint8_t *)t + o_idx);
        char tn[96] = "-";
        safe_obj_name(*(uint64_t *)((uint8_t *)t + o_proto), tn, sizeof tn);
        if (v > 0.f) { wchar_t line[160]; swprintf(line, 160, L"OMDU-TASK %d|%hs = %.2f", pi, tn, v); logf(glog, L"%s", line); n++; }
    }
    logf_("tasks: %d achievement counters above 0 written", n);
}

static void peaks_write(void *glog)
{
    g_peaks_next = 0; peaks_check();   /* one last look as the match ends */
    logf_t logf = (logf_t)(g_base + RVA_LOGF);
    for (int k = 0; k < g_npeaks; k++)
    {
        char nm[64]; obj_name(g_peaks[k].pri, nm, sizeof nm);
        logf(glog, L"%d) RPlayerReplicationInfo PersistentLevel.%hs.PeakPassiveStacks = %d", k, nm, g_peaks[k].stacks);
        logf(glog, L"%d) RPlayerReplicationInfo PersistentLevel.%hs.PeakAncestorSoulCount = %d", k, nm, g_peaks[k].souls);
        logf(glog, L"%d) RPlayerReplicationInfo PersistentLevel.%hs.PeakGenericResource0 = %d", k, nm, g_peaks[k].info[0]);
        logf(glog, L"%d) RPlayerReplicationInfo PersistentLevel.%hs.PeakGenericResource1 = %d", k, nm, g_peaks[k].info[1]);
        logf(glog, L"%d) RPlayerReplicationInfo PersistentLevel.%hs.GenericResourceMaxed = %d", k, nm, g_peaks[k].maxed);
        logf(glog, L"%d) RPlayerReplicationInfo PersistentLevel.%hs.PeakBuffStacks = %d", k, nm, g_peaks[k].act);
        logf(glog, L"%d) RPlayerReplicationInfo PersistentLevel.%hs.PeakGenericResource = %d", k, nm, g_peaks[k].info[0] > g_peaks[k].info[1] ? g_peaks[k].info[0] : g_peaks[k].info[1]);
    }
}

/* Gabby's blink (and any hero's mobility skill with bEnforceWindUpOnClient off): the player's game
   moves the hero at once, without the 0.3 s wind-up. The match server waits out the wind-up unless it
   takes it off as "packet travel time"; when it doesn't (often the first blinks of a match), its move
   comes 0.3 s after the player's, the hero is held still through it (speed 0, travelled 0, the trace)
   and the player's game is put back: "teleports in place". With no wind-up on the server either, both
   move together, as in every blink that worked. */
static void mobility_fix(void)
{
    /* What really goes wrong (SpitfireGame.exe 0xe66420, the server taking a player's "intent"): it
       works out the packet's travel time as (its clock, a whole number of ms) minus (the player's time
       stamp, a float of the same clock). On one PC the true time is ~0 ms, and a float of a clock in the
       hundreds of millions of ms is only exact to 16 ms: the result comes out between -8 and +7 at
       random (the trace: -8 and -6 failed, 6, 7, 7 worked). Below zero, the server's move never starts
       (travelled 0): the hero is put back. Over the internet the true time (30+ ms) hid it. Here a
       negative time is made a small positive one while the skill is still winding up, before the move
       reads it. (Every hero's mobility skill: Gabby, Midnight, Temper.) */
    static int is_server = -1;
    if (is_server < 0) { const wchar_t *cl = GetCommandLineW(); is_server = wcsstr(cl, L" server ") || wcsstr(cl, L"\"server ") || wcsstr(cl, L"?listen") || wcsstr(cl, L"?Listen"); }
    if (!is_server) return;
    static void *skills[32]; static int nsk; static ULONGLONG next;
    ULONGLONG now = GetTickCount64();
    if (now >= next)
    {
        next = now + 1000; nsk = 0;
        for (int n = 0; n < 32; n++)
        {
            wchar_t nm[40]; swprintf(nm, 40, L"RMobilitySkill_%d", n);
            void *m = ((find_object_t)(g_base + RVA_STATIC_FIND_OBJECT))(0, (void *)-1, nm, 0);
            if (m) skills[nsk++] = m;
        }
    }
    static int o_st = -2, o_cw;
    for (int k = 0; k < nsk; k++)
    {
        uint8_t *m = (uint8_t *)skills[k];
        if (o_st == -2) { o_st = find_prop(m, L"SkillState"); o_cw = find_prop(m, L"CurrentWindUpDurationSeconds"); }
        if (!(*(uint32_t *)(m + 0x190) & 1)) continue;          /* no intent taken */
        if (o_st > 0 && m[o_st] != 0) continue;                  /* only while winding up, before the move reads it */
        float *dt = (float *)(m + 0x18c);
        if (*dt < 1.f)
        {
            static int said;
            if (said++ < 20) logf_("mobility: a player's move came in with travel time %.0f ms (clock rounding on one PC): set to 6, wind-up skipped", *dt);
            *dt = 6.f;
            /* and the wind-up the server started (a positive time skips it: the good blinks had
               -1.03 left; a wind-up run here put the server's move 0.3 s behind the player's) */
            if (o_cw > 0 && *(float *)(m + o_cw) > 0.f) *(float *)(m + o_cw) = -1.f;
        }
    }
}

/* FEngineLoop::Tick, once per frame on the game thread: runs the check above first. */
#define RVA_ENGINE_TICK_FN 0xd0c4f0
typedef void (*engine_tick_fn_t)(void *);
static engine_tick_fn_t g_tick_tramp;
static void hooked_engine_tick(void *loop)
{
    rift_hud_check();
    move_watch_check();
    mobility_fix();
    par_check();
    bots_check();
    bots_aim();
    peaks_check();
    g_tick_tramp(loop);
}
static void install_rift_hud_watch(void)
{
    static const uint8_t head[18] = { 0x40,0x55,0x53,0x56,0x57,0x41,0x54,0x41,0x55,0x41,0x56,0x41,0x57,0x48,0x8d,0x6c,0x24,0xe1 };
    uint8_t *fn = (uint8_t *)(g_base + RVA_ENGINE_TICK_FN);
    if (memcmp(fn, head, sizeof head)) { logf_("HUD rift points watch: unexpected code, not installed"); return; }
    uint8_t *t = VirtualAlloc(NULL, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!t) return;
    memcpy(t, head, sizeof head);                       /* the 18 relocatable bytes, then back */
    uint8_t back[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t to = (uint64_t)(uintptr_t)(fn + sizeof head);
    memcpy(back + 6, &to, 8);
    memcpy(t + sizeof head, back, sizeof back);
    FlushInstructionCache(GetCurrentProcess(), t, 64);
    g_tick_tramp = (engine_tick_fn_t)t;
    uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t me = (uint64_t)(uintptr_t)&hooked_engine_tick;
    memcpy(j + 6, &me, 8);
    logf_("HUD rift points watch %s", write_code((uintptr_t)fn, j, sizeof j) ? "installed" : "FAILED");
}

static void gri_set_ending_wave(void *self, int value)
{
    void **vt = *(void ***)self;
    set_ending_t orig = 0;
    for (int i = 0; i < g_ending_nvts; i++) if (g_ending_vts[i].vt == vt) orig = g_ending_vts[i].orig;
    if (orig) orig(self, value);
    chaos_setup(self);
    preload_packages(self);
    par_setup(self);
    kills_setup(self);
    bots_setup(self);
    peaks_setup(self);
    sabotage_setup(self);
    uint8_t *info = *(uint8_t **)((uint8_t *)self + OFF_ACTOR_WORLDINFO);
    if (info && info[OFF_WORLDINFO_NET_MODE] != 0)
    {
        uint64_t name = 0;
        ((fname_ctor_t)(g_base + RVA_FNAME_CTOR))(&name, L"GameEndingWave", 1, 1);
        ((replicated_event_t)vt[VT_REPLICATED_EVENT])(self, name, 0);
        logf_("final wave %d: HUD told", value);
        rift_hud_watch(self);
    }
}

static void hooked_exec_set_ending_wave(void *self, void *stack, void *result)
{
    void **vt = *(void ***)self;
    int known = 0;
    for (int i = 0; i < g_ending_nvts; i++) if (g_ending_vts[i].vt == vt) known = 1;
    if (!known && g_ending_nvts < 8)
    {
        set_ending_t orig = (set_ending_t)vt[VT_SET_GAME_ENDING_WAVE];
        void *mine = (void *)&gri_set_ending_wave;
        if (orig != (set_ending_t)mine && write_code((uintptr_t)&vt[VT_SET_GAME_ENDING_WAVE], &mine, sizeof mine))
        {
            g_ending_vts[g_ending_nvts].vt = vt; g_ending_vts[g_ending_nvts].orig = orig; g_ending_nvts++;
            logf_("final wave fix: hooked GRI vtable %p", (void *)vt);
        }
    }
    ((exec_fn_t)g_ending_tramp)(self, stack, result);
}

static void install_ending_wave_fix(void)
{
    static const uint8_t head[14] = { 0x48, 0x89, 0x5C, 0x24, 0x10, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0x42, 0x24 };
    uint8_t *fn = (uint8_t *)(g_base + RVA_EXEC_SET_GAME_ENDING_WAVE);
    if (memcmp(fn, head, sizeof head)) { logf_("final wave fix: unexpected code, not installed"); return; }
    g_ending_tramp = VirtualAlloc(NULL, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!g_ending_tramp) { logf_("final wave fix: no memory"); return; }
    memcpy(g_ending_tramp, head, sizeof head);
    uint8_t back[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t ret = (uint64_t)(uintptr_t)(fn + sizeof head);
    memcpy(back + 6, &ret, 8);
    memcpy(g_ending_tramp + sizeof head, back, sizeof back);
    uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t t = (uint64_t)(uintptr_t)&hooked_exec_set_ending_wave;
    memcpy(j + 6, &t, 8);
    logf_("final wave fix %s", write_code((uintptr_t)fn, j, sizeof j) ? "installed" : "FAILED");
}

/* ---- Dedicated server loop (for Sabotage's second team).
 * In this retail build UServerCommandlet::Main is a stub that asks the engine to quit, so
 * "SpitfireGame.exe server <map>" loads the map and exits. The full FEngineLoop::Tick is still in
 * the exe; this loop calls it 30 times a second until the engine asks to quit (after a played match
 * it keeps going 12 more seconds so players see the results). Addresses and the frame-pacing detail
 * found by DK's OMDUWorld (GPLv3). */
#define RVA_SERVER_COMMANDLET_MAIN 0x4a2750
#define RVA_ENGINE_LOOP_TICK       0xd0c4f0
#define RVA_ENGINE_LOOP            0x2697f70
#define RVA_G_IS_RUNNING           0x2530678
#define RVA_G_IS_REQUESTING_EXIT   0x253069c
#define RVA_FRAME_PACING_ENABLED   0x2450118
#define RVA_FRAME_PACING_YIELD     0x245011c
typedef void (*engine_tick_t)(void *loop);

static int dedicated_main(void *commandlet, void *params)
{
    (void)commandlet; (void)params;
    volatile uint32_t *running = (uint32_t *)(g_base + RVA_G_IS_RUNNING);
    volatile uint32_t *exiting = (uint32_t *)(g_base + RVA_G_IS_REQUESTING_EXIT);
    uint32_t *pacing = (uint32_t *)(g_base + RVA_FRAME_PACING_ENABLED);
    uint32_t *yield = (uint32_t *)(g_base + RVA_FRAME_PACING_YIELD);
    uint32_t saved_pacing = *pacing, saved_yield = *yield;
    *pacing = 0; *yield = 0;                  /* this loop sets the pace, not the engine's own wait */
    timeBeginPeriod(1);
    *exiting = 0; *running = 1;
    logf_("dedicated server loop started");
    LARGE_INTEGER freq, now, next; QueryPerformanceFrequency(&freq); QueryPerformanceCounter(&next);
    const LONGLONG period = freq.QuadPart / 30;
    uint64_t ticks = 0; LONGLONG hold_until = 0;
    for (;;)
    {
        if (!*running) break;
        /* Sabotage's second server never asks to quit by itself. Once its match is over and its
           stats are in the log, close it cleanly a few seconds later (this also finishes writing
           the log), so the launcher can report the result straight away: the Dashboard gives up
           on a match whose game has been gone for 15 s without results. */
        if (g_stats_written && !hold_until)
        {
            QueryPerformanceCounter(&now);
            hold_until = now.QuadPart + 5 * freq.QuadPart;
            logf_("dedicated server: match over (stats written), closing in 5 s");
        }
        if (g_stats_written && hold_until)
        {
            QueryPerformanceCounter(&now);
            if (now.QuadPart >= hold_until)
            {
                /* The engine's own shutdown crashes in this set-up (and the Dashboard then shows
                   "Something Broke" for the crash report), so write out the log and end the process
                   directly, as the launcher used to. */
                glog_flush();
                logf_("dedicated server: log written, closing");
                Sleep(300);
                TerminateProcess(GetCurrentProcess(), 0);
            }
        }
        if (*exiting)
        {
            QueryPerformanceCounter(&now);
            if (ticks < 600) { logf_("dedicated server: quit requested at start-up (tick %llu)", (unsigned long long)ticks); break; }
            if (!hold_until) { hold_until = now.QuadPart + 12 * freq.QuadPart; logf_("dedicated server: match over, closing in 12 s"); }
            if (now.QuadPart >= hold_until) break;
            *exiting = 0;
        }
        next.QuadPart += period;
        QueryPerformanceCounter(&now);
        if (now.QuadPart < next.QuadPart) Sleep((DWORD)((next.QuadPart - now.QuadPart) * 1000 / freq.QuadPart));
        else next = now;
        ((engine_tick_t)(g_base + RVA_ENGINE_LOOP_TICK))((void *)(g_base + RVA_ENGINE_LOOP));
        if (++ticks <= 3 || ticks % 1800 == 0) logf_("dedicated server: tick %llu", (unsigned long long)ticks);
        /* The game writes its log in 4 KB blocks; write it out every 2 s so the log is current
           (the OMDU server reads it) and nothing is lost if the server is closed. */
        if (ticks % 60 == 0) glog_flush();
    }
    *running = 0;
    *pacing = saved_pacing; *yield = saved_yield;
    timeEndPeriod(1);
    logf_("dedicated server loop ended after %llu ticks", (unsigned long long)ticks);
    return 0;
}

static void install_dedicated_loop(void)
{
    /* the stub: mov [GIsRequestingExit],1; mov [GIsRunning],0; xor eax,eax; ret */
    static const uint8_t stub[] = { 0xC7, 0x05, 0x42, 0xDF, 0x08, 0x02, 0x01, 0x00, 0x00, 0x00, 0xC7, 0x05, 0x14, 0xDF, 0x08, 0x02, 0x00, 0x00, 0x00, 0x00, 0x33, 0xC0, 0xC3 };
    uint8_t *fn = (uint8_t *)(g_base + RVA_SERVER_COMMANDLET_MAIN);
    if (memcmp(fn, stub, sizeof stub)) { logf_("dedicated server loop: unexpected code, not installed"); return; }
    uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t t = (uint64_t)(uintptr_t)&dedicated_main;
    memcpy(j + 6, &t, 8);
    logf_("dedicated server loop %s", write_code((uintptr_t)fn, j, sizeof j) ? "installed" : "FAILED");
}

/* ---- Sabotage: a wave without card information.
 * RCrossServerDataManager.NotifyWaveLaunched(consumableID) marks one of the 6 dealt cards as
 * launched (arrays at +0x5a6 and +0x8b90 of the link object). The scripts pass 255 when a wave
 * carries no card information, and the native uses it as an index unchecked, writing past the
 * object and crashing the server (seen when a Sabotage minion card reached the other team).
 * Same code, with the range check the game's other uses of these arrays have. */
#define RVA_CSDM_WAVE_LAUNCHED 0xdb05c0
static void csdm_wave_launched(uint8_t *self, int index)
{
    if ((unsigned)index >= 6) { logf_("sabotage: wave launched with card %d (no card), ignored", index); return; }
    uint32_t *flags = (uint32_t *)(self + (size_t)index * 40 + 0x8b90);
    *flags = (*flags & ~2u) | 1u;
    self[0x5a6 + index] = 2;
}

static void install_csdm_wave_guard(void)
{
    static const uint8_t orig[] = { 0x4c,0x63,0xc2,0x4b,0x8d,0x14,0x80,0x8b,0x84,0xd1,0x90,0x8b,0x00,0x00,0x83,0xe0,0xfd,
                                    0x83,0xc8,0x01,0x89,0x84,0xd1,0x90,0x8b,0x00,0x00,0x41,0xc6,0x84,0x08,0xa6,0x05,0x00,0x00,0x02,0xc3 };
    uint8_t *fn = (uint8_t *)(g_base + RVA_CSDM_WAVE_LAUNCHED);
    if (memcmp(fn, orig, sizeof orig)) { logf_("sabotage wave guard: unexpected code, not installed"); return; }
    uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
    uint64_t t = (uint64_t)(uintptr_t)&csdm_wave_launched;
    memcpy(j + 6, &t, 8);
    if (!write_code((uintptr_t)fn, j, sizeof j)) logf_("sabotage wave guard: FAILED");
}

/* ---- Sabotage: an event for a player the game can't find.
 * While handling the other team's events, the game looks up the player an event belongs to
 * (a slot filled by RegisterNewPlayer, then that player's controller) and reads a value at +0x27c
 * of the result without checking it. When there is no such player (seen when a Sabotage wave
 * reached the host), that read crashed the host. The code after it already handles "nobody"
 * (it falls back to a default name), so we only add the missing check. */
#define RVA_CSDM_EVENT_PLAYER 0xdc1e57   /* mov rcx,[r13+27Ch] ; call FindByName-like helper */
#define RVA_CSDM_EVENT_HELPER 0xe642e0
typedef void *(*helper_fn)(void *);
static void *csdm_event_player(uint8_t *player)
{
    static int told;
    if (!player)
    {
        if (!told++) logf_("sabotage: event for a player that isn't in this game, skipped (no crash)");
        return NULL;
    }
    return ((helper_fn)(g_base + RVA_CSDM_EVENT_HELPER))(*(void **)(player + 0x27c));
}

/* Memory for a jump stub within reach of a 32-bit call from the game. */
static uint8_t *alloc_near(uintptr_t target, size_t size)
{
    SYSTEM_INFO si; GetSystemInfo(&si);
    uintptr_t g = si.dwAllocationGranularity;
    for (uintptr_t d = g; d < 0x70000000; d += g)
    {
        for (int sgn = -1; sgn <= 1; sgn += 2)
        {
            uintptr_t at = sgn < 0 ? (target > d ? (target - d) & ~(g - 1) : 0) : (target + d) & ~(g - 1);
            if (!at) continue;
            void *p = VirtualAlloc((void *)at, size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (p) return p;
        }
    }
    return NULL;
}

static void install_csdm_event_guard(void)
{
    static const uint8_t orig[] = { 0x49,0x8b,0x8d,0x7c,0x02,0x00,0x00, 0xe8 };
    uint8_t *site = (uint8_t *)(g_base + RVA_CSDM_EVENT_PLAYER);
    int32_t rel = *(int32_t *)(site + 8);
    if (memcmp(site, orig, sizeof orig) || (uintptr_t)(site + 12 + rel) != g_base + RVA_CSDM_EVENT_HELPER)
    { logf_("sabotage event guard: unexpected code, not installed"); return; }
    uint8_t *stub = alloc_near((uintptr_t)site, 64);
    if (!stub) { logf_("sabotage event guard: no memory near the game, not installed"); return; }
    /* stub: mov rcx, r13 ; mov rax, csdm_event_player ; jmp rax   (returns to the call site's next byte) */
    uint8_t sc[] = { 0x4c,0x89,0xe9, 0x48,0xb8, 0,0,0,0,0,0,0,0, 0xff,0xe0 };
    uint64_t f = (uint64_t)(uintptr_t)&csdm_event_player;
    memcpy(sc + 5, &f, 8);
    memcpy(stub, sc, sizeof sc);
    FlushInstructionCache(GetCurrentProcess(), stub, sizeof sc);
    /* site: call stub ; 7 x nop  -> carries on at site+12 with rax = result, as before */
    uint8_t j[12] = { 0xe8 };
    int32_t r2 = (int32_t)((intptr_t)stub - (intptr_t)(site + 5));
    memcpy(j + 1, &r2, 4);
    memset(j + 5, 0x90, 7);
    logf_("sabotage event guard %s", write_code((uintptr_t)site, j, sizeof j) ? "installed" : "FAILED");
}

/* The same event handler looks the player up from a player number sent by the other team's game,
 * without checking the number is 0-2 or that the slot is filled. Done here with those checks; a
 * missing player gives NULL, which the guards above and below turn into "nobody". */
#define RVA_CSDM_EVENT_LOOKUP 0xdc1e30
#define RVA_CAST_PLAYER       0xd19500
#define RVA_CSDM_EVENT_PLAYER2 0xdc200f  /* mov rcx,[r13+288h] ; call Cast */
#define RVA_CAST_2            0xd19490
typedef void *(*vfn_t)(void *);
static void *csdm_event_lookup(uint8_t *link, int64_t idx)
{
    static int told;
    void *slot = (idx >= 0 && idx <= 2) ? *(void **)(link + OFF_CDM_PLAYER_SLOTS + idx * 8) : NULL;
    if (!slot)
    {
        if (told++ < 5) logf_("sabotage: event for player number %lld, %s", (long long)idx,
                              (idx >= 0 && idx <= 2) ? "nobody registered there" : "not a valid player number");
        return NULL;
    }
    void *ctl = ((vfn_t)(*(void ***)slot)[0x820 / 8])(slot);
    return ((helper_fn)(g_base + RVA_CAST_PLAYER))(ctl);
}
static void *csdm_event_player2(uint8_t *player)
{
    return player ? ((helper_fn)(g_base + RVA_CAST_2))(*(void **)(player + 0x288)) : NULL;
}

/* Stub: rcx/rdx from the given registers, then a tail jump to a C function. */
static uint8_t *make_stub(uintptr_t site, const uint8_t *movs, size_t n, void *fn)
{
    uint8_t *stub = alloc_near(site, 64);
    if (!stub) return NULL;
    memcpy(stub, movs, n);
    stub[n] = 0x48; stub[n + 1] = 0xb8;
    uint64_t f = (uint64_t)(uintptr_t)fn; memcpy(stub + n + 2, &f, 8);
    stub[n + 10] = 0xff; stub[n + 11] = 0xe0;
    FlushInstructionCache(GetCurrentProcess(), stub, n + 12);
    return stub;
}
static int call_to(uint8_t *site, uint8_t *stub, const uint8_t *after, size_t n_after, size_t total)
{
    uint8_t j[64];
    j[0] = 0xe8;
    int32_t r = (int32_t)((intptr_t)stub - (intptr_t)(site + 5));
    memcpy(j + 1, &r, 4);
    memcpy(j + 5, after, n_after);
    memset(j + 5 + n_after, 0x90, total - 5 - n_after);
    return write_code((uintptr_t)site, j, total);
}

static void install_csdm_lookup_guards(void)
{
    static const uint8_t o1[] = { 0x4a,0x83,0xbc,0xde,0x38,0x01,0x00,0x00,0x00,0x74,0x1c,0x4a,0x8b,0x8c,0xde,0x38,0x01,0x00,0x00,
        0x48,0x8b,0x01,0xff,0x90,0x20,0x08,0x00,0x00,0x48,0x8b,0xc8,0xe8,0xac,0x76,0xf5,0xff,0x4c,0x8b,0xe8 };
    static const uint8_t o2[] = { 0x49,0x8b,0x8d,0x88,0x02,0x00,0x00,0xe8,0x75,0x74,0xf5,0xff };
    uint8_t *s1 = (uint8_t *)(g_base + RVA_CSDM_EVENT_LOOKUP), *s2 = (uint8_t *)(g_base + RVA_CSDM_EVENT_PLAYER2);
    if (memcmp(s1, o1, sizeof o1) || memcmp(s2, o2, sizeof o2)) { logf_("sabotage lookup guards: unexpected code, not installed"); return; }
    static const uint8_t m1[] = { 0x48,0x89,0xf1, 0x4c,0x89,0xda };   /* mov rcx,rsi ; mov rdx,r11 */
    static const uint8_t m2[] = { 0x4c,0x89,0xe9 };                   /* mov rcx,r13 */
    static const uint8_t setr13[] = { 0x49,0x89,0xc5 };               /* mov r13,rax */
    uint8_t *t1 = make_stub((uintptr_t)s1, m1, sizeof m1, (void *)&csdm_event_lookup);
    uint8_t *t2 = make_stub((uintptr_t)s2, m2, sizeof m2, (void *)&csdm_event_player2);
    if (!t1 || !t2) { logf_("sabotage lookup guards: no memory near the game, not installed"); return; }
    int ok = call_to(s1, t1, setr13, sizeof setr13, sizeof o1) && call_to(s2, t2, NULL, 0, sizeof o2);
    logf_("sabotage lookup guards %s", ok ? "installed" : "FAILED");
}

/* ---- Sabotage: the other team's rift points on the host's HUD.
 * RGameReplicationInfo::UpdateMirroredHeadToHeadValues sets mRemoteRiftPoints and then tells the
 * HUD (ReplicatedEvent 'mRemoteRiftPoints') only when the game runs without networking (NetMode 0).
 * On the original servers every player was a network client and got the event by replication; the
 * host here plays on a listen server (NetMode 2), so its HUD never showed the other team's rift
 * points. Tell the HUD on every net mode except a dedicated server (1), which has none:
 *   cmp byte [rax+638h],0 ; jne skip   ->   cmp byte [rax+638h],1 ; je skip */
#define RVA_GRI_REMOTE_RIFT_EVENT 0xe9d687
static void install_remote_rift_hud(void)
{
    static const uint8_t orig[] = { 0x80, 0xb8, 0x38, 0x06, 0x00, 0x00, 0x00, 0x75, 0x30 };
    static const uint8_t mine[] = { 0x80, 0xb8, 0x38, 0x06, 0x00, 0x00, 0x01, 0x74, 0x30 };
    uint8_t *at = (uint8_t *)(g_base + RVA_GRI_REMOTE_RIFT_EVENT);
    if (memcmp(at, orig, sizeof orig)) { logf_("sabotage HUD rift points: unexpected code, not installed"); return; }
    logf_("sabotage HUD rift points %s", write_code((uintptr_t)at, mine, sizeof mine) ? "installed" : "FAILED");
}

/* The Sabotage test window (started with -omduclient) looks just like the host's game, so its
 * title says which one it is. */
/* The game window's title shows the OMDU Revival version, so a player can check at a glance that the
   game and the server (/version in chat) are on the same release. Raise with each release, with the
   server's BuildInfo.Version. */
#define OMDU_VERSION L"0.4.11"
static int g_title_test;   /* the second game window of a Sabotage test */
static BOOL CALLBACK title_one(HWND w, LPARAM lp)
{
    DWORD pid = 0; GetWindowThreadProcessId(w, &pid);
    if (pid == GetCurrentProcessId() && IsWindowVisible(w) && !GetWindow(w, GW_OWNER))
    {
        SetWindowTextW(w, g_title_test ? L"Orcs Must Die! Unchained - TEAM 2 (Sabotage test window) - OMDU Revival " OMDU_VERSION
                                       : L"Orcs Must Die! Unchained - OMDU Revival " OMDU_VERSION);
        *(int *)lp = 1;
    }
    return TRUE;
}
static DWORD WINAPI title_thread(LPVOID unused)
{
    (void)unused;
    for (int i = 0; i < 600; i++)   /* the game may set its own title after creating the window: keep at it for a while */
    {
        int found = 0;
        EnumWindows(title_one, (LPARAM)&found);
        Sleep(found ? 2000 : 500);
    }
    return 0;
}

static void install(void)
{
    g_base = (uintptr_t)GetModuleHandleW(NULL);

    /* Only patch the build we know: check the first bytes at both addresses. */
    static const uint8_t listen_stub[] = { 0x48, 0x83, 0xEC, 0x28, 0x48, 0x8B, 0xCA, 0xE8 };   /* sub rsp,28h; mov rcx,rdx; call */
    static const uint8_t guid_check[] = { 0x48, 0x8B, 0xC4, 0x55, 0x48, 0x8B, 0xEC };         /* mov rax,rsp; push rbp; mov rbp,rsp */
    uint8_t *listen = (uint8_t *)(g_base + RVA_UWORLD_LISTEN);
    uint8_t *guid = (uint8_t *)(g_base + RVA_IS_PLAYER_GUID_VALID);
    if (memcmp(listen, listen_stub, sizeof listen_stub) || memcmp(guid, guid_check, sizeof guid_check))
    {
        logf_("unknown game build (code at the hook addresses differs), nothing patched");
        return;
    }

    static const uint8_t ret_true[] = { 0xB0, 0x01, 0xC3 };   /* mov al,1; ret */
    uint8_t jmp[14] = { 0xFF, 0x25, 0, 0, 0, 0 };            /* jmp [rip+0]; dq target */
    uint64_t target = (uint64_t)(uintptr_t)&hooked_listen;
    memcpy(jmp + 6, &target, 8);
    int a = write_code((uintptr_t)guid, ret_true, sizeof ret_true);
    int b = write_code((uintptr_t)listen, jmp, sizeof jmp);   /* the stub plus its int3 padding is 32 bytes */
    logf_("hooks installed (base %p): player GUID check %s, UWorld::Listen %s",
          (void *)g_base, a ? "ok" : "FAILED", b ? "ok" : "FAILED");

    /* End-of-match stats, only if the function is exactly what we expect. */
    static const uint8_t flush_code[] = { 0x4C, 0x8B, 0x05, 0xC1, 0x2E, 0xFD, 0x01, 0x48, 0x8D, 0x0D, 0x22, 0xF2, 0xFB, 0x01, 0xBA, 0x01, 0x00, 0x00, 0x00 };
    static const uint8_t exec_code[] = { 0x40, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57 };
    uint8_t *flush = (uint8_t *)(g_base + RVA_FLUSH_NETWORK_LOG);
    if (memcmp(flush, flush_code, sizeof flush_code) || memcmp((void *)(g_base + RVA_STATIC_EXEC), exec_code, sizeof exec_code))
        logf_("stats hook: unexpected code, not installed");
    else
    {
        uint8_t j[14] = { 0xFF, 0x25, 0, 0, 0, 0 };
        uint64_t t = (uint64_t)(uintptr_t)&hooked_flush_network_log;
        memcpy(j + 6, &t, 8);
        logf_("stats hook %s", write_code((uintptr_t)flush, j, sizeof j) ? "installed" : "FAILED");
        install_spaz_fix();
        install_dying_hook();
        install_ending_wave_fix();
        install_chaos_spawn_hook();
    }
    sabotage_local_names();
    install_csdm_wave_guard();
    install_csdm_event_guard();
    install_csdm_lookup_guards();
    install_remote_rift_hud();
    install_rift_hud_watch();
    if (wcsstr(GetCommandLineW(), L" server ")) install_dedicated_loop();
}

static void CALLBACK apc_init(ULONG_PTR arg) { (void)arg; install(); }

BOOL WINAPI DllMain(HINSTANCE dll, DWORD reason, LPVOID reserved)
{
    (void)dll; (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
    {
        char exe[MAX_PATH];
        GetModuleFileNameA(NULL, exe, MAX_PATH);
        char *slash = strrchr(exe, '\\');
        if (slash) *slash = 0;
        snprintf(g_log, sizeof g_log, "%s\\omdu_hook.txt", exe);
        snprintf(g_chaos_file, sizeof g_chaos_file, "%s\\omdu_chaos.txt", exe);
        snprintf(g_sab_file, sizeof g_sab_file, "%s\\omdu_sabotage.txt", exe);
        {
            const wchar_t *pp = wcsstr(GetCommandLineW(), L"-port=");
            snprintf(g_botwaves_file, sizeof g_botwaves_file, "%s\\omdu_botwaves_%d.txt", exe, pp ? _wtoi(pp + 6) : 7777);
        }
        snprintf(g_preload_file, sizeof g_preload_file, "%s\\omdu_preload.txt", exe);
        snprintf(g_par_file, sizeof g_par_file, "%s\\omdu_par.txt", exe);
        /* A dedicated server (Sabotage's second team) logs to its own file. */
        if (wcsstr(GetCommandLineW(), L" server "))
        {
            snprintf(g_log, sizeof g_log, "%s\\omdu_hook_server.txt", exe);
            const wchar_t *pp = wcsstr(GetCommandLineW(), L"-port=");
            g_log_port = pp ? _wtoi(pp + 6) : 0;
        }
        else
        {
            if (wcsstr(GetCommandLineW(), L" -omduclient")) { snprintf(g_log, sizeof g_log, "%s\\omdu_hook_client.txt", exe); g_title_test = 1; }
            CloseHandle(CreateThread(NULL, 0, title_thread, NULL, 0, NULL));   /* the version in the window title */
        }
        /* Keep logs from growing forever: past 2 MB the old one becomes <log>.old and a new one starts. */
        {
            WIN32_FILE_ATTRIBUTE_DATA fa;
            if (GetFileAttributesExA(g_log, GetFileExInfoStandard, &fa) && (fa.nFileSizeHigh || fa.nFileSizeLow > 2u * 1024 * 1024))
            {
                char old[MAX_PATH + 8]; snprintf(old, sizeof old, "%s.old", g_log);
                MoveFileExA(g_log, old, MOVEFILE_REPLACE_EXISTING);
            }
        }
        /* Like the original: run once the main thread is idle, after the exe is fully loaded. */
        QueueUserAPC(apc_init, GetCurrentThread(), 0);
    }
    return TRUE;
}
