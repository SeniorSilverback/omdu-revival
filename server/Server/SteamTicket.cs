// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Checks the Steam session ticket the Dashboard sends with every login (SteamLoginRequest.AuthToken,
// from ISteamUser::GetAuthSessionTicket, as hex). Asking Steam to validate a ticket needs the game
// publisher's key, so instead we check the part of it Steam signs: the app ownership ticket, signed
// with Steam's public "system" key (RSA-SHA1). It holds the Steam account, the app, when it expires
// and the public IP Steam saw. A login that claims another Steam account can't produce one.
//
// Layout (SteamKit's steam3_appticket.hsl; as read by DoctorMcKay's steam-appticket, MIT):
//   u32 20 | u64 GC token | u64 SteamID | u32 time | u32 24 | 8 unknown | u32 external IP | 4 filler
//   | u32 connected ms | u32 connections | u32 section length | ownership ticket | 128-byte signature
//   ownership ticket: u32 length (itself included) | u32 version | u64 SteamID | u32 app | u32 ext IP
//   | u32 int IP | u32 flags | u32 issued | u32 expires | licenses | DLC | u16 reserved
using System;
using System.Net;
using System.Security.Cryptography;

namespace OMDU.Server;

public sealed class SteamTicket
{
    public ulong SteamId;
    public uint AppId;
    public IPAddress ExternalIp;                // the public IP Steam saw when it issued the ticket
    public DateTime Issued, Expires;
    public bool SignatureValid;
    public string Problem;                      // why it isn't usable (null: fine)

    // Steam's public "system" key (the one that signs app ownership tickets).
    const string SteamSystemKey =
        "MIGdMA0GCSqGSIb3DQEBAQUAA4GLADCBhwKBgQDf7BrWLBBmLBc1OhSwfFkRf53T" +
        "2Ct64+AVzRkeRuh7h3SiGEYxqQMUeYKO6UWiSRKpI2hzic9pobFhRr3Bvr/WARvY" +
        "gdTckPv+T1JzZsuVcNfFjrocejN1oWI0Rrtgt4Bo+hOneoo3S57G9F1fOpn5nsQ6" +
        "6WOiu4gZKODnFMBCiQIBEQ==";

    static readonly RSA Key = MakeKey();
    static RSA MakeKey()
    {
        var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(SteamSystemKey), out _);
        return rsa;
    }

    public const uint OmduAppId = 427270;

    // Whether a login from this connection may use this Steam account. Every login needs a ticket
    // Steam signed, for this game, unexpired, for that Steam account; over the internet it must also
    // have been issued to the IP the login comes from (so a ticket someone got hold of can't be used
    // from elsewhere). Logins from this PC need one too: a tunnel or proxy on this PC makes outside
    // connections look local (config TrustLocalLogins, for tests only). Returns null if fine, else why not.
    public static string Refuse(Session s, ulong steamId, string authToken)
    {
        IPAddress remote = Net.V4(s.Connection.RemoteAddress);
        if (remote != null && IPAddress.IsLoopback(remote) && ServerConfig.Current.TrustLocalLogins) return null;
        if (!ServerConfig.Current.VerifySteamLogins) return null;
        SteamTicket t = Check(authToken);
        if (t.Problem != null) return t.Problem;
        if (t.SteamId != steamId) return $"ticket is for Steam ID {t.SteamId}, not {steamId}";
        if (t.AppId != OmduAppId) return $"ticket is for app {t.AppId}";
        if (t.Expires < DateTime.UtcNow) return $"ticket expired {t.Expires:u} (restart Steam to get a new one)";
        if (ServerConfig.Current.LoginIpMatch && remote != null && !IPAddress.IsLoopback(remote) && !Net.IsPrivate(remote) && !remote.Equals(t.ExternalIp))
            return $"Steam issued the ticket to {t.ExternalIp} but the login comes from {remote} (restart Steam if the IP changed; " +
                   "a VPN or an internet provider that shares addresses can also cause this; or set LoginIpMatch to false in config.json)";
        return null;
    }

    // Parses and checks a ticket given as hex (the Dashboard pads it with zeros; they're ignored).
    public static SteamTicket Check(string hex)
    {
        var t = new SteamTicket();
        byte[] b;
        try
        {
            hex = (hex ?? "").Trim();
            if (hex.Length < 64 || hex.Length % 2 != 0 || hex.Length > 8192) { t.Problem = "no ticket"; return t; }
            b = Convert.FromHexString(hex);
        }
        catch { t.Problem = "ticket is not hex"; return t; }

        try
        {
            int o = 0;
            uint U32() { uint v = BitConverter.ToUInt32(b, o); o += 4; return v; }
            ulong U64() { ulong v = BitConverter.ToUInt64(b, o); o += 8; return v; }
            ushort U16() { ushort v = BitConverter.ToUInt16(b, o); o += 2; return v; }

            int end = b.Length;
            if (BitConverter.ToUInt32(b, 0) == 20)
            {
                o = 4 + 8 + 8 + 4;                                   // GC token section
                if (U32() != 24) { t.Problem = "bad session header"; return t; }
                o += 8 + 4 + 4 + 4 + 4;                              // session header
                uint section = U32();
                end = o + (int)section;
                if (section < 40 || end > b.Length) { t.Problem = "bad ticket length"; return t; }
            }
            int own = o;
            uint ownLen = U32();
            if (ownLen < 40 || own + ownLen + 128 > end) { t.Problem = "no signed ownership ticket"; return t; }
            U32();                                                   // version
            t.SteamId = U64();
            t.AppId = U32();
            uint ext = U32();
            t.ExternalIp = new IPAddress(new[] { (byte)(ext >> 24), (byte)(ext >> 16), (byte)(ext >> 8), (byte)ext });
            U32(); U32();                                            // internal IP, flags
            t.Issued = DateTimeOffset.FromUnixTimeSeconds(U32()).UtcDateTime;
            t.Expires = DateTimeOffset.FromUnixTimeSeconds(U32()).UtcDateTime;
            ushort lic = U16(); o += 4 * lic;
            ushort dlc = U16();
            for (int i = 0; i < dlc; i++) { o += 4; ushort n = U16(); o += 4 * n; }
            U16();                                                   // reserved
            if (o != own + ownLen) { t.Problem = "malformed ownership ticket"; return t; }
            var signature = new ReadOnlySpan<byte>(b, own + (int)ownLen, 128);
            t.SignatureValid = Key.VerifyData(new ReadOnlySpan<byte>(b, own, (int)ownLen), signature,
                                              HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
            if (!t.SignatureValid) t.Problem = "signature is not Steam's";
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { t.Problem = "malformed ticket"; }
        return t;
    }
}
