// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using NUnit.Framework;

namespace Nethermind.Libp2p.Samples.Chat.Tests;

[NonParallelizable]
public class ConsoleReaderTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [TestCase("", null)]
    [TestCase("\n", "")]
    public async Task ReadLineAsyncDistinguishesEndOfInputFromABlankLine(string input, string? expected)
    {
        TextReader original = Console.In;
        using StringReader redirected = new(input);
        Console.SetIn(redirected);

        try
        {
            ConsoleReader reader = new();
            string? line = await reader.ReadLineAsync().WaitAsync(TestTimeout);
            Assert.That(line, Is.EqualTo(expected));
        }
        finally
        {
            Console.SetIn(original);
        }
    }

    [Test]
    public async Task CancelingOneWaitDoesNotCancelTheSharedRead()
    {
        TextReader original = Console.In;
        using BlockingReader redirected = new();
        using CancellationTokenSource cancellation = new();
        Console.SetIn(redirected);

        try
        {
            ConsoleReader reader = new();
            Task<string?> canceled = reader.ReadLineAsync(cancellation.Token);
            await redirected.Started.Task.WaitAsync(TestTimeout);

            cancellation.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await canceled.WaitAsync(TestTimeout));

            Task<string?> next = reader.ReadLineAsync();
            redirected.Result.SetResult("message");
            Assert.That(await next.WaitAsync(TestTimeout), Is.EqualTo("message"));
            Assert.That(redirected.ReadCount, Is.EqualTo(1));
        }
        finally
        {
            redirected.Result.TrySetResult(null);
            Console.SetIn(original);
        }
    }

    private sealed class BlockingReader : TextReader
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount { get; private set; }

        public override string? ReadLine()
        {
            ReadCount++;
            Started.TrySetResult();
            return Result.Task.GetAwaiter().GetResult();
        }
    }
}
