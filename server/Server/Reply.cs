using NetworkProtocols;

namespace OMDU.Server;

public static class Reply
{
    // Copies the routing fields from a request onto a response, like the real server did.
    public static T To<T>(BotNetMessage request, T response) where T : BotNetMessage
    {
        response.RequestID = request.RequestID;
        response.SessionToken = request.SessionToken;
        response.SecurityToken = request.SecurityToken;
        return response;
    }

    // For unsolicited pushes that are not answering a specific request.
    public static T Push<T>(Session s, T message) where T : BotNetMessage
    {
        message.RequestID = uint.MaxValue;
        message.SessionToken = s.SessionToken;
        message.SecurityToken = s.SecurityToken;
        return message;
    }
}
