using System;
using System.Threading;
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
    private int _sendClosed;

    private protected ClientStreamCall()
    {
    }

    /// <summary>Send a message to the server.</summary>
    /// <exception cref="InvalidOperationException">The call was closed with <see cref="CloseAndReceiveAsync"/>. The message is not sent.</exception>
    public Task SendAsync(TReq message)
    {
        if (Volatile.Read(ref _sendClosed) != 0)
            return Task.FromException(new InvalidOperationException("the send side of the call is closed"));
        return SendCoreAsync(message);
    }

    private protected abstract Task SendCoreAsync(TReq message);

    /// <summary>Close the send side and wait for the response.</summary>
    /// <exception cref="InvalidOperationException">The call was closed before. It has one response, which the first close received.</exception>
    public Task<TRes> CloseAndReceiveAsync()
    {
        if (Interlocked.Exchange(ref _sendClosed, 1) != 0)
            return Task.FromException<TRes>(new InvalidOperationException("the call is already closed"));
        return CloseAndReceiveCoreAsync();
    }

    private protected abstract Task<TRes> CloseAndReceiveCoreAsync();

    public abstract void Dispose();
}
