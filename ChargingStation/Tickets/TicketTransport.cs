/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of ChargingStation <https://github.com/OpenChargingCloud/ChargingStation>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.ChargingStation.Tickets
{

    /// <summary>
    /// What travels between a phone and this station when a charging ticket
    /// is handed over (white paper "Charging Tickets", section 10.7): the NFC
    /// application and its commands, the BLE service and its characteristics,
    /// the map the phone sends and the answer it gets.
    /// </summary>
    public static class TicketTransport
    {

        #region NFC

        /// <summary>
        /// The NFC application the phone emulates a card of: "OCCTKT" behind
        /// F0, a proprietary AID of category F (ISO/IEC 7816-5). Its version is
        /// not in it, but in the answer to SELECT.
        /// </summary>
        public static readonly Byte[]  NFCApplication     = [ 0xF0, 0x4F, 0x43, 0x43, 0x54, 0x4B, 0x54 ];

        /// <summary>The proprietary class of ISO/IEC 7816-4 the commands of the application are of.</summary>
        public const           Byte    ProprietaryClass   = 0x80;

        /// <summary>The bit of the class that says a command is chained, and not its last (ISO/IEC 7816-4, 5.4.1).</summary>
        public const           Byte    ChainingBit        = 0x10;

        /// <summary>CHALLENGE: the station sends its signed challenge.</summary>
        public const           Byte    Challenge          = 0x10;

        /// <summary>GET TICKET: the phone answers with the map of the ticket and its request.</summary>
        public const           Byte    GetTicket          = 0x20;

        /// <summary>RESULT: the station sends its answer.</summary>
        public const           Byte    Result             = 0x30;

        /// <summary>SELECT by name (ISO/IEC 7816-4).</summary>
        public const           Byte    Select             = 0xA4;

        /// <summary>GET RESPONSE (ISO/IEC 7816-4): the next bytes of an answer in response chaining.</summary>
        public const           Byte    GetResponse        = 0xC0;

        /// <summary>The version of the application this station speaks: the "v" of the answer to SELECT.</summary>
        public const           Int64   NFCVersion         = 1;

        #endregion

        #region BLE

        /// <summary>The GATT service of the station, its UUID alone in its advertisement.</summary>
        public static readonly Guid    BLEService         = Guid.Parse("b4d73cff-3858-4207-a70d-9f49affd77e7");

        /// <summary>The phone writes its nonce; the station indicates its challenge.</summary>
        public static readonly Guid    BLEChallenge       = Guid.Parse("5165c869-edcb-4879-ae43-b94a9820d716");

        /// <summary>The phone writes the map, in pieces.</summary>
        public static readonly Guid    BLERequest         = Guid.Parse("e9264bd6-2596-4c87-b02d-d013486b2f1d");

        /// <summary>The station indicates its answer.</summary>
        public static readonly Guid    BLEResult          = Guid.Parse("e22ed1ab-d92d-4584-b4ba-199d47c5cc40");

        #endregion

        #region Lengths

        /// <summary>The length of the phone's nonce.</summary>
        public const           Int32   NonceLength        = 16;

        /// <summary>
        /// The longest map this station takes: 64 KiB, some seven times what a
        /// ticket and a request of the composite take (some 9.3 KB).
        /// </summary>
        public const           Int32   MaxMapLength       = 64 * 1024;

        #endregion


        #region (static) TryReadMap(Map, out Ticket, out Kind, out Request, out Why)

        /// <summary>
        /// The ticket and the request of the map a phone sends:
        /// {"ticket": h'...', "start": h'...'} to start, {"ticket": h'...',
        /// "stop": h'...'} to stop - each the bytes of its COSE_Sign.
        /// </summary>
        /// <param name="Map">The map, as it came.</param>
        /// <param name="Ticket">The ticket.</param>
        /// <param name="Kind">"start" or "stop", where the map says which.</param>
        /// <param name="Request">The start or the stop request.</param>
        /// <param name="Why">Why it is no such map.</param>
        public static Boolean TryReadMap(Byte[]                            Map,
                                         out Byte[]?                       Ticket,
                                         out String?                       Kind,
                                         out Byte[]?                       Request,
                                         [NotNullWhen(false)] out String?  Why)
        {

            Ticket   = null;
            Kind     = null;
            Request  = null;

            if (!CBORValue.TryParse(Map, out var map, out var notCBOR))
            {
                Why = $"What the phone sent is no CBOR: {notCBOR}";
                return false;
            }

            try
            {

                if (!map.TryGetValue("ticket", out var ticket) || !ticket.TryGetBytes(out Ticket))
                {
                    Why = "What the phone sent names no ticket: \"ticket\", the bytes of its COSE_Sign.";
                    return false;
                }

                var start = map.TryGetValue("start", out var startValue) && startValue.TryGetBytes(out var startBytes) ? startBytes : null;
                var stop  = map.TryGetValue("stop",  out var stopValue)  && stopValue. TryGetBytes(out var stopBytes)  ? stopBytes  : null;

                if ((start is null) == (stop is null))
                {
                    Why = "What the phone sent carries either a start request (\"start\") or a stop request (\"stop\"), the bytes of its COSE_Sign.";
                    return false;
                }

                Kind     = start is not null ? "start" : "stop";
                Request  = start ?? stop;
                Why      = null;
                return true;

            }
            catch (CBORException e)
            {
                Why = $"What the phone sent is no map: {e.Message}";
                return false;
            }

        }

        #endregion

        #region (static) Answer(Kind, Done, Reason = null)

        /// <summary>
        /// The station's answer to the phone, unsigned: {"started": true}, or
        /// {"started": false, "reason": "..."} - to a stop "stopped".
        /// </summary>
        /// <param name="Kind">"start" or "stop".</param>
        /// <param name="Done">Whether it started - or stopped.</param>
        /// <param name="Reason">Why not.</param>
        public static Byte[] Answer(String   Kind,
                                    Boolean  Done,
                                    String?  Reason = null)
        {

            var key = Kind == "stop" ? "stopped" : "started";

            return (Done
                        ? CBORValue.FromMap([ new (key, true) ])
                        : CBORValue.FromMap([ new (key, false), new ("reason", Reason ?? "Unknown") ])
                   ).ToByteArray();

        }

        #endregion

        #region (static) Frames(Bytes, MTU)

        /// <summary>
        /// The pieces the given bytes go in over BLE: of the ATT MTU less the
        /// three bytes of opcode and handle each, the first beginning with the
        /// length of the bytes, four bytes, big-endian - as the phone writes
        /// the map, the station indicates its challenge and its answer.
        /// </summary>
        /// <param name="Bytes">What is to go.</param>
        /// <param name="MTU">The ATT MTU agreed, 23 at the least.</param>
        public static IReadOnlyList<Byte[]> Frames(Byte[]  Bytes,
                                                   Int32   MTU)
        {

            if (MTU < 23)
                throw new ArgumentOutOfRangeException(nameof(MTU), MTU, "An ATT MTU is 23 bytes at the least.");

            var framed = new Byte[4 + Bytes.Length];
            BinaryPrimitives.WriteUInt32BigEndian(framed, (UInt32) Bytes.Length);
            Bytes.CopyTo(framed, 4);

            return framed.Chunk(MTU - 3).ToArray();

        }

        #endregion

    }


    /// <summary>
    /// The pieces of a map a phone writes over BLE, put together: the first
    /// begins with the map's length, four bytes, big-endian.
    /// </summary>
    public sealed class TicketFrameAssembler
    {

        #region Data

        private readonly List<Byte>  received = [];
        private          Int64?      length;

        #endregion

        #region Properties

        /// <summary>Whether a map is begun and not yet complete.</summary>
        public Boolean IsBegun
            => received.Count > 0;

        #endregion

        #region TryAdd(Piece, out Map, out Why)

        /// <summary>
        /// Add a piece: the map, once it is complete; nothing while it is not;
        /// an error where the pieces hold more than the length says, or the
        /// length is none this station takes - which begins it anew.
        /// </summary>
        /// <param name="Piece">The piece, as it was written.</param>
        /// <param name="Map">The map, once complete.</param>
        /// <param name="Why">Why the pieces are no map.</param>
        public Boolean TryAdd(Byte[]       Piece,
                              out Byte[]?  Map,
                              out String?  Why)
        {

            Map = null;
            Why = null;

            received.AddRange(Piece);

            if (length is null && received.Count >= 4)
            {

                length = BinaryPrimitives.ReadUInt32BigEndian([.. received.Take(4)]);

                if (length is 0 or > TicketTransport.MaxMapLength)
                {
                    Why = $"A map of {length} bytes is none this station takes: 1 to {TicketTransport.MaxMapLength} bytes.";
                    Reset();
                    return false;
                }

            }

            if (length is null || received.Count - 4 < length)
                return true;

            if (received.Count - 4 > length)
            {
                Why = $"The pieces hold {received.Count - 4} bytes, and the map is {length}.";
                Reset();
                return false;
            }

            Map = [.. received.Skip(4)];
            Reset();
            return true;

        }

        #endregion

        #region Reset()

        /// <summary>
        /// Begin anew.
        /// </summary>
        public void Reset()
        {
            received.Clear();
            length = null;
        }

        #endregion

    }

}
