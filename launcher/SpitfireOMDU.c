/*
 * SpitfireOMDU.exe - sits next to SpitfireGame.exe in Binaries\Win64 (and Win32).
 *
 * The patched Dashboard starts this instead of SpitfireGame.exe. For a match it is started as
 *     SpitfireOMDU.exe 127.0.0.1:7777?PlayerGUID=<key> -seekfreeloadingpcconsole -writepid ...
 * i.e. "connect to a match server". There is no match server any more, so the first token is
 * replaced with the URL the OMDU server wrote to Binaries\omdu_launch.txt (for example
 *     PvE_Baths.umap?PlayerGUID=OMDU
 * which makes the game host the map itself with the loadout from DefaultCharacterData.ini).
 * Everything else on the command line is kept. Any other launch (tutorials) is passed through
 * unchanged. When the game exits, the OMDU server is told so it can close the lobby, together
 * with the result (win / loss / unknown) read from the game's Launch.log.
 *
 * Settings: both installs share Documents\My Games\...\Config\Spitfire*.ini. The game rebuilds
 * those (losing your settings) whenever the Default/Base ini timestamps differ from the ones it
 * saw last, so before a match the match install's ini timestamps are set to this install's.
 *
 * Log: Binaries\omdu_launcher.log
 */
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <wchar.h>
#include <stdio.h>
#include <stdlib.h>
#include <ctype.h>
#include <shlobj.h>
#include "upk_unpack.h"

static wchar_t g_logPath[MAX_PATH];
static wchar_t g_secondArgs[4096];   /* Sabotage: arguments for the other team's server */

static void logw(const wchar_t *fmt, ...)
{
    FILE *f = _wfopen(g_logPath, L"a, ccs=UTF-8");
    if (!f) return;
    SYSTEMTIME t; GetLocalTime(&t);
    fwprintf(f, L"%04d-%02d-%02d %02d:%02d:%02d  ", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
    va_list a; va_start(a, fmt); vfwprintf(f, fmt, a); va_end(a);
    fwprintf(f, L"\n");
    fclose(f);
}

/* Pointer to the first argument after the program name in a Windows command line. */
static const wchar_t *skip_program(const wchar_t *cmd)
{
    if (*cmd == L'"') { cmd++; while (*cmd && *cmd != L'"') cmd++; if (*cmd) cmd++; }
    else while (*cmd && *cmd != L' ' && *cmd != L'\t') cmd++;
    while (*cmd == L' ' || *cmd == L'\t') cmd++;
    return cmd;
}

/* "1.2.3.4:5678?..." -> it is a connect-to-server URL */
static int is_connect_url(const wchar_t *tok, size_t len)
{
    size_t i = 0; int dots = 0;
    for (; i < len && (iswdigit(tok[i]) || tok[i] == L'.'); i++) if (tok[i] == L'.') dots++;
    return dots == 3 && i < len && tok[i] == L':';
}

/* The OMDU server's address: ServerIPAddr from the Dashboard's DashboardConfig.xml in this install
   (127.0.0.1 when you run the server yourself; when you joined a friend's server, their
   address or a name for it). Read once at start-up into g_server. */
static unsigned long g_server = 0x7F000001;   /* host byte order */
static void read_server_address(const wchar_t *root)
{
    wchar_t path[MAX_PATH];
    swprintf(path, MAX_PATH, L"%ls\\Dashboard\\Bin\\SpitfireDashboard_Data\\Resources\\DashboardConfig.xml", root);
    FILE *f = _wfopen(path, L"rb");
    if (!f) return;
    static char xml[65536];
    size_t n = fread(xml, 1, sizeof xml - 1, f);
    fclose(f);
    xml[n] = 0;
    const char *t = strstr(xml, "<ServerIPAddr>");
    if (!t) return;
    unsigned a, b, c, d;
    char tail;
    const char *e = strstr(t + 14, "</ServerIPAddr>");
    if (sscanf(t + 14, "%u.%u.%u.%u%c", &a, &b, &c, &d, &tail) == 5 && tail == '<' && a < 256 && b < 256 && c < 256 && d < 256)
        g_server = (a << 24) | (b << 16) | (c << 8) | d;
    else if (e && e - (t + 14) > 0 && e - (t + 14) < 254)
    {
        /* A name (a dynamic-DNS name, say), as the Dashboard also accepts: look it up. */
        char host[256];
        snprintf(host, sizeof host, "%.*s", (int)(e - (t + 14)), t + 14);
        WSADATA wsa;
        if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return;
        struct addrinfo hints = { 0 }, *res = NULL;
        hints.ai_family = AF_INET;
        hints.ai_socktype = SOCK_STREAM;
        if (getaddrinfo(host, NULL, &hints, &res) == 0 && res)
        {
            g_server = ntohl(((struct sockaddr_in *)res->ai_addr)->sin_addr.s_addr);
            freeaddrinfo(res);
        }
        WSACleanup();
    }
}

/* Sends "GET <path>" to the OMDU server's status port. */
static int http_get(const char *path)
{
    WSADATA wsa;
    int ok = 0;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return 0;
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s != INVALID_SOCKET)
    {
        struct sockaddr_in addr = {0};
        addr.sin_family = AF_INET;
        addr.sin_port = htons(8302);
        addr.sin_addr.s_addr = htonl(g_server);
        DWORD timeout = 3000;
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char *)&timeout, sizeof timeout);
        setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, (const char *)&timeout, sizeof timeout);
        if (connect(s, (struct sockaddr *)&addr, sizeof addr) == 0)
        {
            static char req[120400];
            int n = snprintf(req, sizeof req, "GET %s HTTP/1.0\r\nHost: 127.0.0.1\r\n\r\n", path);
            send(s, req, n, 0);
            char buf[256];
            recv(s, buf, sizeof buf, 0);
            ok = 1;
        }
        closesocket(s);
    }
    WSACleanup();
    return ok;
}

/* Reads the game's Launch.log (Documents\My Games\...) and returns "win", "loss" or "unknown".
   At the end of a game it prints a summary; Team 1 (the players) won if rift points remain. */
static int g_riftLeft = -1, g_riftStart = -1, g_seconds = 0, g_coin = 0, g_traps = 0, g_waveSeconds = 0;
static char g_stats[8000];   /* "Kills:12,MinionKills:300,..." from the hook's GETALL block */

/* The block our hook writes at the end of a match (and, for the heroes, at every death):
     Log: OMDU-STATS-BEGIN
     Log: 0) RPlayerReplicationInfo PvE_Baths.TheWorld:PersistentLevel.RPlayerReplicationInfo_0.Kills = 12
     ...
     Log: OMDU-STATS-END
   g_stats gets the numbers of the first player object (the host) and the game's own values;
   g_players gets every player as "Name~Kills:12,...;" (the name percent-encoded), so the server
   can give each player of a party their own results.
   Consumables used: each hero keeps a state word per useable slot whose low byte counts uses
   (checked against the ability-use stats); slots 25 and 26 are the two consumables. A respawn
   makes a new hero whose counters start at zero, so the hook also dumps the heroes when one
   dies (OMDU-DEATH blocks). Every hero is counted once (largest value seen), and its uses go to
   the player it belonged to (RPawnPlayer.PlayerReplicationInfo). */
