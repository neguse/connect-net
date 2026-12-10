using System;
using System.Threading.Tasks;
using Google.Protobuf;

namespace ConnectNet.Client;

/// <summary>
/// A client streaming RPC. The channel decides what carries it: an HTTP request and response,
/// or a WebSocket.
/// </summary>
public abstract class ClientStreamCall<TReq, TRes> : IDisposable
    where TReq : IMessage<TReq>
    where TRes : IMessage<TRes>, new()
{
    private protected ClientStreamCall()
    {
    }

    public abstract Task SendAsync(TReq message);

    public abstract Task<TRes> CloseAndReceiveAsync();

    public abstract void Dispose();
}
