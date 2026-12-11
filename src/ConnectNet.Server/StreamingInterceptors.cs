using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet;
using Google.Protobuf;

namespace ConnectNet.Server;

/// <summary>
/// Runs a streaming RPC through the configured interceptors that take streaming RPCs. Each
/// kind of RPC is given to them as request messages in and response messages out; a server
/// streaming RPC has one request message, a client streaming RPC one response message.
/// Without such an interceptor the service is called as it is.
/// </summary>
internal static class StreamingInterceptors
{
    public static IAsyncEnumerable<IMessage> ServerStream(
        ConnectServerOptions? options,
        string procedure,
        Func<object, IMessage, ConnectContext, IAsyncEnumerable<IMessage>> handler,
        object service,
        IMessage request,
        ConnectContext context)
    {
        if (!Any(options))
            return handler(service, request, context);
        return Run(options!, new StreamingServerContext(procedure, One(request), context), Serve);

        async IAsyncEnumerable<IMessage> Serve(StreamingServerContext ctx)
        {
            var single = await SingleAsync(ctx.Requests, "request", ctx.Context.CancellationToken).ConfigureAwait(false);
            await foreach (var message in handler(service, single, ctx.Context).WithCancellation(ctx.Context.CancellationToken).ConfigureAwait(false))
                yield return message;
        }
    }

    public static Task<IMessage> ClientStream(
        ConnectServerOptions? options,
        string procedure,
        Func<object, IAsyncEnumerable<IMessage>, ConnectContext, Task<IMessage>> handler,
        object service,
        IAsyncEnumerable<IMessage> requests,
        ConnectContext context)
    {
        if (!Any(options))
            return handler(service, requests, context);
        var responses = Run(options!, new StreamingServerContext(procedure, requests, context), Serve);
        return SingleAsync(responses, "response", context.CancellationToken);

        async IAsyncEnumerable<IMessage> Serve(StreamingServerContext ctx)
        {
            yield return await handler(service, ctx.Requests, ctx.Context).ConfigureAwait(false);
        }
    }

    public static IAsyncEnumerable<IMessage> Bidi(
        ConnectServerOptions? options,
        string procedure,
        Func<object, IAsyncEnumerable<IMessage>, ConnectContext, IAsyncEnumerable<IMessage>> handler,
        object service,
        IAsyncEnumerable<IMessage> requests,
        ConnectContext context)
    {
        if (!Any(options))
            return handler(service, requests, context);
        return Run(options!, new StreamingServerContext(procedure, requests, context), ctx => handler(service, ctx.Requests, ctx.Context));
    }

    private static bool Any(ConnectServerOptions? options)
    {
        if (options == null)
            return false;
        foreach (var interceptor in options.Interceptors)
        {
            if (interceptor is IStreamingServerInterceptor)
                return true;
        }
        return false;
    }

    /// <summary>The first interceptor configured is the outermost, as for a unary RPC.</summary>
    private static IAsyncEnumerable<IMessage> Run(
        ConnectServerOptions options,
        StreamingServerContext context,
        Func<StreamingServerContext, IAsyncEnumerable<IMessage>> service)
    {
        var chain = service;
        for (int i = options.Interceptors.Count - 1; i >= 0; i--)
        {
            if (options.Interceptors[i] is IStreamingServerInterceptor interceptor)
            {
                var next = chain;
                chain = ctx => interceptor.InterceptStreaming(ctx, next);
            }
        }
        return chain(context);
    }

    private static async IAsyncEnumerable<IMessage> One(IMessage message)
    {
        yield return message;
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// The one message of <paramref name="messages"/>. An interceptor that hands on another
    /// number of them has broken the RPC, which is the server's fault and not the caller's.
    /// </summary>
    private static async Task<IMessage> SingleAsync(IAsyncEnumerable<IMessage> messages, string what, CancellationToken ct)
    {
        IMessage? single = null;
        await foreach (var message in messages.WithCancellation(ct).ConfigureAwait(false))
        {
            if (single != null)
                throw new ConnectException(ConnectCode.Internal, $"an interceptor handed on more than one {what} message");
            single = message;
        }
        return single ?? throw new ConnectException(ConnectCode.Internal, $"an interceptor handed on no {what} message");
    }
}
