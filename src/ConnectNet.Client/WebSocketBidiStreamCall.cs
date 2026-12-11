using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace ConnectNet.Client;

/// <summary>A bidi streaming RPC on a WebSocket.</summary>
internal sealed class WebSocketBidiStreamCall<TReq, TRes> : BidiStreamCall<TReq, TRes>
    where TReq : IMessage<TReq>
    where TRes : IMessage<TRes>, new()
{
    private readonly WebSocketCall<TReq, TRes> _call;

    internal WebSocketBidiStreamCall(WebSocketCall<TReq, TRes> call)
    {
        _call = call;
    }

    private protected override Task SendCoreAsync(TReq message) => _call.SendAsync(message);

    private protected override void CloseSendCore()
    {
        // When C cannot be sent the call has ended, and reading the responses says why.
        _ = _call.CloseSendAsync().ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public override async IAsyncEnumerable<TRes> ReadResponsesAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        while (true)
        {
            var (hasMessage, message) = await _call.ReadAsync(ct).ConfigureAwait(false);
            if (!hasMessage)
                yield break;
            yield return message;
        }
    }

    public override Task WaitForResponseAsync() => _call.WaitForResponseAsync();

    public override void Dispose() => _call.Dispose();
}
