using System;
using System.Collections.Generic;
using System.Threading;

namespace CloudTunnelManager
{
    /// <summary>
    /// Lets one tunnel at a time ask for a security code, first come, first served
    /// (Connect all, or every tunnel reconnecting after the network was gone).
    /// Tunnels that need no code never come here. A bastion hangs up two minutes
    /// after it starts asking, so the others do not wait with their question open:
    /// they start their sign-in when it is their turn.
    /// </summary>
    public sealed class CodeQueue
    {
        private readonly object _sync = new object();
        private readonly List<KeyValuePair<object, Action>> _waiting = new List<KeyValuePair<object, Action>>();
        private object _holder;

        /// <summary>True when it is the owner's turn now. Otherwise onTurn is called once it is, on a background thread.</summary>
        public bool TryEnter(object owner, Action onTurn)
        {
            lock (_sync)
            {
                if (_holder == null || _holder == owner)
                {
                    _holder = owner;
                    return true;
                }
                if (!_waiting.Exists(w => w.Key == owner)) _waiting.Add(new KeyValuePair<object, Action>(owner, onTurn));
                return false;
            }
        }

        /// <summary>The owner is done, or no longer wants a turn. Harmless when it has none.</summary>
        public void Leave(object owner)
        {
            Action next = null;
            lock (_sync)
            {
                _waiting.RemoveAll(w => w.Key == owner);
                if (_holder != owner) return;
                _holder = null;
                if (_waiting.Count > 0)
                {
                    _holder = _waiting[0].Key;
                    next = _waiting[0].Value;
                    _waiting.RemoveAt(0);
                }
            }
            // Never on this thread: the caller may hold its own lock.
            if (next != null) ThreadPool.QueueUserWorkItem(delegate { next(); });
        }
    }
}
