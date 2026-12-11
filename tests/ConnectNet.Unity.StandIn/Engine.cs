using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace ConnectNet.Unity.StandIn
{
    /// <summary>
    /// Unity's main loop in the hands of a test. A thread is the main thread while it is inside
    /// <see cref="Run(Action)"/> or <see cref="Frame"/>, and the stand-ins refuse every other
    /// thread, as the engine does.
    /// </summary>
    public sealed class Engine
    {
        private readonly Context _context;
        private readonly object _gate = new object();
        private List<Action> _posted = new List<Action>();

        public Engine()
        {
            _context = new Context(this);
        }

        /// <summary>The kind of player the engine says it is.</summary>
        public RuntimePlatform Platform { get; set; } = RuntimePlatform.LinuxPlayer;

        /// <summary>Every request that was sent, in order.</summary>
        public List<UnityWebRequest> Requests { get; } = new List<UnityWebRequest>();

        /// <summary>Runs a call on the main thread.</summary>
        public void Run(Action call)
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(_context);
            try
            {
                call();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        /// <summary>Runs a call on the main thread.</summary>
        public T Run<T>(Func<T> call)
        {
            T result = default;
            Run(() => { result = call(); });
            return result;
        }

        /// <summary>
        /// One turn of the loop: what was posted to the main thread before the turn, then the
        /// end of every request that was aborted.
        /// </summary>
        public void Frame()
        {
            List<Action> posted;
            lock (_gate)
            {
                posted = _posted;
                _posted = new List<Action>();
            }
            Run(() =>
            {
                foreach (var action in posted)
                {
                    action();
                }
                foreach (var request in Requests.ToArray())
                {
                    request.EndIfAborted();
                }
            });
        }

        internal static Engine Current =>
            (SynchronizationContext.Current as Context)?.Engine
            ?? throw new InvalidOperationException("UnityWebRequest can only be used on the main thread");

        private sealed class Context : SynchronizationContext
        {
            public Context(Engine engine)
            {
                Engine = engine;
            }

            public Engine Engine { get; }

            public override void Post(SendOrPostCallback callback, object state)
            {
                lock (Engine._gate)
                {
                    Engine._posted.Add(() => callback(state));
                }
            }

            public override void Send(SendOrPostCallback callback, object state)
                => throw new NotSupportedException();
        }
    }
}
