// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

internal class ConsoleReader
{
    private readonly Lock _readLock = new();
    private Task<string?>? _pendingRead;

    public Task<string?> ReadLineAsync(CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
        {
            return Task.FromCanceled<string?>(token);
        }

        Task<string?> read;
        lock (_readLock)
        {
            if (_pendingRead is not { IsCompleted: false })
            {
                _pendingRead = Task.Run(Console.ReadLine);
            }
            read = _pendingRead;
        }

        return read.WaitAsync(token);
    }
}
