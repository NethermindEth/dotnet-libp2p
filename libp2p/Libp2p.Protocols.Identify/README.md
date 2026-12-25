# Identify protocol

See the [libp2p spec](https://github.com/libp2p/specs/tree/master/identify)

Stored protocol metadata keeps every matching locally installed protocol, using
the local stack's order and strings, then fills any remaining slots up to 64 with
other advertised IDs in their received order. IDs are distinct; unknown IDs are
at most 128 UTF-8 bytes. Locally configured IDs reuse their local string even when
longer. The entry count is bounded by the greater of 64 and the number of
distinct locally installed protocol IDs. Remote ordering therefore cannot hide
a supported protocol version behind unrelated IDs.

## Reading until the stream ends

An identify may arrive in several length-prefixed messages, which are merged as
protobuf merges them: a later singular field replaces an earlier one and repeated
fields add up. Each message is at most 8 KiB and there are at most nine. The reader
takes messages until the remote closes its side of the stream, for Identify and for
Identify Push, and for every key type. This is how go-libp2p reads, and the
[specification](https://github.com/libp2p/specs/blob/master/identify/README.md#identify)
has the sender close the stream after writing.

Compatibility: earlier versions returned after the first message. A remote that
writes one complete identify and keeps the stream open used to succeed at once and
now fails when the 5 second read deadline expires. The reader does not return early
at the first signed peer record either, because a sender may put protocol IDs in a
message after it, and those would be lost.

When sending, an identify that fits in 8 KiB goes out as one message, as before. A
larger one, such as one with an ML-DSA key and its signed peer record, is spread over
up to nine messages.
