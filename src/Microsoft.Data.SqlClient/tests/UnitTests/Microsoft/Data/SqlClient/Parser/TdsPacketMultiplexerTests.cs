// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies packet framing across receive boundaries and delivery of retained bytes in wire order.</summary>
public sealed class TdsPacketMultiplexerTests
{
    /// <summary>Packet payload lengths and the lengths of successive receives of the same byte stream.</summary>
    public static TheoryData<int[], int[]> PacketSequences => new()
    {
        { [40, 40, 40, 40], [48, 48, 48, 48] }, // Complete packets in separate reads.
        { [40, 40, 40, 20], [48, 48, 48, 28] }, // A shorter final packet.
        { [4, 4], [6, 12, 6] }, // A read completes one header and starts the next.
        { [30, 10, 30], [38, 38, 18] }, // A complete packet followed by a partial payload.
        { [40, 40, 40, 40], [48, 31, 48, 48, 17] }, // Multiple packets with split payloads.
        { [40, 40, 40, 20], [48, 31, 48, 45] }, // A split payload followed by a shorter final packet.
        { [26, 10, 10], [70] }, // Three complete packets in one read.
        { [792, 80, 21], [700, 217] }, // Completing the first packet leaves two complete packets.
        { [4], [1, 2, 3, 3, 3] }, // A header and payload each span multiple reads.
        { [4, 4], [13, 11] }, // A complete packet followed by one byte of the next header.
    };

    /// <summary>A complete packet can be consumed directly from its original range in the receive buffer.</summary>
    [Theory]
    [InlineData(0, 0)]   // A header with an empty payload.
    [InlineData(20, 0)]  // A complete packet starting at the beginning of the receive buffer.
    [InlineData(300, 3)] // A length that uses both bytes, at a nonzero receive offset.
    public void MultiplexPackets_CompletePacket_ConsumesOriginalBufferRange(int payloadLength, int offset)
    {
        // Arrange
        TdsPacketMultiplexer multiplexer = new();
        byte[] packet = TdsPacketTestData.CreateResponse(new byte[payloadLength]);
        byte[] buffer = new byte[offset + packet.Length + 1];
        packet.CopyTo(buffer, offset);

        // Act
        var result = Frame(multiplexer, buffer, offset, packet.Length);

        // Assert
        Assert.Equal((offset, packet.Length), result.Input);
        Assert.Equal(packet, buffer.AsSpan(offset, packet.Length).ToArray());
        Assert.False(result.ConsumePartial);
        Assert.Null(result.Remainder);
    }

    /// <summary>Framing an empty receive on an idle multiplexer leaves it ready for a later read.</summary>
    [Fact]
    public void MultiplexPackets_EmptyReceive_ProducesNoPacket()
    {
        // Arrange
        TdsPacketMultiplexer multiplexer = new();

        // Act
        var result = Frame(multiplexer, Array.Empty<byte>(), 0, 0);

        // Assert
        Assert.Null(result.Input);
        Assert.False(result.ConsumePartial);
        Assert.Null(result.Remainder);
        Assert.False(multiplexer.HasCompletePacket);
    }

    /// <summary>A fragment stays buffered until the remaining bytes complete the original packet.</summary>
    [Theory]
    [InlineData(1)]                       // The length field is entirely in the second read.
    [InlineData(3)]                       // The length field itself straddles the reads.
    [InlineData(6)]                       // The first read contains most of the header.
    [InlineData(TdsEnums.HEADER_LEN)]     // The header arrives before the payload.
    [InlineData(TdsEnums.HEADER_LEN + 2)] // The payload straddles the reads.
    public void MultiplexPackets_SplitPacket_OnlyDeliversAfterCompletion(int firstReadLength)
    {
        // Arrange
        TdsPacketMultiplexer multiplexer = new();
        byte[] packet = TdsPacketTestData.CreateResponse(new byte[] { 0x19, 0x28, 0x37, 0x46 });
        byte[] firstRead = new byte[packet.Length];
        packet.AsSpan(0, firstReadLength).CopyTo(firstRead);
        byte[] secondRead = packet.AsSpan(firstReadLength).ToArray();

        // Act
        var first = Frame(multiplexer, firstRead, 0, firstReadLength);
        Packet partial = Assert.IsType<Packet>(first.Remainder);
        multiplexer.SetPartialPacket(partial);
        bool readyAfterFirstRead = multiplexer.HasCompletePacket;
        var second = Frame(multiplexer, secondRead, 0, secondRead.Length);

        // Assert
        Assert.Null(first.Input);
        Assert.False(first.ConsumePartial);
        Assert.False(readyAfterFirstRead);
        Assert.Null(second.Input);
        Assert.True(second.ConsumePartial);
        Assert.Null(second.Remainder);
        Assert.True(multiplexer.HasCompletePacket);
        Assert.Equal(packet, PacketBytes(partial));
    }