static char g_players[90000];

#define MAX_PRI 64   /* Sabotage games also hold many copies of the other team's players */
#define MAX_HEROES 64
static struct { char obj[48]; char name[64]; char suid[24]; char stats[12000]; size_t used; int uses[2]; } g_pri[MAX_PRI];
static int g_npri;
static int g_host;   /* index of the host's own player: the first one with an account number */

static int pri_index(const char *obj)
{
    for (int i = 0; i < g_npri; i++) if (!strcmp(g_pri[i].obj, obj)) return i;
    if (g_npri == MAX_PRI) return -1;
    memset(&g_pri[g_npri], 0, sizeof g_pri[0]);
    snprintf(g_pri[g_npri].obj, sizeof g_pri[0].obj, "%s", obj);
    return g_npri++;
}

/* The object name ("RPlayerReplicationInfo_0") of a GETALL line, its property and value. */
static int split_line(const char *l, const char *nl, char *objname, char *propname, char *value, size_t vsize)
{
    const char *paren = strstr(l, ") ");
    if (!paren || (nl && paren > nl)) return 0;
    const char *obj = paren + 2, *dot = strchr(obj, '.'), *eq = strstr(obj, " = ");
    if (!dot || !eq || (nl && eq > nl) || dot > eq) return 0;
    const char *name = obj;
    for (const char *q = obj; q < dot; q++) if (*q == ':' || *q == '.') name = q + 1;
    const char *prop = dot + 1;
    for (const char *q = prop; q < eq; q++) if (*q == '.') { name = prop; prop = q + 1; }
    snprintf(objname, 64, "%.*s", (int)(prop - 1 - name), name);
    snprintf(propname, 64, "%.*s", (int)(eq - prop), prop);
    const char *v = eq + 3, *ve = nl ? nl : v + strlen(v);
    while (ve > v && (ve[-1] == '\r' || ve[-1] == ' ')) ve--;
    snprintf(value, vsize, "%.*s", (int)(ve - v), v);
    return 1;
}

/* The hook's kill tally: "OMDU-KILL <player>|<enemy>|<enemyArch>|<damage>|<source>|<sourceArch> = n".
   Added to that player's stats as Kill_<enemy>, KillArch_, KillDmg_, KillBy_ and KillByArch_ totals
   (the server's achievements match on these, the same as for match servers). */
#define MAX_KILL_KV 320
static struct { int pri; char key[120]; long n; } g_killkv[MAX_KILL_KV];
static int g_nkillkv;

static void kill_add(int pri, const char *prefix, const char *v, size_t vlen, long n)
{
    if (!vlen || (vlen == 1 && v[0] == '-') || (vlen == 4 && !strncmp(v, "None", 4))) return;
    char key[120];
    snprintf(key, sizeof key, "%s%.*s", prefix, (int)vlen, v);
    for (char *c = key; *c; c++) if (!((*c >= 'A' && *c <= 'Z') || (*c >= 'a' && *c <= 'z') || (*c >= '0' && *c <= '9') || *c == '_')) *c = '_';
    for (int i = 0; i < g_nkillkv; i++) if (g_killkv[i].pri == pri && !strcmp(g_killkv[i].key, key)) { g_killkv[i].n += n; return; }
    if (g_nkillkv == MAX_KILL_KV) return;
    g_killkv[g_nkillkv].pri = pri; snprintf(g_killkv[g_nkillkv].key, sizeof g_killkv[0].key, "%s", key); g_killkv[g_nkillkv++].n = n;
}

/* The hook's other counters: "OMDU-STAT <player>|<key> = n" (Pickup_<class>, ...), added as they are. */
static void read_stat_line(const char *l, const char *nl)
{
    const char *k = strstr(l, "OMDU-STAT ");
    if (!k || (nl && k > nl)) return;
    k += 10;
    const char *bar = strchr(k, '|'), *eq = strstr(k, " = ");
    if (!bar || !eq || bar > eq || (nl && eq > nl)) return;
    char obj[48]; snprintf(obj, sizeof obj, "%.*s", (int)(bar - k), k);
    long n = strtol(eq + 3, NULL, 10);
    if (strncmp(obj, "RPlayerReplicationInfo_", 23) || n <= 0) return;
    int pri = pri_index(obj);
    if (pri < 0) return;
    kill_add(pri, "", bar + 1, (size_t)(eq - bar - 1), n);
}

static void read_kill_line(const char *l, const char *nl)
{
    const char *k = strstr(l, "OMDU-KILL ");
    if (!k || (nl && k > nl)) return;
    k += 10;
    const char *f[8]; size_t len[8]; int nf = 0;
    const char *c = k;
    while (nf < 8)
    {
        const char *bar = c; while (bar < (nl ? nl : c + 400) && *bar && *bar != '|' && *bar != ' ') bar++;
        f[nf] = c; len[nf] = (size_t)(bar - c); nf++;
        if (*bar != '|') break;
        c = bar + 1;
    }
    const char *eq = strstr(c, " = ");
    if (nf < 6 || !eq || (nl && eq > nl)) return;
    long n = strtol(eq + 3, NULL, 10);
    char obj[48]; snprintf(obj, sizeof obj, "%.*s", (int)len[0], f[0]);
    if (strncmp(obj, "RPlayerReplicationInfo_", 23) || n <= 0) return;
    int pri = pri_index(obj);
    if (pri < 0) return;
    kill_add(pri, "Kill_", f[1], len[1], n); kill_add(pri, "KillArch_", f[2], len[2], n);
    kill_add(pri, "KillDmg_", f[3], len[3], n); kill_add(pri, "KillBy_", f[4], len[4], n);
    kill_add(pri, "KillByArch_", f[5], len[5], n);
    /* the enemy's debuffs when it died (the game's debuff bits) */
    static const char *debuffs[12] = { "Stun", "Slow", "DOT", "TrapDisable", "Mesmerize", "Root", "Knockback", "Armor", "Damage", "Ability", "Frozen", "Burning" };
    long deb = nf >= 7 ? strtol(f[6], NULL, 10) : 0;
    for (int b = 0; deb > 0 && b < 12; b++) if (deb & (1L << b)) kill_add(pri, "KillSt_", debuffs[b], strlen(debuffs[b]), n);
    /* which item and fire mode dealt the killing hit */
    if (nf == 8 && len[7] && !(len[7] == 1 && f[7][0] == '-'))
    {
        kill_add(pri, "KillWith_", f[7], len[7], n);
        char on[160]; int ol = snprintf(on, sizeof on, "%.*s_on_%.*s", (int)len[7], f[7], (int)len[1], f[1]);   /* ... and on which enemy */
        if (ol > 0 && ol < (int)sizeof on) kill_add(pri, "KillWith_", on, (size_t)ol, n);
    }
    else if (nf == 8)   /* no item: the hero's passive and the like (Smolder's From the Ashes), by who dealt it */
        kill_add(pri, "KillWith_None_by_", f[5], len[5], n);
}

