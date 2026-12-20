using NetworkProtocols;

namespace OMDU.Server;

// Per-connection state. Grows as we implement more of the Dashboard.
public sealed class Session
{
    public Connection Connection { get; }
    public ulong SessionToken { get; set; }
    public ulong SecurityToken { get; set; }
    public ulong AccountSUID { get; set; } = 1;
    public string Name { get; set; } = "Player";
    public Lobby Lobby { get; set; }
    public Party Party { get; set; }        // friends-list party, between matches
    public Accounts.Account Account { get; set; }   // set at login
    public ulong SteamId { get; set; }

    public Session(Connection connection) { Connection = connection; }

    public void Remember(BotNetMessage m)
    {
        if (m.SessionToken != 0) SessionToken = m.SessionToken;
        if (m.SecurityToken != 0) SecurityToken = m.SecurityToken;
    }
}
