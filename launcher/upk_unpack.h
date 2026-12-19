/* SPDX-License-Identifier: GPL-3.0-or-later
   Part of OMDU Revival. Free software: see LICENSE.txt. */
/*
 * Unpacks a compressed Unreal Engine 3 package (SpitfireGame.upk, LZO chunks) into the plain
 * layout the game also accepts: the same header without the chunk table, followed by every
 * chunk's data at its uncompressed offset. Same output as Gildor's "decompress" tool, which is
 * what Project Rechained uses.
 *
 * Plain C, no OS calls: works on byte buffers so it can be tested anywhere.
 */
#ifndef UPK_UNPACK_H
#define UPK_UNPACK_H
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

/* LZO1X decompression (the format miniLZO's lzo1x_decompress_safe reads), written from the
   format description. Returns the number of bytes written, or -1 on malformed input. */
static long lzo1x_decompress(const uint8_t *in, size_t in_len, uint8_t *out, size_t out_cap)
{
    const uint8_t *ip = in, *ip_end = in + in_len;
    uint8_t *op = out, *op_end = out + out_cap;
    size_t t;
    const uint8_t *m_pos;

#define NEED_IP(n) do { if ((size_t)(ip_end - ip) < (size_t)(n)) return -1; } while (0)
#define NEED_OP(n) do { if ((size_t)(op_end - op) < (size_t)(n)) return -1; } while (0)
#define COPY_LIT(n) do { NEED_IP(n); NEED_OP(n); memcpy(op, ip, n); op += n; ip += n; } while (0)

    NEED_IP(1);
    if (*ip > 17)
    {
        t = *ip++ - 17;
        if (t < 4) goto match_next;      /* 1-3 literals, copied at match_next */
        COPY_LIT(t);
        goto first_literal_run_done;
    }

    for (;;)
    {
        NEED_IP(1);
        t = *ip++;
        if (t >= 16) goto match;
        /* literal run */
        if (t == 0)
        {
            while (1) { NEED_IP(1); if (*ip != 0) break; t += 255; ip++; }
            t += 15 + *ip++;
        }
        t += 3;
        COPY_LIT(t);
first_literal_run_done:
        NEED_IP(1);
        t = *ip++;
        if (t >= 16) goto match;
        /* M1 match after a literal run of 4+: 3-byte match, distance 0x801.. */
        m_pos = op - (1 + 0x0800);
        m_pos -= t >> 2;
        NEED_IP(1);
        m_pos -= *ip++ << 2;
        if (m_pos < out) return -1;
        NEED_OP(3);
        *op++ = *m_pos++; *op++ = *m_pos++; *op++ = *m_pos;
        goto match_done;

        for (;;)
        {
match:
            if (t >= 64)          /* M2: 3-8 bytes, distance up to 0x800 */
            {
                m_pos = op - 1;
                m_pos -= (t >> 2) & 7;
                NEED_IP(1);
                m_pos -= *ip++ << 3;
                t = (t >> 5) - 1;
            }
            else if (t >= 32)     /* M3: distance up to 0x4000 */
            {
                t &= 31;
                if (t == 0)
                {
                    while (1) { NEED_IP(1); if (*ip != 0) break; t += 255; ip++; }
                    t += 31 + *ip++;
                }
                NEED_IP(2);
                m_pos = op - 1;
                m_pos -= (ip[0] >> 2) + (ip[1] << 6);
                ip += 2;
            }
            else if (t >= 16)     /* M4: distance 0x4000..0xbfff, or end of stream */
            {
                m_pos = op;
                m_pos -= (t & 8) << 11;
                t &= 7;
                if (t == 0)
                {
                    while (1) { NEED_IP(1); if (*ip != 0) break; t += 255; ip++; }
                    t += 7 + *ip++;
                }
                NEED_IP(2);
                m_pos -= (ip[0] >> 2) + (ip[1] << 6);
                ip += 2;
                if (m_pos == op) goto eof_found;
                m_pos -= 0x4000;
            }
            else                  /* M1: 2 bytes, distance up to 0x400 */
            {
                m_pos = op - 1;
                m_pos -= t >> 2;
                NEED_IP(1);
                m_pos -= *ip++ << 2;
                if (m_pos < out) return -1;
                NEED_OP(2);
                *op++ = *m_pos++; *op++ = *m_pos;
                goto match_done;
            }
            /* copy match of t+2 bytes (overlap allowed) */
            if (m_pos < out) return -1;
            NEED_OP(t + 2);
            {
                size_t n = t + 2;
                while (n--) *op++ = *m_pos++;
            }
match_done:
            t = ip[-2] & 3;
            if (t == 0) break;
match_next:
            /* 1-3 trailing literals */
            COPY_LIT(t);
            NEED_IP(1);
            t = *ip++;
        }
    }
eof_found:
    if (t != 1) return -1;
    return (long)(op - out);
#undef NEED_IP
#undef NEED_OP
#undef COPY_LIT
}