static void read_stats_block(const char *buf)
{
    const char *b = NULL, *p = buf;
    while ((p = strstr(p, "OMDU-STATS-BEGIN")) != NULL) b = p++;
    g_stats[0] = 0; g_players[0] = 0; g_npri = 0; g_nkillkv = 0;
    if (!b) return;
    const char *e = strstr(b, "OMDU-STATS-END");
    size_t used = 0;
    static char gri[2000]; size_t gused = 0; gri[0] = 0;
    for (const char *l = b; l && (!e || l < e); l = strchr(l, '\n'), l = l ? l + 1 : NULL)
    {
        const char *nl = strchr(l, '\n');
        char objname[64], propname[64], value[160];
        read_kill_line(l, nl);
        read_stat_line(l, nl);
        if (!split_line(l, nl, objname, propname, value, sizeof value)) continue;
        int isPri = strncmp(objname, "RPlayerReplicationInfo_", 23) == 0, isGri = strncmp(objname, "RGameReplicationInfo_", 21) == 0;
        if (!isPri && !isGri) continue;
        if (isPri)
        {
            int i = pri_index(objname);
            if (i < 0) continue;
            if (!strcmp(propname, "PlayerName")) { snprintf(g_pri[i].name, sizeof g_pri[i].name, "%s", value); continue; }
            if (!strcmp(propname, "AccountSUID")) { snprintf(g_pri[i].suid, sizeof g_pri[i].suid, "%s", value); continue; }
            char *endp; strtod(value, &endp);
            if (endp == value || *endp) continue;
            int n = snprintf(g_pri[i].stats + g_pri[i].used, sizeof g_pri[i].stats - g_pri[i].used, "%s%s:%s", g_pri[i].used ? "," : "", propname, value);
            if (n > 0 && g_pri[i].used + n < sizeof g_pri[i].stats) g_pri[i].used += n;
            continue;
        }
        char *endp; strtod(value, &endp);
        if (endp == value || *endp) continue;
        int n = snprintf(gri + gused, sizeof gri - gused, "%s%s:%s", gused ? "," : "", propname, value);
        if (n < 0 || gused + n >= sizeof gri) break;
        gused += n;
    }

    for (int i = 0; i < g_nkillkv; i++)
    {
        int pi = g_killkv[i].pri;
        int n = snprintf(g_pri[pi].stats + g_pri[pi].used, sizeof g_pri[pi].stats - g_pri[pi].used, "%s%s:%ld",
                         g_pri[pi].used ? "," : "", g_killkv[i].key, g_killkv[i].n);
        if (n > 0 && g_pri[pi].used + n < sizeof g_pri[pi].stats) g_pri[pi].used += n;
    }

    /* g_stats: the host's own player and the game's values. In Sabotage the game also holds copies
       of the other team's players (named "Player", no account number), which can come first, so
       the host is the first player with an account number (the first player if none has one). */
    g_host = 0;
    for (int i = 0; i < g_npri; i++) if (g_pri[i].suid[0]) { g_host = i; break; }
    used = 0;
    if (g_npri > 0)
        used = (size_t)snprintf(g_stats, sizeof g_stats, "%s", g_pri[g_host].stats);
    if (used >= sizeof g_stats) used = sizeof g_stats - 1;
    if (gused && used + gused + 2 < sizeof g_stats)
        used += (size_t)snprintf(g_stats + used, sizeof g_stats - used, "%s%s", used ? "," : "", gri);

    /* Heroes: which player each belongs to, and its consumable counters, from every dump. */
    struct { char name[48]; int uses[2]; char pri[48]; } heroes[MAX_HEROES];
    int nheroes = 0;
    for (const char *l = buf; l && *l; l = strchr(l, '\n'), l = l ? l + 1 : NULL)
    {
        const char *pp = strstr(l, ":PersistentLevel.RPawnPlayer_");
        const char *nl = strchr(l, '\n');
        if (!pp || (nl && pp > nl)) continue;
        const char *dot = strchr(pp + 17, '.');
        if (!dot || (nl && dot > nl)) continue;
        char hero[48];
        snprintf(hero, sizeof hero, "%.*s", (int)(dot - (pp + 17)), pp + 17);
        int h = 0;
        while (h < nheroes && strcmp(heroes[h].name, hero)) h++;
        if (h == nheroes)
        {
            if (nheroes == MAX_HEROES) continue;
            memset(&heroes[h], 0, sizeof heroes[h]);
            snprintf(heroes[h].name, sizeof heroes[h].name, "%s", hero);
            nheroes++;
        }
        if (!strncmp(dot, ".PlayerReplicationInfo = ", 25))
        {
            const char *q = strstr(dot, "RPlayerReplicationInfo_");
            if (q && (!nl || q < nl))
            {
                size_t k = strcspn(q, "'\r\n");
                snprintf(heroes[h].pri, sizeof heroes[h].pri, "%.*s", (int)k, q);
            }
        }
        else if (!strncmp(dot, ".UseableState =", 15))
        {
            for (const char *a = nl; a; a = strchr(a + 1, '\n'))
            {
                const char *t = strchr(a + 1, '\t'), *anl = strchr(a + 1, '\n');
                if (!t || (anl && t > anl)) break;          /* end of the array lines */
                const char *c = strstr(t, ": ");
                if (!c || (anl && c > anl)) break;
                int idx = atoi(t + 1);
                int v = (int)((unsigned long)strtol(c + 2, NULL, 10) & 0xff);
                if ((idx == 25 || idx == 26) && v > heroes[h].uses[idx - 25]) heroes[h].uses[idx - 25] = v;
            }
        }
    }
    /* Each hero's uses go to its player; heroes we can't place go to the host. */
    for (int h = 0; h < nheroes; h++)
    {
        int i = heroes[h].pri[0] ? pri_index(heroes[h].pri) : g_host;
        if (i < 0 || i >= g_npri) i = g_host;
        if (g_npri == 0) break;
        g_pri[i].uses[0] += heroes[h].uses[0];
        g_pri[i].uses[1] += heroes[h].uses[1];
    }
    if (nheroes > 0 && g_npri > 0)
        for (int k = 0; k < 2; k++)
        {
            int n = snprintf(g_stats + used, sizeof g_stats - used, "%sConsumableUses%d:%d", used ? "," : "", k, g_pri[g_host].uses[k]);
            if (n > 0 && used + n < sizeof g_stats) used += n;
        }

    /* Sabotage cards played, per player, for the card achievements: the game logs
         Log: <player name> used Kobolds_Small.Kobolds_Small
         Log: Adding head to head usage for Kobolds_Small.Kobolds_Small 1
       and the second line marks a Sabotage card. Added to that player's stats as Used_<card>:<n>. */
    for (const char *l = buf; l && *l; l = strchr(l, '\n'), l = l ? l + 1 : NULL)
    {
        const char *nl = strchr(l, '\n');
        if (!nl) continue;
        const char *u = NULL;
        for (const char *q = l; q + 6 <= nl; q++) if (!memcmp(q, " used ", 6)) { u = q; break; }
        if (!u) continue;
        static const char mark[] = "Adding head to head usage";
        const char *nx = nl + 1, *nxe = strchr(nx, '\n');
        if (!nxe) nxe = nx + strlen(nx);
        int marked = 0;
        for (const char *q = nx; q + sizeof mark - 1 <= nxe; q++) if (!memcmp(q, mark, sizeof mark - 1)) { marked = 1; break; }
        if (!marked) continue;
        const char *lg = NULL;
        for (const char *q = l; q + 5 <= u; q++) if (!memcmp(q, "Log: ", 5)) { lg = q; break; }
        if (!lg) continue;
        char name[64], card[64];
        snprintf(name, sizeof name, "%.*s", (int)(u - (lg + 5)), lg + 5);
        const char *c = u + 6, *ce = nl, *dot = NULL;
        for (const char *q = c; q < ce; q++) if (*q == '.') dot = q;
        if (dot) c = dot + 1;
        while (ce > c && (ce[-1] == '\r' || ce[-1] == ' ')) ce--;
        if (ce - c <= 0 || ce - c >= (int)sizeof card) continue;
        int ok = 1;
        for (const char *q = c; q < ce; q++) if (!isalnum((unsigned char)*q) && *q != '_') ok = 0;
        if (!ok) continue;
        snprintf(card, sizeof card, "%.*s", (int)(ce - c), c);
        for (char *q = card; *q; q++) *q = (char)tolower((unsigned char)*q);
        for (int i = 0; i < g_npri; i++)
        {
            if (strcmp(g_pri[i].name, name)) continue;
            /* add 1 to Used_<card> in this player's stats, or append it */
            char key[80]; snprintf(key, sizeof key, "Used_%s:", card);
            char *at = NULL;
            for (char *q = g_pri[i].stats; (q = strstr(q, key)) != NULL; q++)
                if (q == g_pri[i].stats || q[-1] == ',') { at = q; break; }
            if (at)
            {
                char *v = at + strlen(key), *ve = v; while (*ve >= '0' && *ve <= '9') ve++;
                char rest[2000]; snprintf(rest, sizeof rest, "%s", ve);
                int n = atoi(v) + 1;
                snprintf(v, sizeof g_pri[i].stats - (size_t)(v - g_pri[i].stats), "%d%s", n, rest);
                g_pri[i].used = strlen(g_pri[i].stats);
            }
            else
            {
                int n = snprintf(g_pri[i].stats + g_pri[i].used, sizeof g_pri[i].stats - g_pri[i].used, "%s%s1", g_pri[i].used ? "," : "", key);
                if (n > 0 && g_pri[i].used + n < sizeof g_pri[i].stats) g_pri[i].used += n;
                else g_pri[i].stats[g_pri[i].used] = 0;
            }
            /* The host's counts also go in g_stats: that is the host's own result. */
            if (i == g_host)
            {
                size_t gu = strlen(g_stats);
                char *gs = NULL;
                for (char *q = g_stats; (q = strstr(q, key)) != NULL; q++)
                    if (q == g_stats || q[-1] == ',') { gs = q; break; }
                if (gs)
                {
                    char *v = gs + strlen(key), *ve = v; while (*ve >= '0' && *ve <= '9') ve++;
                    char rest[sizeof g_stats]; snprintf(rest, sizeof rest, "%s", ve);
                    int n = atoi(v) + 1;
                    snprintf(v, sizeof g_stats - (size_t)(v - g_stats), "%d%s", n, rest);
                }
                else if (gu + strlen(key) + 4 < sizeof g_stats)
                    snprintf(g_stats + gu, sizeof g_stats - gu, "%s%s1", gu ? "," : "", key);
            }
            break;
        }
    }

    /* Every player, for the server to hand out party results: "S<account>~stats;" by the account
       number our server wrote into the player's character data, or "N<name>~stats;" without it. */
    size_t pu = 0;
    int anySuid = 0;
    for (int i = 0; i < g_npri; i++) if (g_pri[i].suid[0]) anySuid = 1;
    for (int i = 0; i < g_npri; i++)
    {
        if ((!g_pri[i].name[0] && !g_pri[i].suid[0]) || !g_pri[i].used) continue;
        if (anySuid && !g_pri[i].suid[0]) continue;   /* a copy of another team's player */
        char enc[200]; size_t en = 0;
        int bySuid = g_pri[i].suid[0] && strspn(g_pri[i].suid, "0123456789") == strlen(g_pri[i].suid);
        enc[en++] = bySuid ? 'S' : 'N';
        for (const char *c = bySuid ? g_pri[i].suid : g_pri[i].name; *c && en + 4 < sizeof enc; c++)
        {
            unsigned char ch = (unsigned char)*c;
            if (isalnum(ch)) enc[en++] = (char)ch;
            else en += snprintf(enc + en, sizeof enc - en, "%%%02X", ch);
        }
        enc[en] = 0;
        int n = snprintf(g_players + pu, sizeof g_players - pu, "%s~%s,ConsumableUses0:%d,ConsumableUses1:%d;",
                         enc, g_pri[i].stats, g_pri[i].uses[0], g_pri[i].uses[1]);
        if (n < 0 || pu + n >= sizeof g_players) break;
        pu += n;
    }
}

