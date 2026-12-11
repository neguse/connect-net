using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace ConnectNet.Client;

/// <summary>
/// A bidirectional streaming RPC. The channel decides what carries it: an HTTP request and
/// response, or a WebSocket.
/// </summary>
public abstract class BidiStreamCall<TReq, TRes> : IDisposable
    where TReq : IMessage<TReq>
    where TRes : IMessage<TRes>, new()
{
    private int _sendClosed;

    private protected BidiStreamCall()
    {
    }

    /// <summary>Send a message to the server.</summary>
    /// <exception cref="InvalidOperationException">The send side was closed with <see cref="CloseSend"/>. The message is not sent, and the call goes on.</exception>
    public Task SendAsync(TReq message)
    {
        if (Volatile.Read(ref _sendClosed) != 0)
            return Task.FromException(new InvalidOperationException("the send side of the call is closed"));
        return SendCoreAsync(message);
    }

    private protected abstract Task SendCoreAsync(TReq message);

    /// <summary>Close the send side without reading responses. Closing it again does nothing.</summary>
    public void CloseSend()
    {
        if (Interlocked.Exchange(ref _sendClosed, 1) == 0)
            CloseSendCore();
    }

    private protected abstract void CloseSendCore();

    /// <summary>Read responses from the server. Does NOT close the send side.</summary>
    public abstract IAsyncEnumerable<TRes> ReadResponsesAsync(CancellationToken ct = default);

    /// <summary>Wait for the response to begin (blocks until the server sends its headers).</summary>
    public abstract Task WaitForResponseAsync();

    /// <summary>Close send side and read all responses. Convenience for CloseSend + ReadResponsesAsync.</summary>
    public async IAsyncEnumerable<TRes> CompleteAndReadAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        CloseSend();
        await foreach (var msg in ReadResponsesAsync(ct).ConfigureAwait(false))
            yield return msg;
    }

    public abstract void Dispose();
}
