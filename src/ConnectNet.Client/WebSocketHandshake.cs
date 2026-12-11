using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
#if NET8_0_OR_GREATER
using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
#endif

namespace ConnectNet.Client;

/// <summary>
/// Connects the WebSocket of an RPC. A redirect of the handshake must not be followed: the
/// request headers that follow in M would go to a host the caller did not name.
/// </summary>
internal static class WebSocketHandshake
{
#if NET8_0_OR_GREATER
    /// <summary>The proxy a <see cref="ClientWebSocketOptions"/> starts with: it stands for the system's.</summary>
    private static readonly IWebProxy? SystemProxy = InitialProxy();

    /// <summary>
    /// On .NET, ClientWebSocket sends the handshake through a handler of its own that follows
    /// redirects and discards the response of a refused handshake, and it has no option for
    /// either. The handshake goes through this handler instead, set up from the same options.
    /// </summary>
    internal static async Task ConnectAsync(ClientWebSocket socket, Uri uri, int maxResponseBytes, CancellationToken ct)
    {
        using var handler = new RefusalRecorder(CreateHandler(socket.Options), maxResponseBytes);
        using var invoker = new HttpMessageInvoker(handler);
        try
        {
            await socket.ConnectAsync(uri, invoker, ct).ConfigureAwait(false);
        }
        catch (WebSocketException) when (handler.Refusal != null)
        {
            throw handler.Refusal;
        }
    }

    /// <summary>
    /// Moves the options that configure a connection to a handler, as ClientWebSocket does for
    /// its own. It accepts none of them next to a handler it is given.
    /// </summary>
    private static SocketsHttpHandler CreateHandler(ClientWebSocketOptions options)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            UseCookies = options.Cookies != null,
        };
        if (options.Cookies != null)
            handler.CookieContainer = options.Cookies;
        handler.SslOptions.RemoteCertificateValidationCallback = options.RemoteCertificateValidationCallback;
        if (options.ClientCertificates.Count > 0)
            handler.SslOptions.ClientCertificates = new X509CertificateCollection(options.ClientCertificates);
        if (options.UseDefaultCredentials)
            handler.Credentials = CredentialCache.DefaultCredentials;
        else if (options.Credentials != null)
            handler.Credentials = options.Credentials;
        if (options.Proxy == null)
            handler.UseProxy = false;
        else if (!ReferenceEquals(options.Proxy, SystemProxy))
            handler.Proxy = options.Proxy;

        options.Cookies = null;
        options.RemoteCertificateValidationCallback = null;
        options.ClientCertificates = new X509CertificateCollection();
        options.UseDefaultCredentials = false;
        options.Credentials = null;
        options.Proxy = null;
        return handler;
    }

    private static IWebProxy? InitialProxy()
    {
        using var socket = new ClientWebSocket();
        return socket.Options.Proxy;
    }

    /// <summary>
    /// Keeps what a server answered instead of 101: a Connect error in the body, or else the
    /// error its HTTP status stands for.
    /// </summary>
    private sealed class RefusalRecorder : DelegatingHandler
    {
        private readonly int _maxResponseBytes;

        internal RefusalRecorder(HttpMessageHandler inner, int maxResponseBytes)
            : base(inner)
        {
            _maxResponseBytes = maxResponseBytes;
        }

        internal ConnectException? Refusal { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.SwitchingProtocols)
            {
                var body = await ConnectChannel.ReadBoundedAsync(response.Content, _maxResponseBytes, ct).ConfigureAwait(false);
                Refusal = ConnectChannel.ParseErrorResponse((ReadOnlyMemory<byte>)body, (int)response.StatusCode);
            }
            return response;
        }
    }
#else
    /// <summary>
    /// On .NET Standard the WebSocket performs the handshake itself. Unity's does not follow
    /// redirects, and reports a refused handshake without its status. A .NET runtime older
    /// than 8 runs this build too, and its WebSocket follows redirects with no option to stop it.
    /// </summary>
    internal static Task ConnectAsync(ClientWebSocket socket, Uri uri, int maxResponseBytes, CancellationToken ct)
        => socket.ConnectAsync(uri, ct);
#endif
}