/* The "[0123.45]" timestamp at the start of the log line containing p. */
static double line_time(const char *buf, const char *p)
{
    while (p > buf && p[-1] != '\n') p--;
    return *p == '[' ? atof(p + 1) : -1;
}

static const char *game_result(FILETIME started)
{
    wchar_t docs[MAX_PATH], path[MAX_PATH];
    if (FAILED(SHGetFolderPathW(NULL, CSIDL_PERSONAL, NULL, 0, docs))) return "unknown";
    swprintf(path, MAX_PATH, L"%ls\\My Games\\Orcs Must Die Unchained\\SpitfireGame\\Logs\\Launch.log", docs);
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) { logw(L"result: no game log at %ls", path); return "unknown"; }
    FILETIME written;
    GetFileTime(h, NULL, NULL, &written);
    if (CompareFileTime(&written, &started) < 0) { CloseHandle(h); logw(L"result: game log is older than this game"); return "unknown"; }
    DWORD size = GetFileSize(h, NULL), got = 0;
    char *buf = (char *)malloc(size + 1);
    const char *result = "unknown";
    if (buf && ReadFile(h, buf, size, &got, NULL))
    {
        buf[got] = 0;
        char *end = NULL, *p = buf;
        while ((p = strstr(p, "::GameEnded()")) != NULL) end = p++;
        if (end)
        {
            char *team = strstr(end, "ScriptLog: Team 1");
            char *rift = team ? strstr(team, "# of rift points remaining:") : NULL;
            /* Team 2 is never attacked in Survival, so its rift points are the starting amount. */
            char *team2 = rift ? strstr(rift, "ScriptLog: Team 2") : NULL;
            char *rift2 = team2 ? strstr(team2, "# of rift points remaining:") : NULL;
            char *t = strstr(end, "Total game time=");
            /* The player's own summary: coin earned and traps built (for quests). */
            read_stats_block(buf);
            char *coin = strstr(end, "Trap currency earned so far:");
            char *built = strstr(end, "Traps built:");
            if (coin) g_coin = atoi(coin + 28);
            /* The game rates time from the first wave (when the wave's drops are "picked"), like
               its own star rating, against a 5 minute par. */
            char *first = strstr(buf, " picked (");
            if (first && first < end)
            {
                double t0 = line_time(buf, first), t1 = line_time(buf, end);
                if (t0 >= 0 && t1 > t0) g_waveSeconds = (int)(t1 - t0);
            }
            if (built) g_traps = atoi(built + 12);
            if (t)
            {
                int h = 0, mi = 0, se = 0;
                if (sscanf(t + 16, "%d:%d:%d", &h, &mi, &se) == 3) g_seconds = h * 3600 + mi * 60 + se;
            }
            if (rift)
            {
                int left = atoi(rift + 27);
                g_riftLeft = left;
                if (rift2) g_riftStart = atoi(rift2 + 27);
                result = left > 0 ? "win" : "loss";
                logw(L"result: %hs (rift points %d of %d, %d s)", result, left, g_riftStart, g_seconds);
            }
            else logw(L"result: game ended but no Team 1 summary found");
        }
        else logw(L"result: the game was closed before it ended");
    }
    free(buf);
    CloseHandle(h);
    return result;
}

