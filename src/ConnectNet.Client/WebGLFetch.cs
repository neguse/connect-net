#if UNITY_2021_3_OR_NEWER && UNITY_WEBGL && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AOT;

namespace ConnectNet.Client
{
    /// <summary>
    /// The browser's fetch, as WebGLFetch.jslib offers it to a WebGL player. A request is
    /// created, given its headers and sent; what becomes of it is told to its listener, and a
    /// part of the response body only after it was asked for with <see cref="Read"/>.
    /// </summary>
    internal static class WebGLFetch
    {
        /// <summary>How a request ended.</summary>
        public enum End
        {
            /// <summary>The response body is complete.</summary>
            Complete = 0,
            Failed = 1,
            /// <summary>The time given to <see cref="Send"/> passed.</summary>
            TimedOut = 2,
        }

        /// <summary>Hears what becomes of one request, until it ends or is aborted.</summary>
        public interface IListener
        {
            /// <summary>A header of the response. All of them come before <see cref="OnResponse"/>.</summary>
            void OnHeader(string name, string value);

            void OnResponse(int status);

            /// <summary>The part of the body that was asked for. It may be empty, and it is gone when the call returns.</summary>
            void OnPart(IntPtr data, int length);

            void OnEnd(End how, string message);
        }

        private delegate void HeaderCallback(int id, IntPtr name, IntPtr value);
        private delegate void ResponseCallback(int id, int status);
        private delegate void PartCallback(int id, IntPtr data, int length);
        private delegate void EndCallback(int id, int how, IntPtr message);

        [DllImport("__Internal")]
        private static extern void ConnectNetFetch_Init(HeaderCallback onHeader, ResponseCallback onResponse, PartCallback onPart, EndCallback onEnd);

        [DllImport("__Internal")]
        private static extern void ConnectNetFetch_Create(int id);

        [DllImport("__Internal")]
        private static extern int ConnectNetFetch_Header(int id, string name, string value);

        [DllImport("__Internal")]
        private static extern void ConnectNetFetch_Send(int id, string method, string url, byte[] body, int bodyLength, int timeoutMilliseconds);

        [DllImport("__Internal")]
        private static extern void ConnectNetFetch_Read(int id, int most);

        [DllImport("__Internal")]
        private static extern void ConnectNetFetch_Abort(int id);

        private static readonly Dictionary<int, IListener> Listeners = new Dictionary<int, IListener>();
        private static int s_lastId;

        static WebGLFetch()
        {
            ConnectNetFetch_Init(OnHeader, OnResponse, OnPart, OnEnd);
        }

        /// <summary>Begins a request and returns the number it goes by.</summary>
        public static int Create(IListener listener)
        {
            do
            {
                s_lastId = s_lastId == int.MaxValue ? 1 : s_lastId + 1;
            }
            while (Listeners.ContainsKey(s_lastId));
            Listeners.Add(s_lastId, listener);
            ConnectNetFetch_Create(s_lastId);
            return s_lastId;
        }

        /// <summary>Adds a request header. False when the browser refuses its name or value.</summary>
        public static bool Header(int id, string name, string value) => ConnectNetFetch_Header(id, name, value) != 0;

        /// <param name="body">Null for a request without a body.</param>
        /// <param name="timeoutMilliseconds">The time after which the browser ends the request, or zero for none.</param>
        public static void Send(int id, string method, string url, byte[] body, int timeoutMilliseconds)
            => ConnectNetFetch_Send(id, method, url, body, body == null ? -1 : body.Length, timeoutMilliseconds);

        /// <summary>Asks for the next part of the response body, of at most <paramref name="most"/> bytes.</summary>
        public static void Read(int id, int most) => ConnectNetFetch_Read(id, most);

        /// <summary>Ends a request. Its listener hears nothing more.</summary>
        public static void Abort(int id)
        {
            Listeners.Remove(id);
            ConnectNetFetch_Abort(id);
        }

        // An exception must not leave for the browser, which has no one to hand it to.
        private static void Tell(int id, Action<IListener> what, bool last = false)
        {
            try
            {
                if (Listeners.TryGetValue(id, out var listener))
                {
                    if (last)
                    {
                        Listeners.Remove(id);
                    }
                    what(listener);
                }
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogException(e);
            }
        }

        [MonoPInvokeCallback(typeof(HeaderCallback))]
        private static void OnHeader(int id, IntPtr name, IntPtr value)
            => Tell(id, listener => listener.OnHeader(Marshal.PtrToStringUTF8(name), Marshal.PtrToStringUTF8(value)));

        [MonoPInvokeCallback(typeof(ResponseCallback))]
        private static void OnResponse(int id, int status)
            => Tell(id, listener => listener.OnResponse(status));

        [MonoPInvokeCallback(typeof(PartCallback))]
        private static void OnPart(int id, IntPtr data, int length)
            => Tell(id, listener => listener.OnPart(data, length));

        [MonoPInvokeCallback(typeof(EndCallback))]
        private static void OnEnd(int id, int how, IntPtr message)
            => Tell(id, listener => listener.OnEnd((End)how, Marshal.PtrToStringUTF8(message)), last: true);
    }
}
#endif
