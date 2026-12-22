// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols.Yamux;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using PooledBuffer = Nethermind.Libp2p.Channels.PooledBuffer;

[assembly: InternalsVisibleTo("Libp2p.Protocols.Yamux.Tests")]

namespace Nethermind.Libp2p.Protocols;

public partial class YamuxProtocol : SymmetricProtocol, IConnectionProtocol
{
    public const int ProtocolInitialWindowSize = 256 * 1024;

    private const int HeaderLength = 12;

    /// <summary>
    /// Largest DATA payload sent in one frame, independent of the credit the peer
    /// granted. One stream must not hold the shared transport for a whole window,
    /// and rust-yamux rejects frame bodies above 1 MiB (MAX_FRAME_BODY_LEN) while
    /// its receive window can grow far beyond that. go-yamux splits writes at its
    /// 64 KiB MaxMessageSize and rust-yamux at its 16 KiB split_send_size.
    /// </summary>
    internal const int MaxDataFrameLength = 64 * 1024 - HeaderLength;

    /// <summary>
    /// Frame payload cap for a session, never above <see cref="MaxDataFrameLength"/>. A frame is
    /// written as one header-plus-body unit, so when the layer below advertises the size it carries
    /// unsplit, keeping the whole frame within it avoids spilling every frame into a second record.
    /// </summary>
    internal static int DataFrameLengthFor(int? preferredWriteSize) =>
        preferredWriteSize is int preferred && preferred > HeaderLength
            ? Math.Min(MaxDataFrameLength, preferred - HeaderLength)
            : MaxDataFrameLength;

    private const int MinimumPooledPayloadSize = 4 * 1024;
    private const int PingDelay = 30_000;
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Maximum number of concurrently tracked inbound streams per connection.
    /// Locally initiated streams have independent admission. This bounds peer-created
    /// transport state, independently of the unacknowledged backlog and application limits.
    /// </summary>
    private const int MaxStreamCount = 512;

    private enum AdmissionState { Open, Graceful, Closed }

    private const string NoSession = "pending";
    public YamuxProtocol(MultiplexerSettings? multiplexerSettings = null, ILoggerFactory? loggerFactory = null,
        YamuxWindowSettings? windowSettings = null, TimeProvider? timeProvider = null, TimeSpan? closedStreamIdleTimeout = null)
    {
        if (closedStreamIdleTimeout is { } timeout &&
            (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1)))
            throw new ArgumentOutOfRangeException(nameof(closedStreamIdleTimeout),
                "The timeout must be positive and no longer than 4,294,967,294 milliseconds.");

        if (windowSettings is { InitialWindowSize: < ProtocolInitialWindowSize })
            throw new ArgumentOutOfRangeException(nameof(windowSettings),
                "The initial receive window cannot be smaller than the 256 KiB Yamux default.");

