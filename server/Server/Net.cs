// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// The address a player's game reaches this server's PC at (for matches hosted on this PC):
//   - a player on this PC: 127.0.0.1;
//   - on the home network or Tailscale: the address they reached this server at;
//   - over the internet: config PublicAddress (behind a router this server only sees its home
//     network address, which they can't reach). It may be a name (dynamic DNS); it's looked up.
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace OMDU.Server;

public static class Net
{
    public static uint ServerAddressFor(Session player)
    {
        IPAddress remote = V4(player.Connection.RemoteAddress);
        IPAddress a;
        if (remote == null || IPAddress.IsLoopback(remote)) a = IPAddress.Loopback;
        else if (IsPrivate(remote)) a = V4(player.Connection.LocalAddress);
        else
        {
            a = Public();
            if (a == null)
            {
                a = V4(player.Connection.LocalAddress);
                Log.Warn($"A player connects over the internet ({remote}) but config PublicAddress is not set; " +
                         $"their game is sent to {a}, which they may not reach. Set PublicAddress to your public IP or DNS name.");
            }
        }
        return Pack(a ?? IPAddress.Loopback);
    }

    public static uint Pack(IPAddress a)
    {
        byte[] b = V4(a)?.GetAddressBytes();
        return b != null && b.Length == 4 ? BitConverter.ToUInt32(b, 0) : 0x0100007Fu;
    }

    public static IPAddress V4(IPAddress a) => a != null && a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    // Home networks, link-local, and 100.64.0.0/10 (Tailscale, carrier NAT).
    public static bool IsPrivate(IPAddress a)
    {
        a = V4(a);
        if (a == null || a.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    static IPAddress _public;
    static string _publicFor;
    static DateTime _publicAt;

    // config PublicAddress as an IPv4 address (a name is looked up, at most once a minute).
    static IPAddress Public()
    {
        string s = (ServerConfig.Current.PublicAddress ?? "").Trim();
        if (s == "") return null;
        if (IPAddress.TryParse(s, out IPAddress ip)) return V4(ip);
        if (s == _publicFor && DateTime.UtcNow - _publicAt < TimeSpan.FromMinutes(1)) return _public;
        try { _public = Dns.GetHostAddresses(s).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork); }
        catch (Exception e) { Log.Warn($"PublicAddress {s}: lookup failed ({e.Message})"); _public = null; }
        _publicFor = s; _publicAt = DateTime.UtcNow;
        return _public;
    }
}
