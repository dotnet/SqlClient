// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient.Parser
{
    internal partial class TdsParserStateObject
    {
        private TdsPacketMultiplexer _multiplexer;

        // Transitional accessor for existing receive-path checks.
        internal Packet PartialPacket => _multiplexer?.PartialPacket;

        public void ProcessSniPacket(PacketHandle packet, uint error)
        {
            // Handle the error conditions first
            if (error != 0)
            {
                if (_parser.State is TdsParserState.Closed or TdsParserState.Broken)
                {
                    // Do nothing with callback if closed or broken and error not 0 - callback can occur
                    // after connection has been closed.  PROBLEM IN NETLIB - DESIGN FLAW.
                    return;
                }

                AddError(_parser.ProcessSNIError(this));
                AssertValidState();
                return;
            }

            // No error initially, process the packet based on compability flags.
            if (LocalAppContextSwitches.UseCompatibilityProcessSni)
            {
                ProcessSniPacketCompat(packet);
            }
            else
            {
                ProcessSniPacketMultiplexed(packet);
            }
        }

        // Keep receive scheduling on the state object while framing state lives in the multiplexer.
        internal bool PartialPacketContainsCompletePacket()
        {
            return _multiplexer?.HasBufferedPacket == true;
        }

        public void ProcessSniPacketCompat(PacketHandle packet)
        {
            uint dataSize = 0;
            uint getDataError = SniPacketGetData(packet, _inBuff, ref dataSize);

            if (getDataError == TdsEnums.SNI_SUCCESS)
            {
                if (_inBuff.Length < dataSize)
                {
                    Debug.Assert(true, "Unexpected dataSize on Read");
                    throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
                }

                _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                _inBytesRead = (int)dataSize;
                _inBytesUsed = 0;

                if (_snapshot != null)
                {
                    _snapshot.AppendPacketData(_inBuff, _inBytesRead);
                    if (_snapshotStatus != SnapshotStatus.NotActive)
                    {
                        _snapshot.MoveNext();

                        #if DEBUG
                        _snapshot.AssertCurrent();
                        #endif
                    }
                }

                SniReadStatisticsAndTracing();
                SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParser.ReadNetworkPacketAsyncCallback | INFO | ADV | State Object Id {0}, Packet read. In Buffer: {1}, In Bytes Read: {2}", ObjectID, _inBuff, _inBytesRead);

                AssertValidState();
            }
            else
            {
                throw SQL.ParsingError(ParsingErrorState.ProcessSniPacketFailed);
            }
        }

        public void ProcessSniPacketMultiplexed(PacketHandle packet)
        {
            TdsPacketMultiplexer multiplexer = _multiplexer ??= new TdsPacketMultiplexer();
            uint dataSize = 0;
            bool usedPartialPacket = false;
            uint getDataError = 0;

            if (PartialPacketContainsCompletePacket())
            {
                Packet partialPacket = multiplexer.PartialPacket;
                // the partial packet can contain more than a single packet worth of data so to consume the
                //  partial packet we must use the CurrentLength not just the RequiredLength and then later
                //  the multiplexer will split out the complete packet for consumption and maintain the
                //  additional data
                SetBuffer(partialPacket.Buffer, 0, partialPacket.CurrentLength);
                multiplexer.ClearPartialPacket();
                getDataError = TdsEnums.SNI_SUCCESS;
                usedPartialPacket = true;
            }
            else
            {
                if (_inBytesRead != 0)
                {
                    NewBuffer(_inBuff.Length);
                }
                getDataError = GetSniPacket(packet, ref dataSize);
            }

            if (getDataError == TdsEnums.SNI_SUCCESS)
            {
                if (_inBuff.Length < dataSize)
                {
                    Debug.Assert(true, "Unexpected dataSize on Read");
                    throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
                }

                if (!usedPartialPacket)
                {
                    _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;

                    SetBuffer(_inBuff, 0, (int)dataSize);
                }

                bool recurse = false;
                bool appended = false;
                do
                {
                    if (recurse && appended)
                    {
                        NewBuffer(_inBuff.Length);
                        appended = false;
                    }
                    multiplexer.MultiplexPackets(
                        _inBuff, _inBytesUsed, _inBytesRead,
                        out int newDataOffset,
                        out int newDataLength,
                        out Packet remainderPacket,
                        out bool consumeInputDirectly,
                        out bool consumePartialPacket,
                        out bool remainderPacketProduced,
                        out recurse
                    );
                    bool bufferIsPartialCompleted = false;

                    // if a partial packet was reconstructed it must be handled first
                    if (consumePartialPacket)
                    {
                        // the partial packet has been processed by the multiplexer and should now have
                        //  only data from a single packet in it so we should use RequiredLength which
                        //  is defined by the packet header here not CurrentLength
                        Debug.Assert(PartialPacket != null && PartialPacket.RequiredLength == PartialPacket.CurrentLength);
                        if (_snapshot != null)
                        {
                            _snapshot.AppendPacketData(PartialPacket.Buffer, PartialPacket.RequiredLength);
                            NewBuffer(_inBuff.Length);
                            appended = true;
                        }
                        else
                        {
                            SetBuffer(PartialPacket.Buffer, 0, PartialPacket.RequiredLength);
                        }
                        bufferIsPartialCompleted = true;
                        multiplexer.ClearPartialPacket();
                    }

                    // if the remaining data can be processed directly it must be second
                    if (consumeInputDirectly)
                    {
                        // if some data was taken from the new packet adjust the counters
                        if (dataSize != newDataLength || 0 != newDataOffset)
                        {
                            SetBuffer(_inBuff, newDataOffset, newDataLength);
                        }

                        if (_snapshot != null)
                        {
                            _snapshot.AppendPacketData(_inBuff, _inBytesRead);
                            // if we SetBuffer here to clear the packet buffer we will break the attention handling which relies
                            // on the attention containing packet remaining in the active buffer even if we're appending to the
                            // snapshot so we will have to use the appended variable to prevent the same buffer being added again
                            //// NewBuffer(_inBuff.Length);
                            appended = true;
                        }
                        else
                        {
                            SetBuffer(_inBuff, 0, _inBytesRead);
                        }
                        bufferIsPartialCompleted = true;
                    }
                    else
                    {
                        // whatever is in the input buffer should not be directly consumed
                        // and is contained in the partial or remainder packets so make sure
                        // we don't process it
                        if (!bufferIsPartialCompleted)
                        {
                            NewBuffer(_inBuff.Length);
                        }
                    }

                    // if there is a remainder it must be last
                    if (remainderPacketProduced)
                    {
                        multiplexer.SetPartialPacket(remainderPacket);
                        if (appended && recurse)
                        {
                            // if we've appended to the snapshot already we can't recurse and append to it again because the
                            //   snapshot might be cleared by the async cleanup functions
                            // the only way to get a recurse output from the multiplexer is if it has produced a remainder packet so
                            //  assert that this is the case and the put the remainder packet in the partial packet so that it
                            //  can be picked up in another call.
                            recurse = false;
                        }
                        if (!bufferIsPartialCompleted)
                        {
                            // we are keeping the partial packet buffer so replace it with a new one
                            // unless we have already set the buffer to the partial packet buffer
                            NewBuffer(_inBuff.Length);
                        }
                    }

                } while (recurse && _snapshot != null);

                if (_snapshot != null)
                {
                    if (_snapshotStatus != SnapshotStatus.NotActive && appended)
                    {
                        _snapshot.MoveNext();
                    }
                }

                SniReadStatisticsAndTracing();
                SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParser.ReadNetworkPacketAsyncCallback | INFO | ADV | State Object Id {0}, Packet read. In Buffer {1}, In Bytes Read: {2}", ObjectID, _inBuff, (ushort)_inBytesRead);

                AssertValidState();
            }
            else
            {
                throw SQL.ParsingError(ParsingErrorState.ProcessSniPacketFailed);
            }
        }
    }
}
