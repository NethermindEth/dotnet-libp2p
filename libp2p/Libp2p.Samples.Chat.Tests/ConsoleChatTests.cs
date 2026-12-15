// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Libp2p.Core;
using NUnit.Framework;

namespace Nethermind.Libp2p.Samples.Chat.Tests;

public class ConsoleChatTests
{
    [TestCase(0, false, false, TestName = "EmptyInputExitsWithoutWaitingForAReply")]
    [TestCase(2, false, false, TestName = "EndOfInputWaitsForAllDelayedReplies")]
    [TestCase(1, true, false, TestName = "RemoteCloseEndsTheWaitForAReply")]
    [TestCase(1, false, true, TestName = "MessageArgumentWaitsForReplyAfterGreeting")]
    public async Task ConsoleChatHandlesEndOfInput(int promptCount, bool closeWithoutReply, bool useMessageArgument)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        string[] prompts = useMessageArgument
            ? ["command-line prompt"]
            : Enumerable.Range(0, promptCount).Select(i => i == 0 ? new string('a', 512 * 1024 - 1) : "second prompt").ToArray();
        ReplyProtocol protocol = new(promptCount, closeWithoutReply, deadline.Token);
        await using ServiceProvider services = new ServiceCollection().AddLibp2p(builder => builder.AddProtocol(protocol)).BuildServiceProvider();
        await using ILocalPeer listener = services.GetRequiredService<IPeerFactory>().Create();
        await listener.StartListenAsync(["/ip4/127.0.0.1/tcp/0"], deadline.Token);

        ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Chat.dll"));
        start.ArgumentList.Add(listener.ListenAddressesSnapshot.Single().ToString());
        if (useMessageArgument)
        {
            start.ArgumentList.Add("--message");
            start.ArgumentList.Add(prompts.Single());
        }
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the chat sample.");
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> errors = child.StandardError.ReadToEndAsync();
        try
        {
            if (!useMessageArgument)
            {
                await child.StandardInput.WriteLineAsync();
                foreach (string prompt in prompts)
                {
                    await child.StandardInput.WriteLineAsync(prompt.AsMemory(), deadline.Token);
                }
            }
            child.StandardInput.Close();
            protocol.InputClosed.TrySetResult();

            await child.WaitForExitAsync(deadline.Token);
            string stdout = await output;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(child.ExitCode, Is.Zero, stdout + await errors);
                Assert.That(stdout, Does.Contain("System: Connected via "));
                if (promptCount > 0)
                {
                    Assert.That(protocol.Received.Task.IsCompletedSuccessfully, Is.True, "The peer must receive each full prompt.");
                    if (protocol.Received.Task.IsCompletedSuccessfully)
                    {
                        Assert.That(await protocol.Received.Task, Is.EqualTo(prompts));
                    }
                }
                if (closeWithoutReply)
                {
                    Assert.That(stdout, Does.Contain("Chat closed before all replies arrived."));
                }
                else
                {
                    for (int i = 1; i <= promptCount; i++)
                    {
                        Assert.That(stdout, Does.Contain($"AI: delayed reply {i}"));
                    }
                }
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
            await Task.WhenAll(output, errors);
        }
    }

    private sealed class ReplyProtocol(int promptCount, bool closeWithoutReply, CancellationToken token)
        : SymmetricSessionProtocol, ISessionProtocol
    {
        public string Id => "/chat/1.0.0";
        public TaskCompletionSource InputClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string[]> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task ConnectAsync(IChannel channel, ISessionContext context, bool isListener)
        {
            if (promptCount == 0)
            {
                await channel;
                return;
            }

            string[] prompts = new string[promptCount];
            for (int i = 0; i < prompts.Length; i++)
            {
                prompts[i] = await channel.ReadLineAsync(1024 * 1024, token);
            }
            Received.TrySetResult(prompts);
            await InputClosed.Task.WaitAsync(token);
            await channel.WriteLineAsync("Hello from AI!", token);
            if (closeWithoutReply) return;

            for (int i = 1; i <= promptCount; i++)
            {
                await Task.Delay(350, token);
                await channel.WriteLineAsync($"delayed reply {i}", token);
            }
            await channel;
        }
    }
}
