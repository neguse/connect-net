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
    private protected BidiStreamCall()
    {
    }

    public abstract Task SendAsync(TReq message);

    /// <summary>Close the send side without reading responses.</summary>
    public abstract void CloseSend();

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