static uint32_t rd32(const uint8_t *p) { return p[0] | p[1] << 8 | p[2] << 16 | (uint32_t)p[3] << 24; }
static void wr32(uint8_t *p, uint32_t v) { p[0] = v; p[1] = v >> 8; p[2] = v >> 16; p[3] = v >> 24; }

/* Header fields we need. Returns 0 if the buffer isn't a package this code understands. */
typedef struct
{
    size_t flags_off;      /* package flags */
    size_t comp_off;       /* compression flags; the chunk count follows */
    size_t chunks_off;     /* first chunk entry */
    uint32_t comp_flags;
    uint32_t chunk_count;
} upk_header;

static int upk_read_header(const uint8_t *b, size_t len, upk_header *h)
{
    if (len < 64 || rd32(b) != 0x9E2A83C1u) return 0;
    size_t o = 12;
    int32_t n = (int32_t)rd32(b + o); o += 4;          /* folder name (ANSI FString) */
    if (n < 0 || o + n > len) return 0;
    o += n;
    h->flags_off = o; o += 4;
    o += 11 * 4;                                       /* name/export/import tables etc. */
    o += 16;                                           /* GUID */
    uint32_t gens = rd32(b + o); o += 4;
    if (gens > 1000) return 0;
    o += gens * 12;
    o += 8;                                            /* engine + cooker version */
    h->comp_off = o;
    h->comp_flags = rd32(b + o); o += 4;
    h->chunk_count = rd32(b + o); o += 4;
    h->chunks_off = o;
    if (o + h->chunk_count * 16 > len) return 0;
    return 1;
}

/* Unpacks `in` into a newly malloc'd buffer (*out, *out_len). Returns NULL on success, else an
   error message. LZO only (compression flag 2), which is what this game uses. */
static const char *upk_unpack(const uint8_t *in, size_t in_len, uint8_t **out, size_t *out_len)
{
    upk_header h;
    if (!upk_read_header(in, in_len, &h)) return "not an Unreal package";
    if (h.comp_flags == 0 || h.chunk_count == 0) return "package is not compressed";
    if (h.comp_flags != 2) return "unsupported compression (not LZO)";

    const uint8_t *ch = in + h.chunks_off;
    size_t total = 0, first_comp = (size_t)-1, first_uncomp = (size_t)-1;
    for (uint32_t i = 0; i < h.chunk_count; i++)
    {
        size_t uo = rd32(ch + i * 16), us = rd32(ch + i * 16 + 4), co = rd32(ch + i * 16 + 8);
        if (uo + us > total) total = uo + us;
        if (co < first_comp) first_comp = co;
        if (uo < first_uncomp) first_uncomp = uo;
    }
    size_t table_end = h.chunks_off + h.chunk_count * 16;
    size_t head = h.comp_off + 8;                      /* header up to and incl. the zeroed count */
    size_t rest = first_comp - table_end;              /* header fields after the chunk table */
    if (first_comp > in_len || table_end > first_comp || head + rest > first_uncomp) return "unexpected header layout";

    uint8_t *o = (uint8_t *)calloc(1, total);
    if (!o) return "out of memory";
    memcpy(o, in, h.comp_off);
    wr32(o + h.flags_off, rd32(in + h.flags_off) & ~0x02000000u);   /* PKG_StoreCompressed off */
    wr32(o + h.comp_off, 0);
    wr32(o + h.comp_off + 4, 0);
    memcpy(o + head, in + table_end, rest);

    for (uint32_t i = 0; i < h.chunk_count; i++)
    {
        size_t uo = rd32(ch + i * 16), us = rd32(ch + i * 16 + 4), co = rd32(ch + i * 16 + 8), cs = rd32(ch + i * 16 + 12);
        if (co + cs > in_len || co + 16 > in_len) { free(o); return "chunk outside the file"; }
        const uint8_t *c = in + co;
        if (rd32(c) != 0x9E2A83C1u) { free(o); return "bad chunk signature"; }
        uint32_t block = rd32(c + 4), csum = rd32(c + 8), usum = rd32(c + 12);
        (void)csum;
        if (block == 0 || usum != us) { free(o); return "bad chunk header"; }
        uint32_t blocks = (usum + block - 1) / block;
        const uint8_t *bt = c + 16, *data = bt + blocks * 8;
        size_t written = 0;
        for (uint32_t k = 0; k < blocks; k++)
        {
            uint32_t bc = rd32(bt + k * 8), bu = rd32(bt + k * 8 + 4);
            if (data + bc > in + in_len || written + bu > us) { free(o); return "block outside the chunk"; }
            long got = lzo1x_decompress(data, bc, o + uo + written, bu);
            if (got != (long)bu) { free(o); return "LZO data error"; }
            data += bc;
            written += bu;
        }
    }
    *out = o;
    *out_len = total;
    return NULL;
}

#endif