    /// <summary>Framing mixed receives delivers each original packet exactly once and in wire order.</summary>
    [Theory]
    [MemberData(nameof(PacketSequences))]
    public void MultiplexPackets_PacketSequence_PreservesPacketBoundariesAndOrder(int[] payloadLengths, int[] readLengths)
    {
        // Arrange
        TdsPacketMultiplexer multiplexer = new();
        byte[][] packets = payloadLengths.Select((length, index) =>
        {
            byte[] payload = Enumerable.Range(index, length).Select(value => unchecked((byte)value)).ToArray();
            return TdsPacketTestData.CreateResponse(payload, packetId: (byte)(index + 1));
        }).ToArray();
        byte[] stream = packets.SelectMany(packet => packet).ToArray();
        Assert.Equal(stream.Length, readLengths.Sum());
        int bufferSize = Math.Max(packets.Max(packet => packet.Length), readLengths.Max());
        List<byte[]> delivered = new();

        // Act
        int streamOffset = 0;
        foreach (int readLength in readLengths)
        {
            // A receive buffer can be retained to finish the packet on a later read.
            byte[] buffer = new byte[bufferSize];
            stream.AsSpan(streamOffset, readLength).CopyTo(buffer);
            streamOffset += readLength;
            Deliver(multiplexer, buffer, readLength, delivered);

            // Drain ready packets before accepting the next receive. Each drain must deliver one packet.
            while (multiplexer.HasCompletePacket)
            {
                int deliveredCount = delivered.Count;
                Deliver(multiplexer, new byte[bufferSize], 0, delivered);
                Assert.Equal(deliveredCount + 1, delivered.Count);
                Assert.True(delivered.Count <= packets.Length);
            }
        }

        // Assert
        Assert.Equal(packets, delivered.ToArray());
        Assert.Null(multiplexer.PartialPacket);
    }

    /// <summary>A split packet at the ID wrap retains its header and payload between the neighboring packets.</summary>
    [Fact]
    public void MultiplexPackets_SplitPacketWithIdZero_PreservesBytesAndOrder()
    {
        // Arrange
        TdsPacketMultiplexer multiplexer = new();
        byte[] beforeWrap = TdsPacketTestData.CreateResponse(new byte[] { 0x21 }, packetId: byte.MaxValue, status: 0);
        byte[] atWrap = TdsPacketTestData.CreateResponse(new byte[] { 0x31, 0x32 }, packetId: 0, status: 0);
        byte[] afterWrap = TdsPacketTestData.CreateResponse(new byte[] { 0x41 }, packetId: 1);

        // Split the header of packet 0 across reads. The second read also contains all of packet 1.
        const int split = 3;
        byte[] firstRead = beforeWrap.Concat(atWrap.Take(split)).ToArray();
        byte[] secondRead = atWrap.Skip(split).Concat(afterWrap).ToArray();
        List<byte[]> delivered = new();

        // Act
        Deliver(multiplexer, firstRead, firstRead.Length, delivered);
        Deliver(multiplexer, secondRead, secondRead.Length, delivered);
        Deliver(multiplexer, Array.Empty<byte>(), 0, delivered);

        // Assert
        Assert.Equal(new[] { beforeWrap, atWrap, afterWrap }, delivered.ToArray());
        Assert.Null(multiplexer.PartialPacket);
    }

