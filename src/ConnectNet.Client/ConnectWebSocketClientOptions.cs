using System;
using System.Net.WebSockets;

namespace ConnectNet.Client;

/// <summary>
/// WebSocket streaming for a channel. It carries client streaming and bidi streaming RPCs
/// over HTTP/1.1, where a request body cannot stream. Unary and server streaming RPCs stay
/// on HTTP.
/// </summary>
public sealed class ConnectWebSocketClientOptions
{
    /// <summary>
    /// Sends client streaming and bidi streaming RPCs over a WebSocket, one connection per
    /// RPC. The server must have WebSocket streaming enabled.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Configures each WebSocket before it connects: certificates, a proxy, the keep-alive
    /// interval. The channel's HttpClient plays no part in a WebSocket.
    /// </summary>
    public Action<ClientWebSocketOptions>? Configure { get; set; }
}