/* Sabotage: the other team played on the second server, whose log (-log=SabotageServer.log) has
   its players' end-of-match stats. Their entries are added to g_players so the server can give
   every player of both teams their own results; the host's own numbers (g_stats) stay. */
static void add_second_server_players(FILETIME started)
{
    wchar_t docs[MAX_PATH], path[MAX_PATH];
    if (FAILED(SHGetFolderPathW(NULL, CSIDL_PERSONAL, NULL, 0, docs))) return;
    swprintf(path, MAX_PATH, L"%ls\\My Games\\Orcs Must Die Unchained\\SpitfireGame\\Logs\\SabotageServer.log", docs);
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) { logw(L"Sabotage: no log from the other team's server"); return; }
    FILETIME written;
    GetFileTime(h, NULL, NULL, &written);
    DWORD size = GetFileSize(h, NULL), got = 0;
    char *buf = (char *)malloc(size + 1);
    if (buf && CompareFileTime(&written, &started) >= 0 && ReadFile(h, buf, size, &got, NULL))
    {
        buf[got] = 0;
        static char hostStats[sizeof g_stats], hostPlayers[sizeof g_players];
        memcpy(hostStats, g_stats, sizeof g_stats);
        memcpy(hostPlayers, g_players, sizeof g_players);
        read_stats_block(buf);
        size_t used = strlen(hostPlayers);
        if (used + strlen(g_players) < sizeof hostPlayers) strcat(hostPlayers, g_players);
        logw(L"Sabotage: other team's stats %hs", g_players[0] ? "added" : "not found");
        memcpy(g_stats, hostStats, sizeof g_stats);
        memcpy(g_players, hostPlayers, sizeof g_players);
    }
    free(buf);
    CloseHandle(h);
}

/* Whether a game log (Launch.log or SabotageServer.log) written since `started` already holds the
   end-of-match stats: the hook writes them, and flushes the log, when the match ends. */
static int log_has_end_stats(const wchar_t *name, FILETIME started)
{
    wchar_t docs[MAX_PATH], path[MAX_PATH];
    if (FAILED(SHGetFolderPathW(NULL, CSIDL_PERSONAL, NULL, 0, docs))) return 0;
    swprintf(path, MAX_PATH, L"%ls\\My Games\\Orcs Must Die Unchained\\SpitfireGame\\Logs\\%ls", docs, name);
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) return 0;
    FILETIME written;
    GetFileTime(h, NULL, NULL, &written);
    int found = 0;
    DWORD size = GetFileSize(h, NULL), got = 0;
    if (CompareFileTime(&written, &started) >= 0 && size != INVALID_FILE_SIZE)
    {
        char *buf = (char *)malloc(size + 1);
        if (buf && ReadFile(h, buf, size, &got, NULL))
        {
            buf[got] = 0;
            const char *end = NULL, *p = buf;
            while ((p = strstr(p, "::GameEnded()")) != NULL) end = p++;
            found = end && strstr(end, "OMDU-STATS-END") != NULL;
            if (!found && wcscmp(name, L"Launch.log"))   /* the second server's log has no GameEnded line of its own */
                found = strstr(buf, "OMDU-STATS-END") != NULL;
        }
        free(buf);
    }
    CloseHandle(h);
    return found;
}

static void notify_game_ended(long key, const char *result)
{
    static char path[120000];
    snprintf(path, sizeof path, "/game-ended?key=%ld&result=%s&rift=%d&riftmax=%d&secs=%d&coin=%d&traps=%d&wavesecs=%d&stats=%s&players=%s",
             key, result, g_riftLeft, g_riftStart, g_seconds, g_coin, g_traps, g_waveSeconds, g_stats, g_players);
    if (g_stats[0]) logw(L"match stats: %hs", g_stats);
    if (http_get(path)) logw(L"told the OMDU server that game %ld ended (%hs)", key, result);
    else logw(L"could not reach the OMDU server to report the end of game %ld", key);
}

/* Copies the timestamps of this install's Default*.ini / Base*.ini onto the same files of the
   match install, so switching between the two does not make the game rebuild your settings. */
