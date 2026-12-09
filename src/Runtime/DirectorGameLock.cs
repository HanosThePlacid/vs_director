namespace VSDirector.Runtime;

/// <summary>
/// Enters a lock object read from a game field by reflection. Vintage Story 1.21 runs on
/// .NET 8, which has no System.Threading.Lock, so every game lock is a Monitor.
/// </summary>
internal static class DirectorGameLock
{
    internal static Scope Enter(object gate) => new(gate);

    internal readonly ref struct Scope
    {
        private readonly object monitor;

        internal Scope(object gate)
        {
            ArgumentNullException.ThrowIfNull(gate);
            monitor = gate;
            Monitor.Enter(gate);
        }

        public void Dispose() => Monitor.Exit(monitor);
    }
}