        multiplexerSettings?.Add(this);
        _logger = loggerFactory?.CreateLogger<YamuxProtocol>();
        _windowSettings = windowSettings ?? new YamuxWindowSettings();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _closedStreamIdleTimeout = closedStreamIdleTimeout;
    }

    private readonly ILogger? _logger;
    private readonly YamuxWindowSettings _windowSettings;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan? _closedStreamIdleTimeout;

    public string Id => "/yamux/1.0.0";

    protected override async Task ConnectAsync(IChannel channel, IConnectionContext context, bool isListener)
    {
        int maxDataFrameLength = DataFrameLengthFor(context.State.PreferredWriteSize);
        using var scope = _logger?.BeginScope("Context id {ctx}", context.Id);
        _logger?.LogInformation("Ctx({ctx}): {mode} {peer}", context.Id, isListener ? "Listen" : "Dial", context.State.RemoteAddress);

        TaskAwaiter downChannelAwaiter = channel.GetAwaiter();
        channel.GetAwaiter().OnCompleted(() => context.Activity?.AddEvent(new ActivityEvent("channel closed")));

        ConcurrentDictionary<int, ChannelState> channels = [];
        INewSessionContext? session = null;
        Timer? timer = null;
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
        CancellationToken lifetimeToken = lifetime.Token;
        object admissionLock = new();
        AdmissionState admission = AdmissionState.Open;
        int inboundStreamCount = 0;
        TaskCompletionSource<INewSessionContext> sessionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration abort = lifetimeToken.Register(() =>
        {
            if (!channel.GetAwaiter().IsCompleted) _ = channel.AbortAsync();
        });
        Task requestWorker = Task.CompletedTask;
        HashSet<Task> streamWorkers = [];

        void TrackWorker(Task worker)
        {
            if (worker.IsCompleted)
            {
                _ = worker.Exception;
                return;
            }

            lock (streamWorkers) streamWorkers.Add(worker);
            _ = worker.ContinueWith(static (t, state) =>
            {
                _ = t.Exception;
                HashSet<Task> workers = (HashSet<Task>)state!;
                lock (workers) workers.Remove(t);
            }, streamWorkers, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        try
        {
            int streamIdCounter = isListener ? 2 : 1;

            if (!isListener)
            {
                session = context.UpgradeToSession();
                _logger?.LogInformation("Ctx({ctx}): Session created by dialer for {peer}", session.Id, session.State.RemoteAddress);
                sessionReady.TrySetResult(session);
            }

            requestWorker = Task.Run(async () =>
            {
                try
                {
                    INewSessionContext readySession = await sessionReady.Task.WaitAsync(lifetimeToken);
                    uint pingCounter = 0;
                    lock (admissionLock)
                    {
                        if (admission == AdmissionState.Closed || lifetimeToken.IsCancellationRequested) return;
                        timer = new((s) => TrackWorker(SendPingAsync()), null, PingDelay, PingDelay);
                    }

                    await foreach (UpgradeOptions request in readySession.DialRequestsAsync)
                    {
                        int streamId = streamIdCounter;
                        Interlocked.Add(ref streamIdCounter, 2);
                        try
                        {
                            CreateUpchannel(readySession.Id, streamId, YamuxHeaderFlags.Syn, request);
                        }
                        catch (Exception ex)
                        {
                            request.CompletionSource?.TrySetException(ex);
                            _logger?.LogDebug(ex, "Ctx({ctx}): Failed to open stream {stream id}", readySession.Id, streamId);
                        }
                    }

                    async Task SendPingAsync()
                    {
                        try
                        {
                            await WriteHeaderAsync(readySession.Id, channel, new YamuxHeader
                            {
                                Type = YamuxHeaderType.Ping,
                                Flags = YamuxHeaderFlags.Syn,
                                Length = (int)(++pingCounter % int.MaxValue)
                            }, token: lifetimeToken);
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogDebug(ex, "Ctx({ctx}): Ping write failed", readySession.Id);
                        }
                    }
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested || session?.Token.IsCancellationRequested == true) { }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Ctx({ctx}): Dial worker stopped", context.Id);
                }
            });

            // The default getter registers a cancellation source until this channel closes.
            CancellationToken transportClosedToken = channel.CancellationToken;
            while (!downChannelAwaiter.IsCompleted)
            {
                YamuxHeader header = await ReadHeaderAsync(session?.Id ?? NoSession, channel, transportClosedToken);

                if (header.Version != 0 || header.Type > YamuxHeaderType.GoAway)
                {
                    _logger?.LogWarning("Ctx({ctx}): Bad packet received, version: {version}, type: {type}",
                        session?.Id ?? NoSession, header.Version, header.Type);
                    await WriteGoAwayAsync(session?.Id ?? NoSession, channel, SessionTerminationCode.ProtocolError);
                    return;
                }

                if ((header.Type == YamuxHeaderType.Data &&
                     (header.Length < 0 || header.Length > _windowSettings.MaxWindowSize)) ||
                    (header.Type == YamuxHeaderType.WindowUpdate && header.Length < 0))
                {
                    await WriteGoAwayAsync(session?.Id ?? NoSession, channel, SessionTerminationCode.ProtocolError);
                    return;
                }

                if ((header.StreamID == 0) != (header.Type is YamuxHeaderType.Ping or YamuxHeaderType.GoAway) ||
                    ((header.Flags & YamuxHeaderFlags.Syn) != 0 && header.StreamID != 0 &&
                     (header.StreamID & 1) != (isListener ? 1 : 0)))
                {
                    await WriteGoAwayAsync(session?.Id ?? NoSession, channel, SessionTerminationCode.ProtocolError);
                    return;
                }

                if (header.StreamID is 0)
                {
                    if (header.Type == YamuxHeaderType.Ping)
                    {
                        if ((header.Flags & YamuxHeaderFlags.Syn) == YamuxHeaderFlags.Syn)
                        {
                            TrackWorker(WriteHeaderAsync(session?.Id ?? NoSession, channel,
                                new YamuxHeader
                                {
                                    Flags = YamuxHeaderFlags.Ack,
                                    Type = YamuxHeaderType.Ping,
                                    Length = header.Length,
                                }, token: lifetimeToken));

                            _logger?.LogDebug("Ctx({ctx}): Ping received and acknowledged", session?.Id ?? NoSession);
                        }
                        continue;
                    }

                    if (header.Type == YamuxHeaderType.GoAway)
                    {
                        _logger?.LogDebug("Ctx({ctx}): Go away received with code {code}", session?.Id ?? NoSession, header.Length);
                        if (header.Length == (int)SessionTerminationCode.Ok)
                        {
                            lock (admissionLock) admission = AdmissionState.Graceful;
                            continue;
                        }
                        AbortStreams();
                        break;
                    }

                    continue;
                }

                if ((header.Flags & YamuxHeaderFlags.Syn) != 0)
                {
                    if (channels.ContainsKey(header.StreamID))
                    {
                        // Reject before applying duplicate credit or waiting for a duplicate DATA body.
                        await WriteGoAwayAsync(session?.Id ?? NoSession, channel, SessionTerminationCode.ProtocolError);
                        return;
                    }
                    bool reject;
                    lock (admissionLock)
                        reject = admission != AdmissionState.Open || inboundStreamCount >= MaxStreamCount;
                    if (reject)
                    {
                        using CancellationTokenSource resetTimeout = new(ControlTimeout, _timeProvider);
                        try
                        {
                            await WriteHeaderAsync(session?.Id ?? NoSession, channel,
                                new YamuxHeader
                                {
                                    Flags = YamuxHeaderFlags.Rst,
                                    Type = YamuxHeaderType.WindowUpdate,
                                    StreamID = header.StreamID
                                }, token: resetTimeout.Token);
                        }
                        catch (ChannelClosedException) when (resetTimeout.IsCancellationRequested)
                        {
                            _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Reject write timed out", session?.Id ?? NoSession, header.StreamID);
                        }
                        await DiscardPayloadAsync(header);
                        continue;
                    }
                }

                if (isListener && session is null)
                {
                    try
                    {
                        session = context.UpgradeToSession();
                    }
                    catch (SessionExistsException)
                    {
                        _logger?.LogDebug("Ctx({ctx}): Rejected redundant session for {peer}", context.Id, context.State.RemoteAddress);
                        return;
                    }
                    _logger?.LogInformation("Ctx({ctx}): Session created by listener for {peer}", session.Id, session.State.RemoteAddress);
                    sessionReady.TrySetResult(session);
                }

                if (session is null)
                {
                    throw new Libp2pException("Session was not initialized.");
                }

                if ((header.Flags & YamuxHeaderFlags.Syn) != 0)
                    CreateUpchannel(session.Id, header.StreamID, YamuxHeaderFlags.Ack, new UpgradeOptions());

                if (!channels.TryGetValue(header.StreamID, out ChannelState? stream))
                {
                    await DiscardPayloadAsync(header);
                    _logger?.LogDebug("Ctx({ctx}): Stream {stream id}: Ignored for closed stream", session.Id, header.StreamID);
                    continue;
                }

                if (header.Type == YamuxHeaderType.Data && header.Length > stream.LocalWindow.Available)
                {
                    _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Data length > windows size: {length} > {window size}", session.Id,
                        header.StreamID, header.Length, stream.LocalWindow.Available);
                    await WriteGoAwayAsync(session.Id, channel, SessionTerminationCode.ProtocolError);
                    return;
                }

                if ((header.Flags & YamuxHeaderFlags.Rst) == YamuxHeaderFlags.Rst)
                {
                    // A peer reset aborts both halves, even after its FIN: the application must
                    // learn that the peer gave up on the stream.
                    stream.AbortOutbound();
                    _ = stream.Channel?.AbortAsync();
                    _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Reset", session.Id, header.StreamID);
                    await DiscardPayloadAsync(header);
                    continue;
                }

                if (header is { Type: YamuxHeaderType.Data, Length: not 0 })
                {
                    int available = stream.LocalWindow.Available;
                    using ReadResult data = await channel.ReadAsync(header.Length);

                    bool spent = stream.LocalWindow.TrySpend(data.OrThrow().Length);
                    if (!spent)
                    {
                        _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Local window spent out of budget", session.Id, header.StreamID);
                        await WriteGoAwayAsync(session.Id, channel, SessionTerminationCode.InternalError);
                        return;
                    }

                    _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Local spent window, was {available}, became {new}", session.Id,
                               header.StreamID, available, stream.LocalWindow.Available);

                    TrackWorker(DeliverAsync(stream.Channel!, data, session.Id, header.StreamID));
                }

                if (header.Type == YamuxHeaderType.WindowUpdate && header.Length != 0)
                {
                    int oldSize = stream.RemoteWindow.Available;
                    if (!stream.RemoteWindow.TryExtend(header.Length, out int newSize))
                    {
                        await WriteGoAwayAsync(session.Id, channel, SessionTerminationCode.ProtocolError);
                        return;
                    }
                    _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Window update received: {old} => {new}", session.Id, header.StreamID, oldSize, newSize);
                }

                if ((header.Flags & YamuxHeaderFlags.Fin) == YamuxHeaderFlags.Fin)
                {
                    stream.FinReceived = true;
                    if (stream.Channel is { } streamChannel) TrackWorker(streamChannel.WriteEofAsync().AsTask());
                    _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Finish receiving", session.Id, header.StreamID);
                }
            }

            await WriteGoAwayAsync(session?.Id ?? NoSession, channel, SessionTerminationCode.Ok);

            async Task DeliverAsync(IChannel upChannel, ReadResult payload, string sessionId, int streamId)
            {
                int length = payload.Length;
                IOResult result;
                try
                {
                    // Start the write before yielding so it retains the bytes before the frame reader disposes its lease.
                    result = await payload.WriteToAsync(upChannel);
                }
                catch (Exception e)
                {
                    _logger?.LogWarning(e, "Ctx({ctx}), stream {stream id}: Failed to send upstream", sessionId, streamId);
                    return;
                }

                ExtendWindow(channel, sessionId, streamId, result, length);
            }

            async Task DiscardPayloadAsync(YamuxHeader discarded)
            {
                if (discarded.Type != YamuxHeaderType.Data || discarded.Length == 0) return;
                using CancellationTokenSource payloadTimeout = new(ControlTimeout, _timeProvider);
                int remaining = discarded.Length;
                while (remaining > 0)
                {
                    using ReadResult data = await channel.ReadAsync(remaining, ReadBlockingMode.WaitAny, payloadTimeout.Token);
                    remaining -= data.OrThrow().Length;
                }
            }

            void CreateUpchannel(string contextId, int streamId, YamuxHeaderFlags initiationFlag, UpgradeOptions upgradeOptions)
            {
                bool inbound = initiationFlag == YamuxHeaderFlags.Ack;
                lock (admissionLock)
                {
                    if (admission != AdmissionState.Open)
                    {
                        upgradeOptions.CompletionSource?.TrySetException(new ChannelClosedException(IOResult.Ended));
                        return;
                    }
                    if (inbound) inboundStreamCount++;
                }

                bool isListenerChannel = isListener ^ (streamId % 2 == 0);
                IChannel? upChannel = null;
                ChannelState state;
                try
                {
                    upChannel = session!.Upgrade(upgradeOptions with
                    {
                        ModeOverride = isListenerChannel ? UpgradeModeOverride.Listen : UpgradeModeOverride.Dial
                    });
                    state = new(upChannel, _windowSettings, inbound);
                }
                catch
                {
                    if (inbound) { lock (admissionLock) inboundStreamCount--; }
                    _ = upChannel?.AbortAsync();
                    throw;
                }

                lock (admissionLock)
                {
                    // An admitted upgrade may finish after transport teardown swept the table.
                    if (admission == AdmissionState.Closed)
                    {
                        if (inbound) inboundStreamCount--;
                        AbortStream(state);
                        state.Dispose();
                        upgradeOptions.CompletionSource?.TrySetException(new ChannelClosedException(IOResult.Ended));
                        return;
                    }
                    // Publish before SYN/ACK: a peer can reply before the first write completes.
                    channels[streamId] = state;
                }

                TaskCompletionSource channelClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                upChannel.GetAwaiter().OnCompleted(() => channelClosed.TrySetResult());
                long lastOutboundProgressTimestamp = _closedStreamIdleTimeout is null ? 0 : _timeProvider.GetTimestamp();
                bool outboundFinSent = false;

                Task outboundPump = Task.Run(async () =>
                {
                    try
                    {
                        await WriteHeaderAsync(contextId, channel,
                                   new YamuxHeader
                                   {
                                       Flags = initiationFlag,
                                       Type = YamuxHeaderType.WindowUpdate,
                                       StreamID = streamId,
                                       Length = state.LocalWindow.InitialWindowSize - ProtocolInitialWindowSize
                                   }, token: state.OutboundCancellation);

                        if (initiationFlag == YamuxHeaderFlags.Syn)
                        {
                            _logger?.LogDebug("Ctx({ctx}), stream {stream id}: New stream request sent", contextId, streamId);
                        }
                        else
                        {
                            _logger?.LogDebug("Ctx({ctx}), stream {stream id}: New stream request acknowledged", contextId, streamId);
                        }

                        await foreach (ReadResult read in upChannel.ReadAllAsync())
                        {
                            ReadOnlyMemory<byte> upData = read.Data;
                            _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Receive from upchannel, length={length}", contextId, streamId, upData.Length);

                            for (int i = 0; i < upData.Length;)
                            {
                                if (state.RemoteWindow.Available == 0)
                                    _logger?.LogTrace("Ctx({ctx}), stream {stream id}: Waiting for remote window credit", contextId, streamId);
                                int sendingSize = await state.RemoteWindow.SpendOrWait(
                                    Math.Min(maxDataFrameLength, upData.Length - i), state.OutboundCancellation);

                                _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Remote window spend {sendingSize}", contextId, streamId, sendingSize);

                                await WriteDataFrameAsync(contextId, channel, streamId, upData.Slice(i, sendingSize), state.OutboundCancellation);
                                if (_closedStreamIdleTimeout is not null)
                                    Volatile.Write(ref lastOutboundProgressTimestamp, _timeProvider.GetTimestamp());
                                i += sendingSize;
                            }
                        }

                        await WriteHeaderAsync(contextId, channel,
                            new YamuxHeader
                            {
                                Flags = YamuxHeaderFlags.Fin,
                                Type = YamuxHeaderType.WindowUpdate,
                                StreamID = streamId
                            }, token: state.OutboundCancellation);
                        outboundFinSent = true;
                        _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Upchannel finished writing", contextId, streamId);
                    }
                    catch (Exception e) when (state.OutboundCancellation.IsCancellationRequested &&
                                              e is ChannelClosedException or ChannelAbortedException or OperationCanceledException)
                    {
                        _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Outbound pump cancelled", contextId, streamId);
                    }
                    catch (ChannelClosedException e)
                    {
                        context.Activity?.AddEvent(new ActivityEvent($"exception {e.Message}"));
                        _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Closed due to transport disconnection", contextId, streamId);
                        // The transport may fail before the receive loop detects the disconnection.
                        AbortStream(state);
                    }
                    catch (Exception e)
                    {
                        using CancellationTokenSource resetTimeout = new(ControlTimeout, _timeProvider);
                        try
                        {
                            await WriteHeaderAsync(contextId, channel,
                                new YamuxHeader
                                {
                                    Flags = YamuxHeaderFlags.Rst,
                                    Type = YamuxHeaderType.WindowUpdate,
                                    StreamID = streamId
                                }, token: resetTimeout.Token);
                        }
                        catch (ChannelClosedException) when (resetTimeout.IsCancellationRequested)
                        {
                            _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Reset write timed out", contextId, streamId);
                        }
                        finally
                        {
                            _ = upChannel.AbortAsync();
                            RemoveStream(streamId, state);
                        }

                        if (e is ChannelAbortedException)
                        {
                            _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Upchannel aborted, resetting", contextId, streamId);
                        }
                        else
                        {
                            _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Unexpected error, closing: {error}", contextId, streamId, e.Message);
                        }
                    }
                });

                TrackWorker(CleanUpClosedStreamAsync());

                async Task ResetAbortedHalfClosedStreamAsync()
                {
                    // Cancellation can abort the stream after the outbound pump has already sent FIN.
                    if (!outboundFinSent || state.OutboundCancellation.IsCancellationRequested ||
                        !await IsAbortedAsync(upChannel))
                        return;

                    using CancellationTokenSource resetTimeout = new(ControlTimeout, _timeProvider);
                    await WriteHeaderAsync(contextId, channel,
                        new YamuxHeader
                        {
                            Flags = YamuxHeaderFlags.Rst,
                            Type = YamuxHeaderType.WindowUpdate,
                            StreamID = streamId
                        }, token: resetTimeout.Token);
                }

                async Task CleanUpClosedStreamAsync()
                {
                    try
                    {
                        await channelClosed.Task;
                        if (_closedStreamIdleTimeout is not { } closedStreamIdleTimeout)
                        {
                            await outboundPump;
                            await ResetAbortedHalfClosedStreamAsync();
                            return;
                        }

                        TimeSpan remaining = closedStreamIdleTimeout;
                        while (!outboundPump.IsCompleted)
                        {
                            try
                            {
                                await outboundPump.WaitAsync(remaining, _timeProvider);
                            }
                            catch (TimeoutException) when (!outboundPump.IsCompleted)
                            {
                                remaining = closedStreamIdleTimeout -
                                    _timeProvider.GetElapsedTime(Volatile.Read(ref lastOutboundProgressTimestamp));
                                if (remaining > TimeSpan.Zero)
                                    continue;

                                _logger?.LogWarning("Ctx({ctx}), stream {stream id}: Closed stream made no outbound progress for {timeout}; resetting",
                                    contextId, streamId, closedStreamIdleTimeout);
                                state.AbortOutbound();
                                await outboundPump;
                                using CancellationTokenSource resetTimeout = new(ControlTimeout, _timeProvider);
                                try
                                {
                                    await WriteHeaderAsync(contextId, channel,
                                        new YamuxHeader
                                        {
                                            Flags = YamuxHeaderFlags.Rst,
                                            Type = YamuxHeaderType.WindowUpdate,
                                            StreamID = streamId
                                        }, token: resetTimeout.Token);
                                }
                                catch (ChannelClosedException) when (resetTimeout.IsCancellationRequested)
                                {
                                    _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Reset write timed out", contextId, streamId);
                                }
                                break;
                            }
                        }
                        await outboundPump;
                        await ResetAbortedHalfClosedStreamAsync();
                    }
                    catch (Exception e)
                    {
                        _logger?.LogDebug(e, "Ctx({ctx}), stream {stream id}: Closed stream cleanup failed", contextId, streamId);
                    }
                    finally
                    {
                        RemoveStream(streamId, state);
                        state.Dispose();
                        _logger?.LogDebug("Ctx({ctx}), stream {stream id}: Closed", contextId, streamId);
                    }
                }

                _logger?.LogDebug("Stream {stream id}: Create up channel, {mode}", streamId, isListenerChannel ? "listen" : "dial");
            }
        }
        catch (ChannelClosedException)
        {
            _logger?.LogDebug("Ctx({ctx}): Closed due to transport disconnection", context.Id);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("Ctx({ctx}): Closed with exception \"{exception}\" {stackTrace}", context.Id, ex.Message, ex.StackTrace);
            await WriteGoAwayAsync(context.Id, channel, SessionTerminationCode.InternalError);
            await channel.CloseAsync();
        }
        finally
        {
            Timer? stoppedTimer;
            lock (admissionLock)
            {
                admission = AdmissionState.Closed;
                stoppedTimer = timer;
            }
            await channel.CloseAsync();
            lifetime.Cancel();
            AbortStreams();
            session?.Dispose();
            if (context.Token.CanBeCanceled || session is null || requestWorker.IsCompleted)
                await requestWorker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            else
            {
                // Legacy contexts may supply an application enumerable without cancellation support. Keep its
                // exceptions observed; built-in contexts always expose a cancellable lifetime.
                _ = requestWorker.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
            if (stoppedTimer is not null) await stoppedTimer.DisposeAsync();
            if (context.Token.CanBeCanceled)
            {
                while (true)
                {
                    Task[] pending;
                    lock (streamWorkers) pending = [.. streamWorkers];
                    if (pending.Length == 0) break;
                    await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    lock (streamWorkers) streamWorkers.ExceptWith(pending);
                }
            }
            // Without a lifetime token, legacy contexts can retain FIN payloads until the
            // application reads them. Their tracked workers still observe every exception.
        }

        void RemoveStream(int streamId, ChannelState state)
        {
            lock (admissionLock)
            {
                if (channels.TryRemove(new KeyValuePair<int, ChannelState>(streamId, state)) && state.IsInbound)
                    inboundStreamCount--;
            }
        }

        void AbortStreams()
        {
            foreach (ChannelState state in channels.Values)
            {
                context.Activity?.AddEvent(new ActivityEvent("abort an up chan"));
                AbortStream(state);
            }
        }

        void AbortStream(ChannelState state)
        {
            // Only the peer's FIN completes the inbound half: data received before it stays
            // readable and ends cleanly, while any other stream is aborted, never ended,
            // because its data may be truncated.
            state.AbortOutbound();
            _ = state.FinReceived ? state.Channel?.CloseReadAsync() : state.Channel?.AbortAsync();
        }

        void ExtendWindow(IChannel channel, string sessionId, int streamId, IOResult result, int consumedBytes)
        {
            if (result == IOResult.Ok)
            {
                if (channels.TryGetValue(streamId, out ChannelState? channelState))
                {
                    channelState.LocalWindow.RecordConsumed(consumedBytes);
                    int extendedBy = channelState.LocalWindow.ExtendIfNeeded();
                    if (extendedBy is not 0)
                    {
                        TrackWorker(WriteHeaderAsync(sessionId, channel,
                            new YamuxHeader
                            {
                                Type = YamuxHeaderType.WindowUpdate,
                                Length = extendedBy,
                                StreamID = streamId
                            }, token: lifetimeToken));
                    }
                }
            }
        }
    }

    private static async ValueTask<bool> IsAbortedAsync(IChannel channel)
    {
        using ReadResult status = await channel.ReadAsync(0, ReadBlockingMode.DoNotWait);
        return status.Result == IOResult.Aborted;
    }

    private async ValueTask<YamuxHeader> ReadHeaderAsync(string contextId, IReader reader, CancellationToken token = default)
    {
        using ReadResult read = await reader.ReadAsync(HeaderLength, token: token);
        YamuxHeader header = YamuxHeader.FromBytes(read.OrThrow().Span);
        _logger?.LogTrace("Ctx({ctx}), stream {stream id}: Receive type={type} flags={flags} length={length}", contextId, header.StreamID, header.Type, header.Flags, header.Length);
        return header;
    }

    private async Task WriteHeaderAsync(string contextId, IWriter writer, YamuxHeader header, CancellationToken token = default)
    {
        byte[] headerBuffer = new byte[HeaderLength];
        YamuxHeader.ToBytes(headerBuffer, ref header);

        _logger?.LogTrace("Ctx({ ctx}), stream {stream id}: Send type={type} flags={flags} length={length}", contextId, header.StreamID, header.Type, header.Flags, header.Length);
        await writer.WriteAsync(headerBuffer, token).OrThrow();
    }

    /// <summary>
    /// Writes the header and <paramref name="payload"/> in one contiguous DATA frame
    /// that the transport can retain beyond the application read's iteration.
    /// </summary>
    private ValueTask WriteDataFrameAsync(string contextId, IWriter writer, int streamId,
        ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        YamuxHeader header = new()
        {
            Type = YamuxHeaderType.Data,
            StreamID = streamId,
            Length = payload.Length
        };
        int frameLength = HeaderLength + header.Length;
        using PooledBuffer? pooled = header.Length >= MinimumPooledPayloadSize ? PooledBuffer.Rent(frameLength) : null;
        Memory<byte> frame = pooled is null ? new byte[frameLength] : pooled.Memory;
        YamuxHeader.ToBytes(frame.Span, ref header);
        payload.Span.CopyTo(frame.Span[HeaderLength..]);

        _logger?.LogTrace("Ctx({ ctx}), stream {stream id}: Send type={type} flags={flags} length={length}", contextId, header.StreamID, header.Type, header.Flags, header.Length);
        return (pooled is null
            ? writer.WriteAsync(frame, token)
            : writer.WriteAsync(pooled, frameLength, token: token)).OrThrow();
    }

    private async Task WriteGoAwayAsync(string contextId, IWriter channel, SessionTerminationCode code)
    {
        // Best effort: the session is going down, so a dead transport must never
        // fail the farewell write and fault the session task.
        using CancellationTokenSource timeout = new(ControlTimeout, _timeProvider);
        try
        {
            await WriteHeaderAsync(contextId, channel, new YamuxHeader
            {
                Type = YamuxHeaderType.GoAway,
                Length = (int)code,
                StreamID = 0,
            }, token: timeout.Token);
        }
        catch (Exception e)
        {
            _logger?.LogDebug(e, "Ctx({ctx}): GoAway write did not complete", contextId);
        }
    }
}
