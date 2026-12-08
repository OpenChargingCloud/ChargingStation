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

using System.Diagnostics.CodeAnalysis;

using cloud.charging.open.protocols.WWCP.ChargingTickets;

#endregion

namespace cloud.charging.open.ChargingStation.Tickets
{

    /// <summary>
    /// What came of a map a phone handed over: the start or the stop it was,
    /// and the answer the phone is sent.
    /// </summary>
    /// <param name="Answer">The answer, as the phone is sent it.</param>
    /// <param name="Start">What became of a start, where it was one.</param>
    /// <param name="Stop">What became of a stop, where it was one.</param>
    /// <param name="Why">Why the map was neither, where it was not.</param>
    public sealed record TicketExchange(Byte[]       Answer,
                                        TicketStart? Start  = null,
                                        TicketStop?  Stop   = null,
                                        String?      Why    = null)
    {

        public override String ToString()
            => Start?.ToString() ?? Stop?.ToString() ?? $"no map: {Why}";

    }


    /// <summary>
    /// One NFC field or one BLE connection a phone hands a charging ticket
    /// over in (white paper "Charging Tickets", sections 10.5 and 10.7): it
    /// holds one challenge at a time, for a minute at the most, and lets go of
    /// it after a start, a stop or an error, and when it ends.
    /// </summary>
    public sealed class TicketConversation : IDisposable
    {

        #region Data

        private readonly ChargingStation  station;
        private readonly Lock             conversationLock  = new();
        private          Byte[]?          challenge;
        private          Boolean          ended;

        #endregion

        #region Properties

        /// <summary>
        /// Over what the phone talks: "NFC" or "BLE", for the log.
        /// </summary>
        public String   Over            { get; }

        /// <summary>
        /// Whether it holds a challenge.
        /// </summary>
        public Boolean  HoldsChallenge
        {
            get
            {
                lock (conversationLock)
                    return challenge is not null;
            }
        }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// A conversation with a phone over NFC or BLE.
        /// </summary>
        /// <param name="Station">The station.</param>
        /// <param name="Over">"NFC" or "BLE".</param>
        public TicketConversation(ChargingStation  Station,
                                  String           Over)
        {
            this.station  = Station;
            this.Over     = Over;
        }

        #endregion


        #region TryChallenge(Nonce, out Signed, out Error)

        /// <summary>
        /// Answer the phone's nonce with this station's signed challenge - the
        /// one this conversation holds from now on, in place of any before.
        /// </summary>
        /// <param name="Nonce">The 16 bytes of the phone.</param>
        /// <param name="Signed">The challenge, the COSE_Sign1 as the phone is sent it.</param>
        /// <param name="Error">Why there is none.</param>
        public Boolean TryChallenge(Byte[]                                Nonce,
                                    [NotNullWhen(true)]  out Byte[]?      Signed,
                                    [NotNullWhen(false)] out String?      Error)
        {

            Signed = null;

            lock (conversationLock)
            {

                if (ended)
                {
                    Error = $"The {Over} conversation is over.";
                    return false;
                }

                LetGo();

                if (!station.TryIssueStationChallenge(Nonce, out var issued, out Error))
                    return false;

                challenge  = issued.Challenge;
                Signed     = issued.Bytes;
                return true;

            }

        }

        #endregion

        #region Exchange(Map)

        /// <summary>
        /// The phone's map, decided on with the challenge this conversation
        /// holds - which it lets go of, whatever comes of it.
        /// </summary>
        /// <param name="Map">The map, as it came: {"ticket", "start"} or {"ticket", "stop"}.</param>
        public TicketExchange Exchange(Byte[] Map)
        {

            Byte[]? held;

            lock (conversationLock)
            {
                held       = challenge;
                challenge  = null;
            }

            try
            {

                if (!TicketTransport.TryReadMap(Map, out var ticket, out var kind, out var request, out var why))
                {

                    station.Log.Warning($"A phone handed over no ticket over {Over}: {why}", "tickets");

                    // A map that cannot be read is answered as a ticket that
                    // cannot be read (section 10.7).
                    return new TicketExchange(TicketTransport.Answer(kind ?? "start",
                                                                     false,
                                                                     ticket is null
                                                                         ? nameof(TicketRefusal.BadSignature)
                                                                         : nameof(TicketRefusal.BadStartRequest)),
                                              Why: why);

                }

                if (kind == "stop")
                {
                    var stop = station.TryStopOnTicket(held, ticket!, request!);
                    return new TicketExchange(stop.ToAnswer(), Stop: stop);
                }

                var start = station.TryStartOnTicket(held, ticket!, request!);
                return new TicketExchange(start.ToAnswer(), Start: start);

            }
            finally
            {
                if (held is not null)
                    station.DropTicketChallenge(held);
            }

        }

        #endregion

        #region Dispose()

        /// <summary>
        /// The NFC field or the BLE connection is gone: its challenge with it.
        /// </summary>
        public void Dispose()
        {
            lock (conversationLock)
            {
                ended = true;
                LetGo();
            }
        }

        #endregion


        #region (private) LetGo()

        private void LetGo()
        {
            if (challenge is not null)
            {
                station.DropTicketChallenge(challenge);
                challenge = null;
            }
        }

        #endregion

    }

}
