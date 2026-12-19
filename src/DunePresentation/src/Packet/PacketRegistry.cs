using System;
using System.Collections.Concurrent;
using DunePresentation.Packet.Interfaces;

namespace DunePresentation.Packet
{
    /// <summary>
    /// Holds a packet factory and its associated handler for a registered packet type.
    /// </summary>
    internal readonly struct Entry
    {
        /// <summary>Creates a new instance of the registered packet type.</summary>
        public readonly Func<IPacket> Factory;

        /// <summary>Invoked with a deserialized packet for application-level processing.</summary>
        public readonly Action<IPacket> Invoke;

        public Entry(Func<IPacket> factory, Action<IPacket> invoke)
        {
            Factory = factory;
            Invoke = invoke;
        }
    }

    /// <summary>
    /// Thread-safe registry that maps packet IDs to deserialization + handler logic.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Used by <see cref="Peer"/> to route incoming packets. Each packet ID is
    /// registered once with a factory and a handler delegate. Registration,
    /// unregistration, and lookups are all safe to run concurrently (the backing
    /// store is a <see cref="ConcurrentDictionary{TKey,TValue}"/>).
    /// </para>
    /// </remarks>
    public sealed class PacketRegistry
    {
        private readonly ConcurrentDictionary<ushort, Entry> _entries = new ConcurrentDictionary<ushort, Entry>();

        /// <summary>
        /// Registers a handler for the specified packet ID and type using a factory delegate.
        /// </summary>
        /// <typeparam name="T">The packet type, which must have a parameterless constructor.</typeparam>
        /// <param name="packetId">The unique packet identifier.</param>
        /// <param name="serviceProvider">The application's service provider; <paramref name="handlerFactory"/> is invoked with it immediately.</param>
        /// <param name="handlerFactory">A factory that receives the <paramref name="serviceProvider"/> and returns the handler delegate.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="handlerFactory"/> is null.</exception>
        /// <exception cref="InvalidOperationException">Thrown if <paramref name="packetId"/> is already registered.</exception>
        public void RegisterHandler<T>(ushort packetId, IServiceProvider serviceProvider, Func<IServiceProvider, Action<T>> handlerFactory) where T : IPacket, new()
        {
            if (handlerFactory == null)
                throw new ArgumentNullException(nameof(handlerFactory));

            // Invoke the handler factory with the provided service provider and
            // capture the resulting handler closure.
            Action<T> handler = handlerFactory(serviceProvider);

            if (!_entries.TryAdd(packetId, new Entry(
                factory: () => new T(),
                invoke: packet => handler((T)packet))))
            {
                throw new InvalidOperationException($"PacketId {packetId} is already registered.");
            }
        }

        /// <summary>
        /// Looks up the handler entry for a given packet ID.
        /// </summary>
        /// <param name="packetId">The packet ID to look up.</param>
        /// <param name="entry">When this method returns, contains the entry if found; otherwise a default <see cref="Entry"/>.</param>
        /// <returns><c>true</c> if the packet ID is registered; otherwise <c>false</c>.</returns>
        internal bool TryGetEntry(ushort packetId, out Entry entry)
        {
            return _entries.TryGetValue(packetId, out entry);
        }

        /// <summary>
        /// Removes the handler registered for a packet ID, so later packets of that type are
        /// refused instead of dispatched.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The lookup and the dispatch are two steps, so this takes effect from the next packet
        /// that arrives after the removal, not from the middle of one: a packet whose handler was
        /// already looked up runs to completion, and one that arrives afterwards resolves to no
        /// handler at all. Nothing waits for the first to finish — a registry is not a lock, and
        /// making it one would put a wait on the delivery path of every packet.
        /// </para>
        /// <para>
        /// Intended for a module that stops existing while the connection keeps running. A peer
        /// that simply wants to stop answering a type usually wants the handler to stay and
        /// decide, because an unregistered type is a protocol violation to the remote end, not a
        /// polite silence.
        /// </para>
        /// </remarks>
        /// <param name="packetId">The packet ID to unregister.</param>
        /// <returns><c>true</c> if the handler was found and removed; otherwise <c>false</c>.</returns>
        public bool UnregisterHandler(ushort packetId)
        {
            return _entries.TryRemove(packetId, out _);
        }
    }
}
