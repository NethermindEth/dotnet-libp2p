// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;

TimeSpan replyTimeout = TimeSpan.FromSeconds(120);
Lock replyLock = new();
// The sample server sends one reply per prompt with no request IDs on the wire.
int pendingReplies = 0;
bool firstServerMessage = true;
TaskCompletionSource? repliesReceived = null;
var chatProtocol = new ChatProtocol
{
    OnServerMessage = msg =>
    {
        Console.WriteLine("AI: {0}", msg);
        lock (replyLock)
        {
            // The sample server's greeting can arrive after the first prompt is sent.
            bool isGreeting = firstServerMessage && msg == "Hello from AI!";
            firstServerMessage = false;
            if (!isGreeting && pendingReplies > 0 && --pendingReplies == 0)
            {
                repliesReceived?.TrySetResult();
            }
        }
    }
};

ServiceProvider serviceProvider = new ServiceCollection()
    .AddLogging(logging =>
    {
        logging.ClearProviders();
        logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "[HH:mm:ss.FFF]";
        });
        logging.SetMinimumLevel(args.Contains("--trace") ? LogLevel.Trace : LogLevel.Information);
    })
    .AddLibp2p(builder => builder.WithQuic().AddProtocol(chatProtocol))
    .BuildServiceProvider();

IPeerFactory peerFactory = serviceProvider.GetRequiredService<IPeerFactory>();

using CancellationTokenSource cancellation = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

const string TcpRemoteAddr = "/ip4/139.177.181.61/tcp/42000/p2p/12D3KooWBXu3uGPMkjjxViK6autSnFH5QaKJgTwW8CaSxYSD6yYL";
const string QuicRemoteAddr = "/ip4/139.177.181.61/udp/42000/quic-v1/p2p/12D3KooWBXu3uGPMkjjxViK6autSnFH5QaKJgTwW8CaSxYSD6yYL";

int messageIndex = Array.IndexOf(args, "--message");
string? singleMessage = messageIndex >= 0 && messageIndex < args.Length - 1
    ? string.Join(' ', args.Skip(messageIndex + 1))
    : null;

Multiaddress remoteAddr = args.FirstOrDefault(a => a.StartsWith('/')) ??
    (args.Contains("--quic") ? QuicRemoteAddr : TcpRemoteAddr);

try
{
    await using ILocalPeer localPeer = peerFactory.Create();
    ISession remotePeer = await localPeer.DialAsync(remoteAddr, cancellation.Token);
    using CancellationTokenSource inputCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
    Task chatTask = remotePeer.DialAsync<ChatProtocol>(cancellation.Token);
    try
    {
        Task readyTask = chatProtocol.Ready.Task.WaitAsync(cancellation.Token);
        if (await Task.WhenAny(chatTask, readyTask) == chatTask)
        {
            await chatTask;
            throw new InvalidOperationException("Chat protocol closed before it became ready.");
        }

        await readyTask;
        Func<string, Task<IOResult>> sendMessage = chatProtocol.OnClientMessage ??
            throw new InvalidOperationException("Chat protocol became ready without a send delegate.");

        Console.WriteLine("System: Connected via {0}", remotePeer.RemoteAddress);

        if (singleMessage is not null)
        {
            await SendMessageAsync(sendMessage, singleMessage);
        }
        else
        {
            ConsoleReader reader = new();
            while (!chatTask.IsCompleted)
            {
                Task<string?> read = reader.ReadLineAsync(inputCancellation.Token);
                if (await Task.WhenAny(read, chatTask) == chatTask || await read is not { } msg)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(msg))
                {
                    await SendMessageAsync(sendMessage, msg);
                }
            }
        }

        Task? pending = null;
        lock (replyLock)
        {
            if (pendingReplies > 0)
            {
                repliesReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = repliesReceived.Task;
            }
        }

        if (pending is not null)
        {
            try
            {
                await Task.WhenAny(pending, chatTask).WaitAsync(replyTimeout, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!pending.IsCompleted)
                {
                    Console.WriteLine("System: Chat closed before all replies arrived.");
                }
            }
            catch (TimeoutException)
            {
                Console.WriteLine("System: Timed out waiting for a reply.");
            }
        }
    }
    finally
    {
        inputCancellation.Cancel();
        await remotePeer.DisconnectAsync();
        try
        {
            await chatTask;
        }
        catch (OperationCanceledException) when (remotePeer.Closed.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            // Disconnecting cancels the outstanding protocol dial.
        }
        catch (ChannelClosedException)
        {
            // The remote can close the chat stream before the session closes.
        }
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine("System: Shutting down.");
}

async Task SendMessageAsync(Func<string, Task<IOResult>> sendMessage, string message)
{
    lock (replyLock)
    {
        pendingReplies++;
    }
    if (await sendMessage(message).WaitAsync(cancellation.Token) != IOResult.Ok)
    {
        throw new IOException("Failed to send chat message.");
    }
}