static void sync_ini_times(const wchar_t *fromRoot, const wchar_t *toRoot)
{
    static const wchar_t *dirs[] = { L"SpitfireGame\\Config", L"Engine\\Config" };
    int synced = 0;
    for (int d = 0; d < 2; d++)
    {
        wchar_t pattern[MAX_PATH];
        swprintf(pattern, MAX_PATH, L"%ls\\%ls\\*.ini", toRoot, dirs[d]);
        WIN32_FIND_DATAW fd;
        HANDLE f = FindFirstFileW(pattern, &fd);
        if (f == INVALID_HANDLE_VALUE) continue;
        do
        {
            /* These two are rewritten by the OMDU server for every match on purpose. */
            if (!_wcsicmp(fd.cFileName, L"DefaultGame.ini") || !_wcsicmp(fd.cFileName, L"DefaultCharacterData.ini")) continue;
            wchar_t src[MAX_PATH], dst[MAX_PATH];
            swprintf(src, MAX_PATH, L"%ls\\%ls\\%ls", fromRoot, dirs[d], fd.cFileName);
            swprintf(dst, MAX_PATH, L"%ls\\%ls\\%ls", toRoot, dirs[d], fd.cFileName);
            WIN32_FILE_ATTRIBUTE_DATA a;
            if (!GetFileAttributesExW(src, GetFileExInfoStandard, &a)) continue;
            if (CompareFileTime(&a.ftLastWriteTime, &fd.ftLastWriteTime) == 0) continue;
            HANDLE h = CreateFileW(dst, FILE_WRITE_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
            if (h == INVALID_HANDLE_VALUE) continue;
            if (SetFileTime(h, NULL, NULL, &a.ftLastWriteTime)) synced++;
            CloseHandle(h);
        } while (FindNextFileW(f, &fd));
        FindClose(f);
    }
    if (synced) logw(L"settings: matched %d ini timestamps to this install", synced);
}

/* Project Rechained's host patch for SpitfireGame.upk: four script checks whose game-client-type
   byte must be 2 when this PC hosts the match (weaver upgrade menu, enemy aggro / map settings,
   par time, rift points, score). Each pattern is found once; the byte right after it is set. */
static void patch_upk_client_type(const wchar_t *root, unsigned char value)
{
    static const unsigned char pats[4][27] = {
        {0x07,0x79,0x00,0x9A,0x38,0x3A,0x19,0x01,0x07,0xFA,0xFF,0xFF,0x09,0x00,0xE3,0xFE,0xFF,0xFF,0x00,0x01,0xE3,0xFE,0xFF,0xFF,0x38,0x3A,0x24},
        {0x18,0x27,0x00,0x9A,0x38,0x3A,0x19,0x00,0xAF,0xA5,0x00,0x00,0x09,0x00,0xE3,0xFE,0xFF,0xFF,0x00,0x01,0xE3,0xFE,0xFF,0xFF,0x38,0x3A,0x24},
        {0x07,0x65,0x00,0x9A,0x38,0x3A,0x19,0x01,0x07,0xFA,0xFF,0xFF,0x09,0x00,0xE3,0xFE,0xFF,0xFF,0x00,0x01,0xE3,0xFE,0xFF,0xFF,0x38,0x3A,0x24},
        {0x07,0x76,0x01,0x9A,0x38,0x3A,0x19,0x01,0x07,0xFA,0xFF,0xFF,0x09,0x00,0xE3,0xFE,0xFF,0xFF,0x00,0x01,0xE3,0xFE,0xFF,0xFF,0x38,0x3A,0x24},
    };
    wchar_t path[MAX_PATH];
    swprintf(path, MAX_PATH, L"%ls\\SpitfireGame\\CookedPCConsole\\SpitfireGame.upk", root);
    HANDLE f = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) { logw(L"host patch: cannot open %ls (error %lu)", path, GetLastError()); return; }
    DWORD size = GetFileSize(f, NULL);
    HANDLE map = CreateFileMappingW(f, NULL, PAGE_READWRITE, 0, 0, NULL);
    unsigned char *b = map ? (unsigned char *)MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, 0) : NULL;
    if (!b) { logw(L"host patch: cannot map %ls", path); if (map) CloseHandle(map); CloseHandle(f); return; }
    int found = 0, changed = 0;
    for (int k = 0; k < 4; k++)
    {
        for (DWORD i = 0; i + 28 <= size; i++)
        {
            if (b[i] != pats[k][0] || memcmp(b + i, pats[k], 27) != 0) continue;
            found++;
            if (b[i + 27] != value) { b[i + 27] = value; changed++; }
            break;
        }
    }
    FlushViewOfFile(b, 0);
    UnmapViewOfFile(b);
    CloseHandle(map);
    CloseHandle(f);
    logw(L"client-type patch (%ls): %d of 4 found, %d changed", value == 2 ? L"host" : value == 1 ? L"dedicated server" : L"offline", found, changed);
}

/* The game's script package ships LZO-compressed; the patches above need it unpacked. Done once
   per install (the packed original is kept as SpitfireGame.upk.omdu-packed). Takes a few
   seconds and turns the 100 MB file into 338 MB. */
static int ensure_upk_unpacked(const wchar_t *root)
{
    wchar_t path[MAX_PATH], tmp[MAX_PATH], bak[MAX_PATH];
    swprintf(path, MAX_PATH, L"%ls\\SpitfireGame\\CookedPCConsole\\SpitfireGame.upk", root);
    swprintf(tmp, MAX_PATH, L"%ls.omdu-tmp", path);
    swprintf(bak, MAX_PATH, L"%ls.omdu-packed", path);
    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) { logw(L"unpack: cannot open %ls (error %lu)", path, GetLastError()); return 0; }
    DWORD size = GetFileSize(f, NULL);
    uint8_t head[65536];
    DWORD got = 0;
    ReadFile(f, head, size < sizeof head ? size : sizeof head, &got, NULL);
    upk_header h;
    if (!upk_read_header(head, got, &h)) { CloseHandle(f); logw(L"unpack: %ls is not an Unreal package", path); return 0; }
    if (h.comp_flags == 0) { CloseHandle(f); return 1; }          /* already unpacked */

    logw(L"unpack: %ls is compressed (%lu bytes), unpacking...", path, size);
    uint8_t *in = (uint8_t *)malloc(size);
    if (!in) { CloseHandle(f); logw(L"unpack: out of memory"); return 0; }
    SetFilePointer(f, 0, NULL, FILE_BEGIN);
    DWORD rd = 0, total = 0;
    while (total < size && ReadFile(f, in + total, size - total, &rd, NULL) && rd) total += rd;
    CloseHandle(f);
    if (total != size) { free(in); logw(L"unpack: could not read the file"); return 0; }

    uint8_t *out = NULL; size_t outLen = 0;
    const char *err = upk_unpack(in, size, &out, &outLen);
    free(in);
    if (err) { logw(L"unpack failed: %hs", err); return 0; }

    HANDLE o = CreateFileW(tmp, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, 0, NULL);
    if (o == INVALID_HANDLE_VALUE) { free(out); logw(L"unpack: cannot write %ls (error %lu)", tmp, GetLastError()); return 0; }
    size_t done = 0;
    DWORD wr = 0;
    while (done < outLen && WriteFile(o, out + done, (DWORD)(outLen - done > (1u << 30) ? (1u << 30) : outLen - done), &wr, NULL) && wr) done += wr;
    CloseHandle(o);
    free(out);
    if (done != outLen) { DeleteFileW(tmp); logw(L"unpack: write failed"); return 0; }
    if (GetFileAttributesW(bak) == INVALID_FILE_ATTRIBUTES) MoveFileW(path, bak);
    else DeleteFileW(path);
    if (!MoveFileW(tmp, path)) { logw(L"unpack: could not put the unpacked file in place (error %lu)", GetLastError()); MoveFileW(bak, path); return 0; }
    logw(L"unpack: done (%lu bytes), original kept as SpitfireGame.upk.omdu-packed", (unsigned long)outLen);
    return 1;
}

