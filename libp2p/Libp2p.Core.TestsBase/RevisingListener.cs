// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using System.Collections.Specialized;
using System.Runtime.ExceptionServices;

namespace Nethermind.Libp2p.Core.TestsBase;

/// <summary>A local peer with one listener whose published address a test can revise.</summary>
public sealed class RevisingListener : IAsyncDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private readonly ITransportContext _context;

    private RevisingListener(LocalPeer peer, ITransportContext context)
    {
        Peer = peer;
        _context = context;
    }

    public LocalPeer Peer { get; }

    /// <summary>Starts a peer whose listener publishes <paramref name="address"/>.</summary>
    public static async Task<RevisingListener> StartAsync(Identity identity, Multiaddress address)
    {
        ListeningTransport transport = new();
        ProtocolRef transportRef = new(transport);
        LocalPeer peer = new(identity, null, new ProtocolStackSettings { TopProtocols = [transportRef], Protocols = new() { [transportRef] = [] } });
        Task start = peer.StartListenAsync([address]);
        ITransportContext context = await transport.Context.Task;
        context.ListenerReady(address);
        await start;
        return new(peer, context);
    }

    /// <summary>
    /// Revises the published address to <paramref name="revised"/> and runs <paramref name="read"/>
    /// on its own thread after the old address is removed and before the new one is added.
    /// </summary>
    /// <remarks>
    /// The peer holds its lock for the whole revision, and the revision waits until the read has
    /// finished or is blocked on a lock. So a read that takes the peer's lock sees the revision
    /// whole, and one that does not sees no address at all.
    /// </remarks>
    public void ReadWhileRevising(Multiaddress revised, Action read)
    {
        ExceptionDispatchInfo? failure = null;
        Thread reader = new(() =>
        {
            try { read(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        })
        { IsBackground = true };

        void ReadMidRevision(object? sender, NotifyCollectionChangedEventArgs change)
        {
            if (change.Action is not NotifyCollectionChangedAction.Remove) return;
            reader.Start();
            // A thread blocked in Monitor.Enter reports WaitSleepJoin.
            if (!SpinWait.SpinUntil(() => !reader.IsAlive || reader.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Deadline))
            {
                throw new TimeoutException("The read neither finished nor blocked on the peer's lock.");
            }
        }

        Peer.ListenAddresses.CollectionChanged += ReadMidRevision;
        try
        {
            _context.ListenerReady(revised);
        }
        finally
        {
            Peer.ListenAddresses.CollectionChanged -= ReadMidRevision;
        }
        if (!reader.Join(Deadline))
        {
            throw new TimeoutException("The read did not finish after the revision.");
        }
        failure?.Throw();
    }

    public ValueTask DisposeAsync() => Peer.DisposeAsync();

    private sealed class ListeningTransport : ITransportProtocol
    {
        public string Id => "/listening";
        public TaskCompletionSource<ITransportContext> Context { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static Multiaddress[] GetDefaultAddresses(PeerId peerId) => [];
        public static bool IsAddressMatch(Multiaddress addr) => true;
        public Task DialAsync(ITransportContext context, Multiaddress addr, CancellationToken token) => throw new NotSupportedException();
        public Task ListenAsync(ITransportContext context, Multiaddress addr, CancellationToken token)
        {
            Context.TrySetResult(context);
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    }
}
