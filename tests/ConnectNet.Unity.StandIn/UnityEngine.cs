// Stand-ins for the UnityEngine types UnityWebRequestHandler uses. A test plays the network:
// see the members of UnityWebRequest below the engine's own.
using System;
using System.Collections.Generic;
using ConnectNet.Unity.StandIn;

namespace UnityEngine
{
    public enum RuntimePlatform
    {
        LinuxPlayer,
        WebGLPlayer,
    }

    public static class Application
    {
        public static RuntimePlatform platform => Engine.Current.Platform;
    }

    public class AsyncOperation
    {
        private Action<AsyncOperation> _completed;

        public bool isDone { get; private set; }

        public event Action<AsyncOperation> completed
        {
            add
            {
                if (isDone)
                {
                    value(this);
                }
                else
                {
                    _completed += value;
                }
            }
            remove => _completed -= value;
        }

        internal void Complete()
        {
            isDone = true;
            var completed = _completed;
            _completed = null;
            completed?.Invoke(this);
        }
    }
}

namespace UnityEngine.Networking
{
    public class UnityWebRequestAsyncOperation : AsyncOperation
    {
    }

    public class UploadHandler
    {
    }

    public sealed class UploadHandlerRaw : UploadHandler
    {
        public UploadHandlerRaw(byte[] data)
        {
            this.data = data;
        }

        public byte[] data { get; }
    }

    public class DownloadHandler
    {
    }

    public class DownloadHandlerScript : DownloadHandler
    {
        private readonly byte[] _preallocated;

        public DownloadHandlerScript()
        {
        }

        public DownloadHandlerScript(byte[] preallocatedBuffer)
        {
            _preallocated = preallocatedBuffer;
        }

        protected virtual bool ReceiveData(byte[] data, int dataLength) => true;

        internal void Receive(byte[] data)
        {
            if (_preallocated == null)
            {
                ReceiveData((byte[])data.Clone(), data.Length);
                return;
            }

            // The one buffer carries every part, as in the engine.
            for (var offset = 0; offset < data.Length;)
            {
                var length = Math.Min(_preallocated.Length, data.Length - offset);
                Buffer.BlockCopy(data, offset, _preallocated, 0, length);
                ReceiveData(_preallocated, length);
                offset += length;
            }
        }
    }

    public class UnityWebRequest : IDisposable
    {
        public enum Result
        {
            InProgress,
            Success,
            ConnectionError,
            ProtocolError,
            DataProcessingError,
        }

        private readonly Engine _engine;
        private readonly UnityWebRequestAsyncOperation _operation = new UnityWebRequestAsyncOperation();
        private readonly Dictionary<string, string> _requestHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly string _url;
        private readonly string _method;
        private UploadHandler _uploadHandler;
        private DownloadHandler _downloadHandler;
        private int _redirectLimit = 32;
        private int _timeout;
        private Dictionary<string, string> _responseHeaders;
        private Result _result;
        private long _responseCode;
        private string _error;
        private bool _sent;

        public UnityWebRequest(string url, string method)
        {
            _engine = Engine.Current;
            _url = url;
            _method = method;
        }

        public string url => Mine()._url;
        public string method => Mine()._method;

        public UploadHandler uploadHandler
        {
            get => Mine()._uploadHandler;
            set => Mine()._uploadHandler = value;
        }

        public DownloadHandler downloadHandler
        {
            get => Mine()._downloadHandler;
            set => Mine()._downloadHandler = value;
        }

        public int redirectLimit
        {
            get => Mine()._redirectLimit;
            set => Mine()._redirectLimit = value;
        }

        public int timeout
        {
            get => Mine()._timeout;
            set => Mine()._timeout = value;
        }

        public Result result => Mine()._result;
        public long responseCode => Mine()._responseCode;
        public string error => Mine()._error;

        public void SetRequestHeader(string name, string value) => Mine()._requestHeaders[name] = value;

        public Dictionary<string, string> GetResponseHeaders() => Mine()._responseHeaders;

        public UnityWebRequestAsyncOperation SendWebRequest()
        {
            Mine();
            if (_sent)
            {
                throw new InvalidOperationException("UnityWebRequest has already been sent");
            }
            _sent = true;
            _engine.Requests.Add(this);
            return _operation;
        }

        public void Abort()
        {
            Mine();
            if (_sent && !_operation.isDone)
            {
                Aborted = true;
            }
        }

        public void Dispose()
        {
            Engine.Current.ToString();
            Disposed = true;
        }

        // The engine refuses a request on another thread and after its disposal.
        private UnityWebRequest Mine()
        {
            Engine.Current.ToString();
            if (Disposed)
            {
                throw new ObjectDisposedException(nameof(UnityWebRequest));
            }
            return this;
        }

        internal void EndIfAborted()
        {
            if (Aborted && !_operation.isDone)
            {
                End(Result.ConnectionError, "Request aborted");
            }
        }

        private void End(Result result, string error)
        {
            _result = result;
            _error = error;
            _operation.Complete();
        }

        // --- The network's side, for a test. Each runs on the main thread. ---

        public bool Aborted { get; private set; }
        public bool Disposed { get; private set; }
        public string Url => _url;
        public string Method => _method;
        public int RedirectLimit => _redirectLimit;
        public int Timeout => _timeout;
        public IReadOnlyDictionary<string, string> RequestHeaders => _requestHeaders;
        public byte[] Uploaded => (_uploadHandler as UploadHandlerRaw)?.data;

        /// <summary>The status and the headers arrive.</summary>
        public void Respond(long status, params (string Name, string Value)[] headers) => _engine.Run(() =>
        {
            _responseCode = status;
            _responseHeaders = new Dictionary<string, string>();
            foreach (var (name, value) in headers)
            {
                _responseHeaders[name] = value;
            }
        });

        /// <summary>A part of the body arrives.</summary>
        public void Deliver(byte[] data) => _engine.Run(() =>
        {
            if (!_operation.isDone)
            {
                (_downloadHandler as DownloadHandlerScript)?.Receive(data);
            }
        });

        /// <summary>The response ends.</summary>
        public void Finish() => _engine.Run(() =>
            End(_responseCode >= 400 ? Result.ProtocolError : Result.Success, null));

        /// <summary>The request fails: no connection, a connection lost, a redirect refused.</summary>
        public void Break(string error) => _engine.Run(() => End(Result.ConnectionError, error));
    }
}