    /// <summary>Replacing retained bytes would lose the first packet, so the multiplexer rejects the replacement.</summary>
    [Fact]
    public void SetPartialPacket_AlreadyHasRetainedPacket_RejectsReplacement()
    {
        // Arrange
        TdsPacketMultiplexer multiplexer = new();
        Packet original = Assert.IsType<Packet>(Frame(multiplexer, [TdsEnums.MT_TOKENS], 0, 1).Remainder);
        Packet replacement = Assert.IsType<Packet>(Frame(multiplexer, [TdsEnums.MT_PRELOGIN], 0, 1).Remainder);
        multiplexer.SetPartialPacket(original);

        // Act
        var error = Record.Exception(() => multiplexer.SetPartialPacket(replacement));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Same(original, multiplexer.PartialPacket);
    }

    /// <summary>Clearing a ready packet discards its bytes before the next receive.</summary>
    [Fact]
    public void ClearPartialPacket_CompleteRemainder_DiscardsRetainedPacket()
    {
        // Arrange
        TdsPacketMultiplexer multiplexer = new();
        byte[] firstPacket = TdsPacketTestData.CreateResponse(new byte[] { 0x12 });
        byte[] secondPacket = TdsPacketTestData.CreateResponse(new byte[] { 0x34 });
        byte[] buffer = firstPacket.Concat(secondPacket).ToArray();
        Packet remainder = Assert.IsType<Packet>(Frame(multiplexer, buffer, 0, buffer.Length).Remainder);
        multiplexer.SetPartialPacket(remainder);
        Assert.True(multiplexer.HasCompletePacket);

        // Act
        multiplexer.ClearPartialPacket();

        // Assert
        Assert.False(multiplexer.HasCompletePacket);
        Assert.Null(multiplexer.PartialPacket);
    }

    /// <summary>Invokes framing and verifies the consistency of the caller's delivery instructions.</summary>
    /// <param name="multiplexer">The component being tested.</param>
    /// <param name="buffer">The receive buffer.</param>
    /// <param name="offset">The start of the data in the receive buffer.</param>
    /// <param name="length">The number of bytes supplied by the receive.</param>
    /// <returns>The range to deliver directly, whether to deliver the retained packet, and any new remainder.</returns>
    private static ((int Offset, int Length)? Input, bool ConsumePartial, Packet? Remainder) Frame(
        TdsPacketMultiplexer multiplexer, byte[] buffer, int offset, int length)
    {
        multiplexer.MultiplexPackets(buffer, offset, length, out int inputOffset, out int inputLength,
            out Packet? remainder, out bool consumeInput, out bool consumePartial, out bool createdRemainder,
            out bool recurse);

        Assert.False(consumeInput && consumePartial);
        Assert.Equal(remainder is not null, createdRemainder);
        Assert.Equal(remainder?.ContainsCompletePacket ?? false, recurse);
        return (consumeInput ? (inputOffset, inputLength) : null, consumePartial, remainder);
    }

    /// <summary>Delivers whichever packet framing made available and retains any remainder for the next call.</summary>
    /// <param name="multiplexer">The component being tested.</param>
    /// <param name="buffer">The receive buffer, with room to retain a remainder.</param>
    /// <param name="length">The number of received bytes in the buffer.</param>
    /// <param name="delivered">The packets delivered so far.</param>
    private static void Deliver(TdsPacketMultiplexer multiplexer, byte[] buffer, int length, List<byte[]> delivered)
    {
        var result = Frame(multiplexer, buffer, 0, length);
        if (result.Input is { } input)
        {
            delivered.Add(buffer.AsSpan(input.Offset, input.Length).ToArray());
        }

        if (result.ConsumePartial)
        {
            delivered.Add(PacketBytes(multiplexer.PartialPacket));
            multiplexer.ClearPartialPacket();
        }

        if (result.Remainder is { } remainder)
        {
            multiplexer.SetPartialPacket(remainder);
        }
    }

    /// <summary>Copies only the bytes the retained packet currently owns.</summary>
    /// <param name="packet">The packet to capture before its buffer can be reused.</param>
    /// <returns>The packet's bytes, without unused buffer capacity.</returns>
    private static byte[] PacketBytes(Packet packet) => packet.Buffer.AsSpan(0, packet.CurrentLength).ToArray();
}
