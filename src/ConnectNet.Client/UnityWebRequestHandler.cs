#if UNITY_2021_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace ConnectNet.Client
{
    /// <summary>
    /// HttpMessageHandler implementation backed by UnityWebRequest, which is there wherever
    /// Unity runs. A request is sent whole and its response is read while it arrives, which
    /// carries Unary, Server Streaming and Client Streaming RPCs. A Bidi Streaming call gets
    /// no response before it has closed its request: for one use WebSocket streaming, or
    /// HTTP/2 with YetAnotherHttpHandler.
    /// In a WebGL player prefer WebGLFetchHandler, which is not held to what UnityWebRequest
    /// can do there.
    /// </summary>
    /// <remarks>
    /// The response is handed over when its body starts to arrive, or when it ends without one,
    /// and the body is read while it arrives, so a limit on its size applies before the rest is
    /// received. What has arrived and has not been read yet is held in memory, up to
    /// <see cref="MaxBufferedBytes"/>.
    /// In a WebGL player no timer of the runtime fires, so the cancellation the channel schedules
    /// for a call's deadline never comes. There the deadline is given to UnityWebRequest as its
    /// timeout, which counts whole seconds: the request ends at the deadline rounded up.
    /// </remarks>
    public class UnityWebRequestHandler : HttpMessageHandler
    {
        /// <summary>
        /// The most of a response body that is held between its arrival and its reading.
        /// UnityWebRequest cannot slow a server down, so a response that gets further ahead of
        /// its reader than this fails with <see cref="ConnectCode.ResourceExhausted"/>. Defaults
        /// to 16 MiB. Keep it at or above the largest response the channel accepts
        /// (<see cref="ConnectChannelOptions.MaxResponseBytes"/>).
        /// </summary>
        public int MaxBufferedBytes { get; set; } = 16 * 1024 * 1024;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var method = request.Method.Method;
            var url = request.RequestUri?.ToString() ?? throw new ArgumentNullException(nameof(request.RequestUri));

            byte[]? body = null;
            string? contentType = null;
            List<KeyValuePair<string, string>>? contentHeaders = null;
            if (request.Content != null)
            {
                body = await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                contentType = request.Content.Headers.ContentType?.ToString();
                // Forward the remaining content headers (notably Content-Encoding for
                // compressed unary requests). Content-Type is applied separately and
                // Content-Length is computed by UnityWebRequest itself.
                foreach (var header in request.Content.Headers)
                {
                    if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                        || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    contentHeaders ??= new List<KeyValuePair<string, string>>();
                    contentHeaders.Add(new KeyValuePair<string, string>(header.Key, string.Join(",", header.Value)));
                }
            }

            var timeoutSeconds = TimeoutSeconds(request);
            var exchange = new Exchange(SynchronizationContext.Current, MaxBufferedBytes);

            // Hook cancellation outside the exchange so a cancel that arrives before the
            // request is even posted still fails the awaiter instead of hanging forever.
            using var canceled = cancellationToken.Register(() => exchange.Cancel(cancellationToken));

            exchange.OnMainThread(() => exchange.Start(url, method, body, contentType, contentHeaders, request.Headers, timeoutSeconds));

            return await exchange.Response.ConfigureAwait(false);
        }

        /// <summary>
        /// The time a Connect call gives itself, which it states in Connect-Timeout-Ms, as
        /// UnityWebRequest counts it: in whole seconds, where zero is no timeout.
        /// </summary>
        private static int TimeoutSeconds(HttpRequestMessage request)
        {
            if (request.Headers.TryGetValues("Connect-Timeout-Ms", out var values))
            {
                foreach (var value in values)
                {
                    if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds))
                    {
                        var seconds = milliseconds / 1000 + (milliseconds % 1000 == 0 ? 0 : 1);
                        return (int)Math.Min(Math.Max(seconds, 1), int.MaxValue);
                    }
                }
            }
            return 0;
        }

        private static TaskCompletionSource<T> NewSource<T>()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new TaskCompletionSource<T>();
#else
            return new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
#endif
        }

        // WebGL has no thread pool. The continuations of ConfigureAwait(false) awaits, here and in
        // HttpClient, run inline only when no SynchronizationContext is current; otherwise they
        // are queued to the pool and never run. The caller's own await still resumes on its context.
        private static void Complete(Action complete)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                complete();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(context);
            }
#else
            complete();
