using System;

namespace HRpc.Utils
{
    /// <summary>
    /// The pause between failed accepts: 50 ms, doubling to 1 s, so a persistent failure neither
    /// spins the CPU nor floods ErrorOccurred.
    /// </summary>
    internal sealed class AcceptBackoff
    {
        private const int InitialMs = 50;
        private const int MaxMs = 1000;

        private int _nextMs = InitialMs;

        public TimeSpan Next()
        {
            var delay = TimeSpan.FromMilliseconds(_nextMs);
            _nextMs = Math.Min(_nextMs * 2, MaxMs);
            return delay;
        }

        public void Reset()
        {
            _nextMs = InitialMs;
        }
    }
}
