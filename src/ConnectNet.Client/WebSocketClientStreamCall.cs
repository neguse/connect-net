using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace ConnectNet.Client;

/// <summary>
/// A client streaming RPC on a WebSocket. Unlike over HTTP, each message leaves when it is
/// sent.
/// </summary>
internal sealed class WebSocketClientStreamCall<TReq, TRes> : ClientStreamCall<TReq, TRes>
    where TReq : IMessage<TReq>
    where TRes : IMessage<TRes>, new()
{
    private readonly WebSocketCall<TReq, TRes> _call;

    internal WebSocketClientStreamCall(WebSocketCall<TReq, TRes> call)
    {
        _call = call;
    }

    private protected override Task SendCoreAsync(TReq message) => _call.SendAsync(message);

    private protected override async Task<TRes> CloseAndReceiveCoreAsync()
    {
        try
        {
            await _call.CloseSendAsync().ConfigureAwait(false);
        }
        catch (ConnectException)
        {
            // The call ended before C could be sent. Its outcome is read below: a server may
            // answer without waiting for the end of the requests.
        }

        // The call fails unless exactly one message arrives, so the second read is the outcome.
        var (_, message) = await _call.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        await _call.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        return message;
    }

    public override void Dispose() => _call.Dispose();
}
