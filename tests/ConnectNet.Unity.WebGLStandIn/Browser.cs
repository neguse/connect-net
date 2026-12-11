using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ConnectNet.Client;

namespace ConnectNet.Unity.WebGLStandIn
{
    /// <summary>
    /// The browser in the hands of a test: the requests it was asked to make, each answered by
    /// the test. It stands in for WebGLFetch.jslib.
    /// </summary>
    public static class Browser
    {
        /// <summary>Every request that was created, in order.</summary>
        public static List<FetchRequest> Requests { get; } = new List<FetchRequest>();

        internal static FetchRequest Request(int id) => Requests[id - 1];
    }

    /// <summary>One request as the browser has it.</summary>
    public sealed class FetchRequest
    {
        private readonly WebGLFetch.IListener _listener;

        internal FetchRequest(WebGLFetch.IListener listener)
        {
            _listener = listener;
        }

        public List<KeyValuePair<string, string>> Headers { get; } = new List<KeyValuePair<string, string>>();

        public bool Sent { get; internal set; }

        public string Method { get; internal set; }

        public string Url { get; internal set; }

        /// <summary>Null for a request without a body.</summary>
        public byte[] Body { get; internal set; }

        /// <summary>Zero for no timeout.</summary>
        public int TimeoutMilliseconds { get; internal set; }

        public bool Aborted { get; internal set; }

        /// <summary>Over for the player: ended or aborted. It hears nothing more.</summary>
        public bool Over { get; private set; }

        /// <summary>The parts of the body that were asked for and not handed over yet.</summary>
        public int Asked { get; internal set; }

        /// <summary>The most bytes the part asked for may have.</summary>
        public int Most { get; internal set; }

        internal void Abort()
        {
            Aborted = true;
            Over = true;
        }

        /// <summary>The response arrives: its headers and its status.</summary>
        public void Respond(int status, params (string Name, string Value)[] headers)
        {
            if (Over) return;
            foreach (var (name, value) in headers)
            {
                _listener.OnHeader(name, value);
            }
            _listener.OnResponse(status);
        }

        /// <summary>Hands over the part of the body that was asked for.</summary>
        public void Give(byte[] part)
        {
            if (Over) return;
            if (Asked == 0) throw new InvalidOperationException("no part of the body was asked for");
            if (part.Length > Most) throw new InvalidOperationException($"a part of at most {Most} bytes was asked for");
            Asked--;
            var pinned = GCHandle.Alloc(part, GCHandleType.Pinned);
            try
            {
                _listener.OnPart(pinned.AddrOfPinnedObject(), part.Length);
            }
            finally
            {
                pinned.Free();
            }
        }

        /// <summary>The body is complete. The browser says so in answer to a part that was asked for.</summary>
        public void Finish()
        {
            if (Asked == 0) throw new InvalidOperationException("no part of the body was asked for");
            End(WebGLFetch.End.Complete, "");
        }

        public void Fail(string message) => End(WebGLFetch.End.Failed, message);

        /// <summary>The browser's timer ends the request.</summary>
        public void TimeOut() => End(WebGLFetch.End.TimedOut, "");

        private void End(WebGLFetch.End how, string message)
        {
            if (Over) return;
            Over = true;
            Asked = 0;
            _listener.OnEnd(how, message);
        }
    }
}

namespace ConnectNet.Client
{
    /// <summary>
    /// Stands in for src/ConnectNet.Client/WebGLFetch.cs: the same members, answered by
    /// <see cref="ConnectNet.Unity.WebGLStandIn.Browser"/>.
    /// </summary>
    internal static class WebGLFetch
    {
        public enum End
        {
            Complete = 0,
            Failed = 1,
            TimedOut = 2,
        }

        public interface IListener
        {
            void OnHeader(string name, string value);

            void OnResponse(int status);

            void OnPart(IntPtr data, int length);

            void OnEnd(End how, string message);
        }

        public static int Create(IListener listener)
        {
            var requests = ConnectNet.Unity.WebGLStandIn.Browser.Requests;
            requests.Add(new ConnectNet.Unity.WebGLStandIn.FetchRequest(listener));
            return requests.Count;
        }

        // As a browser does, refuses a name that is not a token and a value with a line break
        // or a NUL in it.
        public static bool Header(int id, string name, string value)
        {
            if (name.Length == 0 || value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            {
                return false;
            }
            foreach (var c in name)
            {
                if (c <= ' ' || c >= 0x7f || "()<>@,;:\\\"/[]?={}".IndexOf(c) >= 0)
                {
                    return false;
                }
            }
            ConnectNet.Unity.WebGLStandIn.Browser.Request(id).Headers.Add(new KeyValuePair<string, string>(name, value));
            return true;
        }

        public static void Send(int id, string method, string url, byte[] body, int timeoutMilliseconds)
        {
            var request = ConnectNet.Unity.WebGLStandIn.Browser.Request(id);
            request.Sent = true;
            request.Method = method;
            request.Url = url;
            request.Body = body == null ? null : (byte[])body.Clone();
            request.TimeoutMilliseconds = timeoutMilliseconds;
        }

        public static void Read(int id, int most)
        {
            var request = ConnectNet.Unity.WebGLStandIn.Browser.Request(id);
            if (request.Over) return;
            request.Asked++;
            request.Most = most;
        }

        public static void Abort(int id) => ConnectNet.Unity.WebGLStandIn.Browser.Request(id).Abort();
    }
}