/* "...\\X\\Binaries\\Win64\\SpitfireGame.exe" -> "...\\X" */
static void install_root(const wchar_t *exe, wchar_t *out)
{
    wcscpy(out, exe);
    for (int i = 0; i < 3; i++) { wchar_t *sl = wcsrchr(out, L'\\'); if (sl) *sl = 0; }
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE hPrev, PWSTR pCmd, int nShow)
{
    (void)hInst; (void)hPrev; (void)pCmd; (void)nShow;

    wchar_t dir[MAX_PATH];
    GetModuleFileNameW(NULL, dir, MAX_PATH);
    wchar_t *slash = wcsrchr(dir, L'\\');
    if (slash) *slash = 0;                                   /* ...\Binaries\Win64 */

    wchar_t binaries[MAX_PATH];
    wcscpy(binaries, dir);
    slash = wcsrchr(binaries, L'\\');
    if (slash) *slash = 0;                                   /* ...\Binaries */
    swprintf(g_logPath, MAX_PATH, L"%ls\\omdu_launcher.log", binaries);

    wchar_t realExe[MAX_PATH];
    swprintf(realExe, MAX_PATH, L"%ls\\SpitfireGame.exe", dir);

    {
        wchar_t thisExe0[MAX_PATH], root0[MAX_PATH];
        GetModuleFileNameW(NULL, thisExe0, MAX_PATH);
        install_root(thisExe0, root0);
        read_server_address(root0);
    }
    const wchar_t *args = skip_program(GetCommandLineW());
    size_t firstLen = wcscspn(args, L" \t");
    logw(L"started with: %ls", args);

    /* Dedicated match (started by the OMDU server, not the Dashboard):
           SpitfireOMDU.exe -omdudedicated server <map>?... -port=... -log=...
       runs SpitfireGame.exe as a game server with the rest of the line. The script package's
       offline-settings checks compare WorldInfo.NetMode with a byte (0 in the shipped game:
       standalone only); a dedicated server runs in NetMode 1, so they get 1. The server is put in
       a job, so it closes when this launcher is closed (the OMDU server closes it that way). */
    int showConsole = !wcsncmp(args, L"-omdudedicatedshow ", 19);
    if (showConsole || !wcsncmp(args, L"-omdudedicated ", 15))
    {
        const wchar_t *rest = args + (showConsole ? 19 : 15);
        wchar_t thisExe[MAX_PATH], root[MAX_PATH];
        GetModuleFileNameW(NULL, thisExe, MAX_PATH);
        install_root(thisExe, root);
        if (ensure_upk_unpacked(root)) patch_upk_client_type(root, 1);
        wchar_t hook[MAX_PATH];
        swprintf(hook, MAX_PATH, L"%ls\\Binaries\\Win64\\x3daudio1_7.dll", root);
        if (GetFileAttributesW(hook) == INVALID_FILE_ATTRIBUTES)
            logw(L"WARNING: %ls is missing; the match server will start without loadouts", hook);
        static wchar_t cmd[32768];
        swprintf(cmd, 32768, L"\"%ls\" %ls", realExe, rest);
        logw(L"dedicated match server: %ls", cmd);
        HANDLE job = CreateJobObjectW(NULL, NULL);
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION lim = { 0 };
        lim.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (job) SetInformationJobObject(job, JobObjectExtendedLimitInformation, &lim, sizeof lim);
        /* The game opens a log console for -log; it starts hidden unless asked for. */
        STARTUPINFOW si = { sizeof si };
        if (!showConsole) { si.dwFlags = STARTF_USESHOWWINDOW; si.wShowWindow = SW_HIDE; }
        PROCESS_INFORMATION pi;
        if (!CreateProcessW(realExe, cmd, NULL, NULL, FALSE, CREATE_SUSPENDED | (showConsole ? 0 : CREATE_NO_WINDOW), NULL, dir, &si, &pi))
        {
            logw(L"could not start the match server (error %lu)", GetLastError());
            return 1;
        }
        if (job && !AssignProcessToJobObject(job, pi.hProcess)) logw(L"note: could not put the match server in a job (error %lu)", GetLastError());
        ResumeThread(pi.hThread);
        WaitForSingleObject(pi.hProcess, INFINITE);
        DWORD code = 0;
        GetExitCodeProcess(pi.hProcess, &code);
        logw(L"match server exited with code %lu", code);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return (int)code;
    }

    static wchar_t newArgs[32768];
    long joinKey = 0; int haveKey = 0;

    /* 127.0.0.1 means "host the match yourself", unless the OMDU server wrote "join" as the
       first line of omdu_launch.txt: then a match server on this PC hosts it (dedicated match). */
    int joining = is_connect_url(args, firstLen) && wcsncmp(args, L"127.0.0.1:", 10) != 0;
    if (!joining && is_connect_url(args, firstLen))
    {
        wchar_t lf[MAX_PATH], first[64] = L"";
        swprintf(lf, MAX_PATH, L"%ls\\omdu_launch.txt", binaries);
        FILE *f = _wfopen(lf, L"r, ccs=UTF-8");
        if (f) { fgetws(first, 64, f); fclose(f); }
        first[wcscspn(first, L"\r\n")] = 0;
        if (!wcscmp(first, L"join")) joining = 1;
    }
    if (joining)
    {
        /* A friend hosts this match: join their game at the address the server gave us. */
        const wchar_t *g = wcsstr(args, L"PlayerGUID=");
        if (g && (size_t)(g - args) < firstLen) { joinKey = wcstol(g + 11, NULL, 10); haveKey = 1; }
        wcsncpy(newArgs, args, 32767);
        wchar_t *pg;
        while ((pg = wcsstr(newArgs, L" -PatchIsGo")) != NULL)
            memmove(pg, pg + 11, (wcslen(pg + 11) + 1) * sizeof(wchar_t));
        wchar_t thisExe[MAX_PATH], root[MAX_PATH];
        GetModuleFileNameW(NULL, thisExe, MAX_PATH);
        install_root(thisExe, root);
        /* Joining a host: the package's NetMode checks never apply to a joining player's game
           (NetMode 3), so the package is left as it is. On the PC running dedicated matches, a
           match server may be reading it. */
        (void)root;
        logw(L"match: joining the host at %.*ls", (int)firstLen, args);
    }
    else if (is_connect_url(args, firstLen))
    {
        const wchar_t *g = wcsstr(args, L"PlayerGUID=");
        if (g && (size_t)(g - args) < firstLen) { joinKey = wcstol(g + 11, NULL, 10); haveKey = 1; }

        wchar_t launchFile[MAX_PATH];
        swprintf(launchFile, MAX_PATH, L"%ls\\omdu_launch.txt", binaries);
        FILE *f = _wfopen(launchFile, L"r, ccs=UTF-8");
        wchar_t url[4096] = L"", exe[MAX_PATH] = L"";
        if (f)
        {
            fgetws(url, 4096, f);           /* line 1: URL */
            fgetws(exe, MAX_PATH, f);       /* line 2 (optional): SpitfireGame.exe of the install that runs matches */
            fgetws(g_secondArgs, 4096, f);  /* line 3 (optional): Sabotage, the other team's dedicated server */
            fclose(f);
        }
        url[wcscspn(url, L"\r\n")] = 0;
        exe[wcscspn(exe, L"\r\n")] = 0;
        g_secondArgs[wcscspn(g_secondArgs, L"\r\n")] = 0;
        if (exe[0])
        {
            if (GetFileAttributesW(exe) != INVALID_FILE_ATTRIBUTES)
            {
                wcscpy(realExe, exe);
                wcscpy(dir, exe);
                wchar_t *s2 = wcsrchr(dir, L'\\');
                if (s2) *s2 = 0;
                logw(L"match game: %ls", realExe);
            }
            else logw(L"match game %ls not found, using %ls", exe, realExe);
        }

        /* Keep settings when the match runs in another install (see top of file). */
        {
            wchar_t thisExe[MAX_PATH], fromRoot[MAX_PATH], toRoot[MAX_PATH];
            GetModuleFileNameW(NULL, thisExe, MAX_PATH);
            install_root(thisExe, fromRoot);
            install_root(realExe, toRoot);
            if (_wcsicmp(fromRoot, toRoot)) sync_ini_times(fromRoot, toRoot);
            /* Matches are hosted on this PC (?listen), so the package must be in host mode. */
            if (ensure_upk_unpacked(toRoot)) patch_upk_client_type(toRoot, 2);
            wchar_t hook[MAX_PATH];
            swprintf(hook, MAX_PATH, L"%ls\\Binaries\\Win64\\x3daudio1_7.dll", toRoot);
            if (GetFileAttributesW(hook) == INVALID_FILE_ATTRIBUTES)
                logw(L"WARNING: %ls is missing; the match will start without your loadout", hook);
        }

        if (url[0])
        {
            swprintf(newArgs, 32768, L"%ls%ls", url, args + firstLen);
            /* -PatchIsGo marks a Dashboard (online) launch; Project Rechained starts matches
               without it, so drop it to get the same offline behaviour. */
            wchar_t *pg;
            while ((pg = wcsstr(newArgs, L" -PatchIsGo")) != NULL)
                memmove(pg, pg + 11, (wcslen(pg + 11) + 1) * sizeof(wchar_t));
            logw(L"match: replaced \"%.*ls\" with \"%ls\"", (int)firstLen, args, url);
        }
        else
        {
            wcsncpy(newArgs, args, 32767);
            logw(L"match, but %ls is missing or empty, starting unchanged", launchFile);
        }
    }
    else
    {
        wcsncpy(newArgs, args, 32767);
        /* Prologue/tutorial: the game runs offline here, so undo the host patch if it was applied. */
        wchar_t thisExe[MAX_PATH], root[MAX_PATH], upk[MAX_PATH];
        GetModuleFileNameW(NULL, thisExe, MAX_PATH);
        install_root(thisExe, root);
        swprintf(upk, MAX_PATH, L"%ls\\SpitfireGame\\CookedPCConsole\\SpitfireGame.upk.omdu-packed", root);
        if (GetFileAttributesW(upk) != INVALID_FILE_ATTRIBUTES) patch_upk_client_type(root, 0);
    }

    static wchar_t cmdline[32768];
    swprintf(cmdline, 32768, L"\"%ls\" %ls", realExe, newArgs);
    logw(L"running: %ls", cmdline);

    FILETIME started;
    GetSystemTimeAsFileTime(&started);

    STARTUPINFOW si = { sizeof si };
    PROCESS_INFORMATION pi;
    if (!CreateProcessW(realExe, cmdline, NULL, NULL, TRUE, 0, NULL, dir, &si, &pi))
    {
        logw(L"could not start %ls (error %lu)", realExe, GetLastError());
        if (haveKey) notify_game_ended(joinKey, "unknown");
        return 1;
    }
    /* Sabotage: the other team plays on a second copy of the game, a dedicated server on this PC,
       linked to ours through shared memory. Started after ours (the first one becomes side 0);
       closed when ours exits (a dedicated server doesn't quit by itself). */
    PROCESS_INFORMATION second = { 0 };
    if (g_secondArgs[0])
    {
        static wchar_t cmd2[8192];
        swprintf(cmd2, 8192, L"\"%ls\" %ls", realExe, g_secondArgs);
        logw(L"Sabotage: starting the other team's server: %ls", cmd2);
        STARTUPINFOW si2 = { sizeof si2 };
        if (!CreateProcessW(realExe, cmd2, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, dir, &si2, &second))
        {
            logw(L"Sabotage: could not start the other team's server (error %lu)", GetLastError());
            second.hProcess = NULL;
        }
    }
    /* Report the result as soon as the match is over (the hook writes the stats to the game log
       then), not when the game is closed 30-40 s later: the Dashboard shows the results screen as
       soon as it has them. Sabotage also waits for the other team's stats (up to 15 s). */
    int reported = 0;
    ULONGLONG hostDone = 0;
    while (WaitForSingleObject(pi.hProcess, 1000) == WAIT_TIMEOUT)
    {
        if (reported || !haveKey) continue;
        if (!hostDone)
        {
            if (!log_has_end_stats(L"Launch.log", started)) continue;
            hostDone = GetTickCount64();
            logw(L"match over: stats are in the game log");
        }
        int sab = second.hProcess || g_secondArgs[0];
        if (sab && !log_has_end_stats(L"SabotageServer.log", started) && GetTickCount64() - hostDone < 15000) continue;
        const char *early = game_result(started);
        if (sab) add_second_server_players(started);
        notify_game_ended(joinKey, early);
        reported = 1;
        logw(L"result reported before the game closed");
    }
    if (second.hProcess)
    {
        if (WaitForSingleObject(second.hProcess, 15000) == WAIT_TIMEOUT)
        {
            TerminateProcess(second.hProcess, 0);
            logw(L"Sabotage: closed the other team's server");
        }
        else logw(L"Sabotage: the other team's server had already exited");
        CloseHandle(second.hThread);
        CloseHandle(second.hProcess);
    }
    DWORD code = 0;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    logw(L"game exited with code %lu", code);

    if (reported) return (int)code;
    const char *result = game_result(started);
    if (second.hProcess || g_secondArgs[0]) add_second_server_players(started);
    if (haveKey) notify_game_ended(joinKey, result);
    else
    {
        /* Prologue / tutorial: the Dashboard reports these itself when we exit, so tell the
           server the result first. */
        char path[64];
        snprintf(path, sizeof path, "/offline-ended?result=%s", result);
        http_get(path);
    }
    return (int)code;
}
