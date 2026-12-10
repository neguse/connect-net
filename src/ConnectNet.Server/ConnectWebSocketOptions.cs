using System;
using System.Collections.Generic;

namespace ConnectNet.Server;

/// <summary>
/// WebSocket streaming for the Connect protocol: client streaming and bidi streaming RPCs
/// over a WebSocket, for clients that cannot stream a request body over HTTP, such as browsers
/// and HTTP/1.1-only stacks. Unary and server streaming RPCs stay on HTTP.
/// </summary>
/// <remarks>
/// The handshake is an HTTP/1.1 upgrade, so the listener must offer HTTP/1.1. HTTP middleware
/// sees only the handshake: authenticate an RPC in the service method, from the request
/// headers of its <see cref="ConnectContext"/>.
/// </remarks>
public class ConnectWebSocketOptions
{
    /// <summary>
    /// When true, client streaming and bidi streaming procedures accept a WebSocket upgrade on
    /// their usual path. Defaults to false.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The request headers a client may send in its first WebSocket message, where it puts
    /// them because a browser cannot set headers on the handshake. A header that is not
    /// listed fails the RPC. Empty by default; names match ignoring case. Reserved names, such
    /// as <c>cookie</c> or any name starting with <c>connect-</c>, are refused even when listed.
    /// </summary>
    /// <remarks>
    /// Any client can set a listed header. Never list a header that a proxy sets to identify
    /// the user.
    /// </remarks>
    public ISet<string> AllowedHeaders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The origins of web pages that may open a WebSocket from another origin, each a whole
    /// origin such as <c>https://app.example.com</c>. Browsers send a WebSocket handshake
    /// without a CORS preflight and attach the user's cookies, so by default a handshake is
    /// accepted only when the host and port of its Origin header match its Host header. A
    /// handshake without an Origin header does not come from a browser and is always accepted.
    /// </summary>
    public ISet<string> AllowedOrigins { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How often the server pings an open connection, so that proxies and load balancers do
    /// not close it as idle. Defaults to 30 seconds; <see cref="TimeSpan.Zero"/> disables pings.
    /// </summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(30);
}