#endif
        }

        /// <summary>
        /// One request and its response. The UnityWebRequest is only touched through
        /// <see cref="OnMainThread"/>.
        /// </summary>
        private sealed class Exchange
        {
            private readonly TaskCompletionSource<HttpResponseMessage> _response = NewSource<HttpResponseMessage>();
            private readonly SynchronizationContext? _context;
            private readonly ResponseStream _body;

            // The request while it runs.
            private UnityWebRequest? _request;

            public Exchange(SynchronizationContext? context, int maxBufferedBytes)
            {
                _context = context;
                _body = new ResponseStream(maxBufferedBytes, Abandon);
            }

            public Task<HttpResponseMessage> Response => _response.Task;

            public void OnMainThread(Action action)
            {
                if (_context != null)
                {
                    _context.Post(static state => ((Action)state!)(), action);
                }
                else
                {
                    // No sync context (e.g., background thread in Editor). Best effort.
                    action();
                }
            }

            public void Cancel(CancellationToken cancellationToken)
            {
                var canceled = false;
                Complete(() => canceled = _response.TrySetCanceled(cancellationToken));

                // A response that was handed over belongs to its reader, who ends the request
                // by disposing it.
                if (canceled)
                {
                    Abandon();
                }
            }

            private void Abandon() => OnMainThread(() => _request?.Abort());

            public void Start(
                string url, string method, byte[]? body, string? contentType,
                List<KeyValuePair<string, string>>? contentHeaders,
                HttpRequestHeaders requestHeaders, int timeoutSeconds)
            {
                if (_response.Task.IsCompleted)
                {
                    // Canceled before the request could start.
                    return;
                }

                try
                {
                    var request = new UnityWebRequest(url, method);
                    _request = request;
                    if (body != null)
                    {
                        request.uploadHandler = new UploadHandlerRaw(body);
                    }
                    request.downloadHandler = new Receiver(Receive);

                    // Do not follow redirects. ConnectChannel pins every request to the channel's
                    // origin, and following a peer-chosen Location would replay the request — call
                    // credentials included — against a host the caller never configured, then hand
                    // that host's body back as the RPC response. The 3xx is surfaced to the Connect
                    // layer instead, matching the no-redirect posture of the SocketsHttpHandler path.
                    // (On WebGL the browser handles redirects itself and this has no effect.)
                    request.redirectLimit = 0;

                    // Set headers. UnityWebRequest.SetRequestHeader throws on CR/LF in either name or
                    // value; we keep that behavior intact (defends against header smuggling on Unity).
                    foreach (var header in requestHeaders)
                    {
                        request.SetRequestHeader(header.Key, string.Join(",", header.Value));
                    }
                    if (contentType != null)
                    {
                        request.SetRequestHeader("Content-Type", contentType);
                    }
                    if (contentHeaders != null)
                    {
                        foreach (var header in contentHeaders)
                        {
                            request.SetRequestHeader(header.Key, header.Value);
                        }
                    }

                    // The browser's timer, which UnityWebRequest uses there, is the one that fires
                    // in a WebGL player. Elsewhere the call is canceled at its deadline.
                    if (Application.platform == RuntimePlatform.WebGLPlayer)
                    {
                        request.timeout = timeoutSeconds;
                    }

                    request.SendWebRequest().completed += _ => End(request);
                }
                catch (Exception ex)
                {
                    // The request did not start, so nothing will end it.
                    _request?.Dispose();
                    _request = null;
                    Fail(ex);
                }
            }

            private void Receive(byte[] data, int length)
            {
                if (!_body.Write(data, length))
                {
                    // The body failed its reader, who has yet to find out. Nothing more of it
                    // is wanted.
                    _request!.Abort();
                }

                // The status and the headers are in by the time the body starts.
                if (!_response.Task.IsCompleted)
                {
                    try
                    {
                        HandOver(_request!);
                    }
                    catch (Exception ex)
                    {
                        Fail(ex);
                        _request!.Abort();
                    }
                }
            }

            private void End(UnityWebRequest request)
            {
                try
                {
                    // Surface network-level failures the same way HttpClient does, so the upper
                    // layer can normalize them to ConnectException(Unavailable). ProtocolError is
                    // an HTTP status response and flows through the normal response path below.
                    // A 3xx under redirectLimit=0 is reported as ProtocolError by some Unity
                    // versions and as a ConnectionError ("Redirect limit exceeded") by others;
                    // either way the response carries the redirect's status code, so it is routed
                    // to the response path below rather than reported as a transport failure.
                    var isBlockedRedirect = request.result == UnityWebRequest.Result.ConnectionError
                        && request.responseCode >= 300 && request.responseCode < 400;
                    Exception? failure = null;
                    if (!isBlockedRedirect
                        && (request.result == UnityWebRequest.Result.ConnectionError
                            || request.result == UnityWebRequest.Result.DataProcessingError))
                    {
                        failure = new HttpRequestException(
                            $"UnityWebRequest failed ({request.result}): {request.error}");
                    }

                    if (failure != null)
                    {
                        Complete(() => _response.TrySetException(failure));
                    }
                    else if (!_response.Task.IsCompleted)
                    {
                        HandOver(request);
                    }
                    _body.End(failure);
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
                finally
                {
                    // Always dispose the native handle, even on cancel / exception paths.
                    _request = null;
                    request.Dispose();
                }
            }

            private void Fail(Exception failure)
            {
                Complete(() => _response.TrySetException(failure));
                _body.End(failure);
            }

            private void HandOver(UnityWebRequest request)
            {
                var response = new HttpResponseMessage((HttpStatusCode)request.responseCode)
                {
                    Content = new StreamContent(_body),
                };

                var responseHeaders = request.GetResponseHeaders();
                if (responseHeaders != null)
                {
                    foreach (var kvp in responseHeaders)
                    {
                        if (kvp.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            response.Content.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                        }
                        else if (kvp.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)
                            || kvp.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            // UnityWebRequest hands the body over decoded, so these two no longer
                            // describe it. A Content-Encoding left in place would have the upper
                            // layer decode the body a second time.
                        }
                        else
                        {
                            response.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                        }
                    }
                }

                Complete(() => _response.TrySetResult(response));
            }
        }

        private sealed class Receiver : DownloadHandlerScript
        {
            private readonly Action<byte[], int> _receive;

            public Receiver(Action<byte[], int> receive)
                : base(new byte[16 * 1024])
            {
                _receive = receive;
            }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data != null && dataLength > 0)
                {
                    _receive(data, dataLength);
                }
                return true;
            }
        }

        /// <summary>
        /// The response body: written on the main thread as UnityWebRequest receives it, read by
        /// whoever holds the response.
        /// </summary>
        private sealed class ResponseStream : Stream
        {
            private readonly object _gate = new object();
            private readonly int _capacity;
            private readonly Action _abandon;
            private byte[] _buffer = Array.Empty<byte>();
            private int _start;
            private int _count;
            private bool _ended;
            private Exception? _failure;
            private bool _disposed;

            // Completed when there is something new for a read that found nothing.
            private TaskCompletionSource<bool>? _arrival;

            /// <param name="capacity">The most bytes held unread.</param>
            /// <param name="abandon">Called when the stream is disposed before the body ended.</param>
            public ResponseStream(int capacity, Action abandon)
            {
                _capacity = capacity;
                _abandon = abandon;
            }

            /// <returns>False when the body takes no more: it ended, failed, or was disposed.</returns>
            public bool Write(byte[] data, int length)
            {
                bool taken;
                lock (_gate)
                {
                    if (_disposed || _ended)
                    {
                        return false;
                    }
                    taken = length <= _capacity - _count;
                    if (taken)
                    {
                        Append(data, length);
                    }
                    else
                    {
                        _ended = true;
                        _failure = new ConnectException(
                            ConnectCode.ResourceExhausted,
                            $"the response arrived faster than it was read: more than {_capacity} bytes were waiting");
                        _buffer = Array.Empty<byte>();
                        _start = 0;
                        _count = 0;
                    }
                }
                Wake();
                return taken;
            }

            private void Append(byte[] data, int length)
            {
                if (_start + _count + length > _buffer.Length)
                {
                    var roomy = _buffer;
                    if (_count + length > _buffer.Length)
                    {
                        roomy = new byte[Math.Max(Math.Min(_buffer.Length * 2L, _capacity), _count + length)];
                    }
                    Buffer.BlockCopy(_buffer, _start, roomy, 0, _count);
                    _buffer = roomy;
                    _start = 0;
                }
                Buffer.BlockCopy(data, 0, _buffer, _start + _count, length);
                _count += length;
            }

            public void End(Exception? failure)
            {
                lock (_gate)
                {
                    if (_ended)
                    {
                        return;
                    }
                    _ended = true;
                    _failure = failure;
                }
                Wake();
            }

            private void Wake()
            {
                TaskCompletionSource<bool>? arrival;
                lock (_gate)
                {
                    arrival = _arrival;
                    _arrival = null;
                }
                if (arrival != null)
                {
                    Complete(() => arrival.TrySetResult(true));
                }
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    TaskCompletionSource<bool> arrival;
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            throw new ObjectDisposedException(nameof(ResponseStream));
                        }
                        if (_count > 0)
                        {
                            var read = Math.Min(count, _count);
                            Buffer.BlockCopy(_buffer, _start, buffer, offset, read);
                            _start += read;
                            _count -= read;
                            return read;
                        }
                        if (_failure != null)
                        {
                            throw _failure;
                        }
                        if (_ended)
                        {
                            return 0;
                        }
                        arrival = _arrival ??= NewSource<bool>();
                    }

                    using (cancellationToken.Register(() => Forget(arrival, cancellationToken)))
                    {
                        await arrival.Task.ConfigureAwait(false);
                    }
                }
            }

            private void Forget(TaskCompletionSource<bool> arrival, CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    if (_arrival == arrival)
                    {
                        _arrival = null;
                    }
                }
                Complete(() => arrival.TrySetCanceled(cancellationToken));
            }

            public override int Read(byte[] buffer, int offset, int count)
                => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            protected override void Dispose(bool disposing)
            {
                bool abandoned;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    _disposed = true;
                    _buffer = Array.Empty<byte>();
                    _start = 0;
                    _count = 0;
                    abandoned = !_ended;
                }
                Wake();
                if (abandoned)
                {
                    _abandon();
                }
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
#endif
