// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Nethermind.Libp2p.Core.Exceptions;

namespace Nethermind.Libp2p.Core;

public static class UnwrapResultExtensions
{
    /// <summary>Checks a read result without releasing its ownership lease.</summary>
    public static ReadOnlyMemory<byte> OrThrow(this ReadResult result)
    {
        if (result.Result != IOResult.Ok) throw new ChannelClosedException(result.Result);
        return result.Data;
    }

    public static async ValueTask OrThrow(this ValueTask<IOResult> self)
    {
        IOResult result = await self.ConfigureAwait(false);
        if (result != IOResult.Ok)
        {
            throw new ChannelClosedException(result);
        }
    }

    /// <summary>Releases the read and returns data that outlives it: pooled data is copied first.</summary>
    /// <remarks>To avoid the copy, use a using declaration for the awaited result and call its synchronous OrThrow overload.</remarks>
    public static async ValueTask<ReadOnlyMemory<byte>> OrThrow(this ValueTask<ReadResult> self)
    {
        using ReadResult result = await self.ConfigureAwait(false);
        ReadOnlyMemory<byte> data = result.OrThrow();
        return result.IsOwned ? data.ToArray() : data;
    }
}
