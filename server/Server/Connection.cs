// One Dashboard connection: packet framing, AES/RSA crypto, compression and dispatch.
//
// Wire format (from the Dashboard's RDBSocket / BotNetBasePacket):
//   [uint32 little-endian length | 0x01000000 if deflate-compressed] [payload]
//   payload = AES-256-CBC(key, iv)( maybe-deflate( serialized BotNetMessage ) )
// The very first client packet (RequestSecurityHandshake) is sent in the clear and carries the
// AES key and IV, each RSA-encrypted (PKCS#1 v1.5) with the public key baked into Assembly-CSharp.dll.
// Every packet after that, in both directions, is AES-encrypted with that same key and IV.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NetworkProtocols;

namespace OMDU.Server;

public sealed class Connection
{
    private const uint CompressedFlag = 0x01000000;
    private static int _nextId;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly int _id = Interlocked.Increment(ref _nextId);

    private byte[] _aesKey;
    private byte[] _aesIv;

    public Session Session { get; }

    public Connection(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        Session = new Session(this);
    }

    private bool Encrypted => _aesKey != null;

    // Where this Dashboard connects from, and the server address it reached us on.
    public System.Net.IPAddress RemoteAddress => (_client.Client?.RemoteEndPoint as System.Net.IPEndPoint)?.Address;
    public System.Net.IPAddress LocalAddress => (_client.Client?.LocalEndPoint as System.Net.IPEndPoint)?.Address;

    public async Task RunAsync()
    {
        Log.Info($"[conn {_id}] Dashboard connected from {_client.Client.RemoteEndPoint}");
        try
        {
            byte[] header = new byte[4];
            while (true)
            {
                if (!await ReadExactly(header)) break;
                uint raw = BitConverter.ToUInt32(header, 0);
                bool compressed = (raw & CompressedFlag) != 0;
                int length = (int)(raw & ~CompressedFlag);
                if (length <= 0 || length > 16 * 1024 * 1024)
                {
                    Log.Error($"[conn {_id}] Bad packet length {length}, closing");
                    break;
                }
                byte[] payload = new byte[length];
                if (!await ReadExactly(payload)) break;

                if (Encrypted) payload = Crypto.AesDecrypt(payload, _aesKey, _aesIv);
                if (compressed) payload = Inflate(payload);

                BotNetMessage msg;
                try { msg = MessageUtil.Deserialize(payload); }
                catch (Exception e)
                {
                    Log.Error($"[conn {_id}] Could not decode packet type {BitConverter.ToUInt32(payload, 0)}: {e.Message}");
                    continue;
                }
                if (msg == null)
                {
                    Log.Warn($"[conn {_id}] Unknown packet type {BitConverter.ToUInt32(payload, 0)}");
                    continue;
                }

                Log.Message("IN ", msg);
                await Dispatch(msg);
            }
        }
        catch (IOException) { }
        catch (Exception e) { Log.Error($"[conn {_id}] {e}"); }
        finally
        {
            Log.Info($"[conn {_id}] Dashboard disconnected");
            Accounts.Disconnected(Session);
            _client.Close();
        }
    }

    private async Task Dispatch(BotNetMessage msg)
    {
        // The key exchange is handled here, because it changes how every later packet is encoded.
        if (msg is RequestSecurityHandshake hs)
        {
            _aesKey = Crypto.RsaDecrypt(hs.SharedKey);
            _aesIv = Crypto.RsaDecrypt(hs.SharedIV);
            Log.Info($"[conn {_id}] Key exchange done (AES key {_aesKey.Length * 8} bit)");
            await Send(Reply.To(msg, new ResponseSecurityHandshake()));
            return;
        }

        Accounts.Enter(Session);   // this connection's account: its save, decks and name
        IEnumerable<BotNetMessage> replies = Handlers.Handle(Session, msg);
        bool handled = false;
        if (replies != null)
        {
            foreach (BotNetMessage r in replies)
            {
                handled = true;
                await Send(r);
            }
        }
        if (!handled && !Handlers.KnownNoReply(msg))
            Log.Unhandled(msg);
    }

    public async Task Send(BotNetMessage msg)
    {
        byte[] data = msg.SerializeMessage();
        Log.CheckRoundTrip(msg, data);
        if (Encrypted) data = Crypto.AesEncrypt(data, _aesKey, _aesIv);
        byte[] frame = new byte[data.Length + 4];
        BitConverter.GetBytes((uint)data.Length).CopyTo(frame, 0);   // we never compress
        data.CopyTo(frame, 4);

        await _sendLock.WaitAsync();
        try { await _stream.WriteAsync(frame); }
        finally { _sendLock.Release(); }
        Log.Message("OUT", msg);
    }

    private async Task<bool> ReadExactly(byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(read));
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static byte[] Inflate(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }
}
