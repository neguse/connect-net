using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace ConnectNet;

/// <summary>
/// Client-side unary interceptor.
/// </summary>
public interface IClientInterceptor
{
    Task<IMessage> InterceptUnaryAsync(
        UnaryRequestContext context,
        Func<UnaryRequestContext, Task<IMessage>> next,
        CancellationToken ct);
}

/// <summary>
/// Server-side unary interceptor. It is not called for streaming RPCs: an interceptor that
/// every RPC has to pass, such as one that checks who is calling, implements
/// <see cref="IStreamingServerInterceptor"/>.
/// </summary>
public interface IServerInterceptor
{
    Task<IMessage> InterceptUnaryAsync(
        UnaryServerContext context,
        Func<UnaryServerContext, Task<IMessage>> next);
}

/// <summary>
/// A server-side interceptor that is called for streaming RPCs as well: server streaming,
/// client streaming and bidirectional streaming.
/// </summary>
public interface IStreamingServerInterceptor : IServerInterceptor
{
    /// <summary>
    /// Wraps one streaming RPC. <paramref name="next"/> runs the interceptors after this one
    /// and then the service, and returns the response messages; nothing runs before they are
    /// read. An exception thrown here, or from the stream returned, ends the RPC with it.
    /// </summary>
    IAsyncEnumerable<IMessage> InterceptStreaming(
        StreamingServerContext context,
        Func<StreamingServerContext, IAsyncEnumerable<IMessage>> next);
}

public class UnaryRequestContext
{
    public string Procedure { get; set; }
    public IMessage Request { get; set; }
    public IDictionary<string, string> Headers { get; set; }

    public UnaryRequestContext(string procedure, IMessage request, IDictionary<string, string> headers)
    {
        Procedure = procedure;
        Request = request;
        Headers = headers;
    }
}

public class StreamingServerContext
{
    public string Procedure { get; }

    /// <summary>
    /// The request messages, which arrive as they are read: one message for a server streaming
    /// RPC. An interceptor that replaces the stream decides what the interceptors after it and
    /// the service read.
    /// </summary>
    public IAsyncEnumerable<IMessage> Requests { get; set; }

    public ConnectContext Context { get; }

    public StreamingServerContext(string procedure, IAsyncEnumerable<IMessage> requests, ConnectContext context)
    {
        Procedure = procedure;
        Requests = requests;
        Context = context;
    }
}

public class UnaryServerContext
{
    public string Procedure { get; }
    public IMessage Request { get; }
    public ConnectContext Context { get; }

    public UnaryServerContext(string procedure, IMessage request, ConnectContext context)
    {
        Procedure = procedure;
        Request = request;
        Context = context;
    }
}
