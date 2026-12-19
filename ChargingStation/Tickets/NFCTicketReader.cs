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

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.ChargingStation.Tickets
{

    /// <summary>
    /// A card in the field of one of the station's NFC readers - a phone that
    /// emulates one, or a card of plastic: what a reader's driver gives the
    /// station to speak to it.
    /// </summary>
    public interface INFCCard
    {

        /// <summary>
        /// Whether the reader takes APDUs of extended length (ISO/IEC 7816-4):
        /// a command of up to 65535 bytes of data, an answer of up to 65536.
        /// </summary>
        Boolean ExtendedLength { get; }

        /// <summary>
        /// Send a command APDU, and get its response APDU: its data and the
        /// two bytes of its status, SW1 and SW2.
        /// </summary>
        /// <param name="Command">The command APDU.</param>
        /// <param name="CancellationToken">Ends the wait: the card left the field.</param>
        Task<Byte[]> TransmitAsync(Byte[]             Command,
                                   CancellationToken  CancellationToken = default);

    }


    /// <summary>
    /// How an NFC exchange with a card ended.
    /// </summary>
    public enum NFCTicketOutcome
    {

        /// <summary>The card knows no ticket application: an ordinary card, or a phone without the app.</summary>
        NoTicketApplication,

        /// <summary>The station gives no challenge now: it has no id in the roaming networks, or its key cannot sign.</summary>
        NoChallenge,

        /// <summary>The exchange broke off: the card left the field, or answered what it must not.</summary>
        BrokenOff,

        /// <summary>The station decided on the ticket, and sent the phone its answer.</summary>
        Answered,

        /// <summary>The station decided on the ticket, and the phone was gone before its answer: it learns the outcome otherwise.</summary>
        DecidedNotTold

    }


    /// <summary>
    /// What came of an NFC exchange: how it ended, what the station decided,
    /// and why it broke off where it did.
    /// </summary>
    /// <param name="Outcome">How it ended.</param>
    /// <param name="Exchange">What the station decided on the map, where it got one.</param>
    /// <param name="Why">Why it ended before the answer, where it did.</param>
    public sealed record NFCTicketExchange(NFCTicketOutcome  Outcome,
                                           TicketExchange?   Exchange  = null,
                                           String?           Why       = null)
    {

        public override String ToString()
            => $"{Outcome}{(Exchange is not null ? $": {Exchange}" : "")}{(Why is not null ? $" - {Why}" : "")}";

    }


    /// <summary>
    /// The station as the reader of a phone that hands over a charging ticket
    /// over NFC (white paper "Charging Tickets", section 10.7): a card never
    /// speaks first, so the station leads - SELECT, CHALLENGE, GET TICKET,
    /// RESULT.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A command longer than one APDU is sent in command chaining, the bit
    /// 0x10 of its class set on all but its last piece; an answer longer than
    /// one comes in response chaining, "61 xx" and GET RESPONSE (ISO/IEC
    /// 7816-4, 5.3.4 and 5.3.3). Where the reader takes APDUs of extended
    /// length, they go in one APDU each where they fit.
    /// </para>
    /// <para>
    /// A card that does not answer the SELECT of the application with
    /// "90 00" is none of a phone with tickets - an ordinary card, which the
    /// reader's driver hands to the station as one.
    /// </para>
    /// </remarks>
    public sealed class NFCTicketReader
    {

        #region Data

        /// <summary>The most data of a short command APDU.</summary>
        public const Int32 ShortCommandData   = 255;

        /// <summary>The most data of an extended command APDU.</summary>
        public const Int32 ExtendedCommandData = 65535;

        private readonly ChargingStation station;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The NFC side of the given station.
        /// </summary>
        public NFCTicketReader(ChargingStation Station)
        {
            this.station = Station;
        }

        #endregion


        #region ExchangeAsync(Card, CancellationToken = default)

        /// <summary>
        /// Speak with a card that came into the field: hand a ticket over, where
        /// it is a phone with one.
        /// </summary>
        /// <param name="Card">The card.</param>
        /// <param name="CancellationToken">Ends it: the card left the field.</param>
        public async Task<NFCTicketExchange> ExchangeAsync(INFCCard           Card,
                                                           CancellationToken  CancellationToken = default)
        {

            using var conversation = new TicketConversation(station, "NFC");

            #region 1. SELECT the application: the phone's version and nonce

            Byte[] nonce;

            try
            {

                var selected = await Card.TransmitAsync([ 0x00, TicketTransport.Select, 0x04, 0x00,
                                                          (Byte) TicketTransport.NFCApplication.Length,
                                                          .. TicketTransport.NFCApplication,
                                                          0x00 ],
                                                        CancellationToken);

                if (StatusOf(selected) != 0x9000)
                    return new NFCTicketExchange(NFCTicketOutcome.NoTicketApplication,
                                                 Why: $"The card answered the SELECT of the ticket application with {StatusText(selected)}.");

                if (!TryReadSelected(DataOf(selected), out var nonceRead, out var notSelected))
                    return BrokenOff($"The phone's answer to SELECT is none: {notSelected}");

                nonce = nonceRead;

            }
            catch (Exception e) when (e is not OperationCanceledException || !CancellationToken.IsCancellationRequested)
            {
                return BrokenOff($"The card did not answer the SELECT: {e.Message}");
            }

            #endregion

            #region 2. CHALLENGE: the station's signed challenge

            if (!conversation.TryChallenge(nonce, out var signed, out var noChallenge))
            {
                station.Log.Warning($"A phone came to the NFC reader with a ticket, and this station gives no challenge: {noChallenge}", "tickets");
                return new NFCTicketExchange(NFCTicketOutcome.NoChallenge, Why: noChallenge);
            }

            try
            {
                if (await SendChainedAsync(Card, TicketTransport.Challenge, signed, CancellationToken) is String notTaken)
                    return BrokenOff($"The phone did not take the challenge: {notTaken}");
            }
            catch (Exception e) when (e is not OperationCanceledException || !CancellationToken.IsCancellationRequested)
            {
                return BrokenOff($"The phone did not take the challenge: {e.Message}");
            }

            #endregion

            #region 3. GET TICKET: the map, in response chaining

            Byte[] map;

            try
            {

                var (received, notReceived) = await ReceiveChainedAsync(Card, CancellationToken);

                if (received is null)
                    return BrokenOff($"The phone handed over no map: {notReceived}");

                map = received;

            }
            catch (Exception e) when (e is not OperationCanceledException || !CancellationToken.IsCancellationRequested)
            {
                return BrokenOff($"The phone handed over no map: {e.Message}");
            }

            #endregion

            #region 4. RESULT: the station's answer

            var exchange = conversation.Exchange(map);

            try
            {

                if (await SendChainedAsync(Card, TicketTransport.Result, exchange.Answer, CancellationToken) is String notTold)
                    return new NFCTicketExchange(NFCTicketOutcome.DecidedNotTold, exchange, $"The phone did not take the answer: {notTold}");

            }
            catch (Exception e)
            {
                return new NFCTicketExchange(NFCTicketOutcome.DecidedNotTold, exchange, $"The phone was gone before the answer: {e.Message}");
            }

            #endregion

            return new NFCTicketExchange(NFCTicketOutcome.Answered, exchange);

        }

        #endregion


        #region (private) BrokenOff(Why)

        private NFCTicketExchange BrokenOff(String Why)
        {
            station.Log.Info($"An NFC exchange with a phone broke off: {Why}", "tickets");
            return new NFCTicketExchange(NFCTicketOutcome.BrokenOff, Why: Why);
        }

        #endregion

        #region (private static) TryReadSelected(Data, out Nonce, out Why)

        /// <summary>
        /// The phone's answer to SELECT: {"v": 1, "nonce": h'16 bytes'}.
        /// </summary>
        private static Boolean TryReadSelected(Byte[]       Data,
                                               out Byte[]   Nonce,
                                               out String?  Why)
        {

            Nonce = [];

            if (!CBORValue.TryParse(Data, out var answer, out var notCBOR))
            {
                Why = $"it is no CBOR: {notCBOR}";
                return false;
            }

            try
            {

                if (!answer.TryGetValue("v", out var version) || !version.TryGetInt64(out var v) || v != TicketTransport.NFCVersion)
                {
                    Why = $"it is not of version {TicketTransport.NFCVersion}.";
                    return false;
                }

                if (!answer.TryGetValue("nonce", out var nonce) || !nonce.TryGetBytes(out var bytes) || bytes.Length != TicketTransport.NonceLength)
                {
                    Why = $"its \"nonce\" is not {TicketTransport.NonceLength} bytes.";
                    return false;
                }

                Nonce  = bytes;
                Why    = null;
                return true;

            }
            catch (CBORException e)
            {
                Why = $"it is no map: {e.Message}";
                return false;
            }

        }

        #endregion

        #region (private) SendChainedAsync(Card, Instruction, Data, CancellationToken)

        /// <summary>
        /// Send the given data in a command of the application, chained where
        /// it does not fit one APDU: null where every piece was answered
        /// "90 00", why not otherwise.
        /// </summary>
        private static async Task<String?> SendChainedAsync(INFCCard           Card,
                                                            Byte               Instruction,
                                                            Byte[]             Data,
                                                            CancellationToken  CancellationToken)
        {

            var most    = Card.ExtendedLength ? ExtendedCommandData : ShortCommandData;
            var pieces  = Data.Length == 0 ? [ Array.Empty<Byte>() ] : Data.Chunk(most).ToArray();

            for (var i = 0; i < pieces.Length; i++)
            {

                var last     = i == pieces.Length - 1;
                var piece    = pieces[i];
                var @class   = (Byte) (TicketTransport.ProprietaryClass | (last ? 0 : TicketTransport.ChainingBit));

                Byte[] command = piece.Length <= ShortCommandData
                                     ? [ @class, Instruction, 0x00, 0x00, (Byte) piece.Length, .. piece ]
                                     : [ @class, Instruction, 0x00, 0x00, 0x00, (Byte) (piece.Length >> 8), (Byte) piece.Length, .. piece ];

                var answer   = await Card.TransmitAsync(command, CancellationToken);

                if (StatusOf(answer) != 0x9000)
                    return $"piece {i + 1} of {pieces.Length} was answered with {StatusText(answer)}.";

            }

            return null;

        }

        #endregion

        #region (private) ReceiveChainedAsync(Card, CancellationToken)

        /// <summary>
        /// Ask for the map with GET TICKET, and the rest of it with GET RESPONSE
        /// for as long as the phone says "61 xx": the map, or why there is none.
        /// </summary>
        private static async Task<(Byte[]? Map, String? Why)> ReceiveChainedAsync(INFCCard           Card,
                                                                                   CancellationToken  CancellationToken)
        {

            var extended  = Card.ExtendedLength;
            var map       = new List<Byte>();

            Byte[] Ask(Byte Class, Byte Instruction, Byte Length)
                => extended
                       ? [ Class, Instruction, 0x00, 0x00, 0x00, 0x00, 0x00 ]
                       : [ Class, Instruction, 0x00, 0x00, Length ];

            var answer = await Card.TransmitAsync(Ask(TicketTransport.ProprietaryClass, TicketTransport.GetTicket, 0x00), CancellationToken);

            while (true)
            {

                map.AddRange(DataOf(answer));

                if (map.Count > TicketTransport.MaxMapLength)
                    return (null, $"the map is longer than the {TicketTransport.MaxMapLength} bytes this station takes.");

                var status = StatusOf(answer);

                if (status == 0x9000)
                    break;

                if ((status >> 8) != 0x61)
                    return (null, $"the phone answered with {StatusText(answer)}.");

                answer = await Card.TransmitAsync(Ask(0x00, TicketTransport.GetResponse, (Byte) (status & 0xFF)), CancellationToken);

            }

            return map.Count == 0
                       ? (null, "the phone answered with nothing.")
                       : ([.. map], null);

        }

        #endregion

        #region (private static) StatusOf(Answer) / DataOf(Answer) / StatusText(Answer)

        private static Int32 StatusOf(Byte[] Answer)
            => Answer.Length >= 2 ? (Answer[^2] << 8) | Answer[^1] : -1;

        private static Byte[] DataOf(Byte[] Answer)
            => Answer.Length >= 2 ? Answer[..^2] : [];

        private static String StatusText(Byte[] Answer)
            => Answer.Length >= 2 ? $"{Answer[^2]:X2} {Answer[^1]:X2}" : "no status";

        #endregion

    }

}
