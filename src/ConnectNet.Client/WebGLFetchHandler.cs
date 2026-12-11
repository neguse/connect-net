#if UNITY_2021_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ConnectNet.Client
{
    /// <summary>
    /// HttpMessageHandler for a Unity WebGL player, backed by the browser's fetch through
    /// WebGLFetch.jslib. A request is sent whole and its response is read while it arrives,
    /// which carries Unary, Server Streaming and Client Streaming RPCs. A Bidi Streaming call
    /// gets no response before it has closed its request. It runs in a WebGL player only; in
    /// the Editor and in other players use another handler.
    /// </summary>
    /// <remarks>
    /// The response is handed over when its status and headers arrive. Its body is taken from
    /// the browser a part at a time, as it is read, and at most 1 MiB of it is held unread:
    /// the browser holds back the rest, and nothing of a response stays in the page after it
    /// was read.
    /// In a WebGL player no timer of the runtime fires, so the cancellation the channel
    /// schedules for a call's deadline never comes. The browser's timer ends the request at
    /// the deadline instead.
    /// A redirect is not followed and fails the request. The browser attaches the cookies of
    /// the page's own origin to a request that goes there, and none to a request that goes to
    /// another origin.
    /// </remarks>
    public sealed class WebGLFetchHandler : HttpMessageHandler
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri == null)
            {
                throw new ArgumentNullException(nameof(request.RequestUri));
            }

            byte[]? body = null;
            if (request.Content != null)
            {
                body = await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();

            var exchange = new Exchange();
            exchange.Start(request, body, TimeoutMilliseconds(request));
            using (cancellationToken.Register(() => exchange.Cancel(cancellationToken)))
            {
                return await exchange.Response.ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The time a Connect call gives itself, which it states in Connect-Timeout-Ms, as the
        /// browser's timer takes it: zero is no timeout.
        /// </summary>
        private static int TimeoutMilliseconds(HttpRequestMessage request)
        {
            if (request.Headers.TryGetValues("Connect-Timeout-Ms", out var values))
            {
                foreach (var value in values)
                {
                    if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds))
                    {
                        // The browser's timer counts no further than an int. A time beyond
                        // that gets no timer, which ends the request late and never early.
                        return milliseconds > int.MaxValue ? 0 : (int)Math.Max(milliseconds, 1);
                    }
                }
            }
            return 0;
        }

        // A WebGL player has no thread pool. The continuations of ConfigureAwait(false) awaits,
        // here and in HttpClient, run inline only when no SynchronizationContext is current;
        // otherwise they are queued to the pool and never run. The caller's own await still
        // resumes on its context.
        private static void Complete(Action complete)
        {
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
        }

        /// <summary>One request and its response.</summary>
        private sealed class Exchange : WebGLFetch.IListener
        {
            private readonly TaskCompletionSource<HttpResponseMessage> _response = new TaskCompletionSource<HttpResponseMessage>();
            private readonly List<KeyValuePair<string, string>> _headers = new List<KeyValuePair<string, string>>();
            private Body? _body;
            private int _id;

            public Task<HttpResponseMessage> Response => _response.Task;

            public void Start(HttpRequestMessage request, byte[]? body, int timeoutMilliseconds)
            {
                _id = WebGLFetch.Create(this);
                _body = new Body(_id);
                try
                {
                    foreach (var header in request.Headers)
                    {
                        Add(header.Key, header.Value);
                    }
                    if (request.Content != null)
                    {
                        foreach (var header in request.Content.Headers)
                        {
                            // The browser states the length of the body it sends.
                            if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                            {
                                Add(header.Key, header.Value);
                            }
                        }
                    }
                }
                catch
                {
                    WebGLFetch.Abort(_id);
                    throw;
                }
                WebGLFetch.Send(_id, request.Method.Method, request.RequestUri!.AbsoluteUri, body, timeoutMilliseconds);
            }

            // The browser refuses a name or a value that could not go into a request as it is,
            // such as one with a line break in it. A string ends at a NUL on its way to the
            // browser, which would then take what is before the NUL for the whole.
            private void Add(string name, IEnumerable<string> values)
            {
                foreach (var value in values)
                {
                    if (name.IndexOf('\0') >= 0 || value.IndexOf('\0') >= 0 || !WebGLFetch.Header(_id, name, value))
                    {
                        throw new InvalidOperationException($"The request header '{name}' has a name or a value that cannot be sent.");
                    }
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
                    WebGLFetch.Abort(_id);
                }
            }

            void WebGLFetch.IListener.OnHeader(string name, string value)
                => _headers.Add(new KeyValuePair<string, string>(name, value));

            void WebGLFetch.IListener.OnResponse(int status)
            {
                var response = new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = new StreamContent(_body!),
                };
                foreach (var header in _headers)
                {
                    if (header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)
                        || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        // The browser hands the body over decoded, so these two no longer
                        // describe it. A Content-Encoding left in place would have the upper
                        // layer decode the body a second time.
                        continue;
                    }
                    if (!response.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    {
                        response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }
                Complete(() => _response.TrySetResult(response));
            }

            void WebGLFetch.IListener.OnPart(IntPtr data, int length) => _body!.Arrive(data, length);

            void WebGLFetch.IListener.OnEnd(WebGLFetch.End how, string message)
            {
                Exception? failure = null;
                if (how == WebGLFetch.End.TimedOut)
                {
                    // As HttpClient reports a timeout of its own. The timeout is the call's
                    // deadline, and this is how the call knows that it was reached.
                    failure = new TaskCanceledException("The request reached the time its call gave it.", new TimeoutException());
                }
                else if (how != WebGLFetch.End.Complete)
                {
                    failure = new HttpRequestException($"fetch failed: {message}");
                }

                if (failure != null)
                {
                    Complete(() => _response.TrySetException(failure));
                }
                _body!.End(failure);
            }
        }

        /// <summary>The response body, taken from the browser as it is read.</summary>
        private sealed class Body : Stream
        {
            // The most of a response that is held here between the browser and its reader.
            // Once the body is being read, the browser is asked for the next part whenever
            // there is room for one: a reader that comes back once a frame, as one on Unity's
            // main thread does, then finds what arrived since, and not one part.
            private const int Capacity = 1024 * 1024;

            // The most the browser hands over at once.
            private const int Most = 64 * 1024;

            private readonly int _id;
            private byte[] _buffer = Array.Empty<byte>();
            private int _start;
            private int _count;

            // Someone has read the body.
            private bool _wanted;

            // The browser was asked for a part and has not answered.
            private bool _asked;
            private bool _ended;
            private Exception? _failure;
            private bool _disposed;

            // Completed when there is something new for a read that found nothing.
            private TaskCompletionSource<bool>? _arrival;

            public Body(int id)
            {
                _id = id;
            }

            public void Arrive(IntPtr data, int length)
            {
                _asked = false;
                if (_disposed || _ended)
                {
                    return;
                }
                if (length > 0)
                {
                    Append(data, length);
                }
                Ask();
                if (length > 0)
                {
                    Wake();
                }
            }

            private void Append(IntPtr data, int length)
            {
                if (_start + _count + length > _buffer.Length)
                {
                    var roomy = _buffer;
                    if (_count + length > _buffer.Length)
                    {
                        roomy = new byte[Math.Max(Math.Min(_buffer.Length * 2, Capacity), _count + length)];
                    }
                    Buffer.BlockCopy(_buffer, _start, roomy, 0, _count);
                    _buffer = roomy;
                    _start = 0;
                }
                Marshal.Copy(data, _buffer, _start + _count, length);
                _count += length;
            }

            // Asks the browser for the next part, if the body is being read, there is room for
            // a part, and none is on its way.
            private void Ask()
            {
                var room = Capacity - _count;
                if (_wanted && !_asked && !_ended && !_disposed && room > 0)
                {
                    _asked = true;
                    WebGLFetch.Read(_id, Math.Min(Most, room));
                }
            }

            // A request that failed or reached its timeout hands over nothing more: what was
            // held of its body is let go, as the browser lets go of what it held.
            public void End(Exception? failure)
            {
                _asked = false;
                if (_ended)
                {
                    return;
                }
                _ended = true;
                _failure = failure;
                if (failure != null)
                {
                    Release();
                }
                Wake();
            }

            private void Release()
            {
                _buffer = Array.Empty<byte>();
                _start = 0;
                _count = 0;
            }

            private void Wake()
            {
                var arrival = _arrival;
                _arrival = null;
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
                    if (_disposed)
                    {
                        throw new ObjectDisposedException(nameof(WebGLFetchHandler));
                    }
                    if (_failure != null)
                    {
                        throw _failure;
                    }
                    _wanted = true;
                    if (_count > 0)
                    {
                        var read = Math.Min(count, _count);
                        Buffer.BlockCopy(_buffer, _start, buffer, offset, read);
                        _start += read;
                        _count -= read;
                        Ask();
                        return read;
                    }
                    if (_ended)
                    {
                        return 0;
                    }

                    var arrival = _arrival ??= new TaskCompletionSource<bool>();
                    Ask();
                    using (cancellationToken.Register(() => Forget(arrival, cancellationToken)))
                    {
                        await arrival.Task.ConfigureAwait(false);
                    }
                }
            }

            private void Forget(TaskCompletionSource<bool> arrival, CancellationToken cancellationToken)
            {
                if (_arrival == arrival)
                {
                    _arrival = null;
                }
                Complete(() => arrival.TrySetCanceled(cancellationToken));
            }

            // A read that waits would stop the only thread a WebGL player has, and with it
            // the answer it waits for.
            public override int Read(byte[] buffer, int offset, int count)
                => throw new NotSupportedException("The body of a response is read with ReadAsync.");

            protected override void Dispose(bool disposing)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                Release();
                Wake();
                if (!_ended)
                {
                    WebGLFetch.Abort(_id);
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
#else
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new PlatformNotSupportedException("WebGLFetchHandler sends through the browser, which only a WebGL player has.");
#endif
    }
}
#endif
