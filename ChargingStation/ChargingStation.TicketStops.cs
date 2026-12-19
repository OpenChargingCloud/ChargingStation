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

using System.Security.Cryptography;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.ChargingTickets;

using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.ChargingStation.Tickets;
using cloud.charging.open.ChargingStation.Transactions;
using org.GraphDefined.Vanaheimr.COSE;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// Stopping a charge on a charging ticket when the phone that started it
    /// asks (white paper "Charging Tickets", sections 10.6 and 10.7): a stop
    /// request of version 2 with a new challenge of this station, naming the
    /// start it ends by the SHA-256 of the start request as it was sent.
    /// </summary>
    public partial class ChargingStation
    {

        #region DropTicketChallenge(Challenge)

        /// <summary>
        /// Let go of a challenge this station gave: the NFC field or the BLE
        /// connection it was given in is gone, or a new one replaces it there.
        /// </summary>
        /// <param name="Challenge">The 16 bytes of the challenge.</param>
        public void DropTicketChallenge(Byte[] Challenge)
        {
            lock (ticketStartLock)
                ticketChallenges.Remove(Convert.ToHexString(Challenge));
        }

        #endregion

        #region TryStopOnTicket(Challenge, Ticket, StopRequest)

        /// <summary>
        /// Stop the charge this station started on a charging ticket, where
        /// the stop request is the ticket key's, of version 2, with the
        /// challenge just given, and names the start request the charge was
        /// started by. A charge that is over already is not stopped again:
        /// "NotCharging", which the phone takes as done.
        /// </summary>
        /// <remarks>
        /// The challenge is taken by any attempt, whatever comes of it. The
        /// charge ends as one the driver ended at the station: Local.
        /// </remarks>
        /// <param name="Challenge">The challenge this station gave on the connection the stop came over.</param>
        /// <param name="Ticket">The ticket, the COSE_Sign as it came.</param>
        /// <param name="StopRequest">The stop request of version 2, the COSE_Sign as it came.</param>
        public TicketStop TryStopOnTicket(Byte[]?  Challenge,
                                          Byte[]   Ticket,
                                          Byte[]   StopRequest)
        {

            TicketStop decided;

            lock (ticketStartLock)
                decided = StopOnTicket(Challenge, Ticket, StopRequest);

            if (decided.Stopped)
                Log.Notice($"The charge on the charging ticket {decided.IdToken} at EVSE {decided.EVSE} was stopped by its phone" +
                           $"{(decided.TransactionId is not null ? $" (transaction {decided.TransactionId})" : "")}.",
                           "tickets", "transactions");

            else
                Log.Warning($"A stop of a charge on a charging ticket{(decided.IdToken is String id ? $" ({id})" : "")} was refused ({decided.Reason}): {decided.Why}",
                            "tickets", "transactions");

            return decided;

        }

        #endregion

        #region (private) StopOnTicket(Challenge, Ticket, StopRequest)

        /// <summary>
        /// What <see cref="TryStopOnTicket"/> does, with the challenges locked.
        /// </summary>
        private TicketStop StopOnTicket(Byte[]?  Challenge,
                                        Byte[]   Ticket,
                                        Byte[]   StopRequest)
        {

            var now = TimeProvider.GetUtcNow();

            #region The challenge is taken, by any attempt

            TicketChallenge? given = null;

            if (Challenge is { Length: TicketRequest.ChallengeLength } &&
                ticketChallenges.Remove(Convert.ToHexString(Challenge), out var held))
                given = held;

            #endregion

            #region A stop request of version 2, with the challenge just given

            if (!TicketRequest.TryParse(StopRequest, TicketRequest.StopType, TicketRequest.OfflineVersion, out var request, out var notAStop))
                return TicketStop.Refuse(TicketStopRefusal.BadStartRequest, notAStop);

            if (given is null)
                return TicketStop.Refuse(TicketStopRefusal.BadChallenge, "This station holds no such challenge: it never gave it, or it was taken by an attempt before.");

            if (given.IsOver(now))
                return TicketStop.Refuse(TicketStopRefusal.BadChallenge, $"The challenge was good until {given.NotAfter:HH:mm:ss} UTC, and it is {now:HH:mm:ss} UTC.");

            if (request.Challenge is null || !CryptographicOperations.FixedTimeEquals(request.Challenge, given.Value))
                return TicketStop.Refuse(TicketStopRefusal.BadChallenge, "The stop request does not carry the challenge the station just gave.");

            #endregion

            #region The ticket, and the stop request for it

            if (!COSESign.TryParse(Ticket, out var message, out _) || message.Payload is null ||
                !ChargingTicket.TryDecode(message.Payload, out var ticket, out _))
                return TicketStop.Refuse(TicketStopRefusal.BadSignature, "The ticket cannot be read.");

            var idToken = OfflineTicketCheck.IdTokenOf(ticket.Id);

            if (!request.Ticket.AsSpan().SequenceEqual(SHA256.HashData(Ticket)))
                return TicketStop.Refuse(TicketStopRefusal.BadStartRequest, "The stop request names another ticket than the one it came with.", idToken);

            #endregion

            #region The charge this station started on the ticket, and by which start request

            var started = Transactions.All.LastOrDefault(transaction => transaction.Ticket is TransactionTicket kept &&
                                                                        SameBytes(kept.Ticket, Ticket));

            if (started?.Ticket is not TransactionTicket evidence)
                return Tickets.WasStartedOn(ticket.Id)
                           ? TicketStop.Refuse(TicketStopRefusal.NotCharging,     $"The charge on the ticket {idToken} is over, and no longer kept.", idToken)
                           : TicketStop.Refuse(TicketStopRefusal.BadStartRequest, $"This station started no charge on the ticket {idToken}.",           idToken);

            if (request.Start is null || !request.Start.AsSpan().SequenceEqual(SHA256.HashData(Convert.FromBase64String(evidence.StartRequest))))
                return TicketStop.Refuse(TicketStopRefusal.BadStartRequest, $"The stop request names another start than the one the charge on the ticket {idToken} was started by.", idToken, started.Id);

            if (!request.IsSignedBy(ticket.Key))
                return TicketStop.Refuse(TicketStopRefusal.BadSignature, "The stop request is not signed by the ticket's key, and by nobody else.", idToken, started.Id);

            #endregion

            #region Over already, or stopped now

            if (!started.IsRunning ||
                !sessions.TryGetValue(started.EVSE, out var session) ||
                session.TokenUID != idToken ||
                !sessions.TryRemove(new KeyValuePair<Byte, ChargingSession>(started.EVSE, session)))
                return TicketStop.Refuse(TicketStopRefusal.NotCharging,
                                         started.StoppedAt is DateTimeOffset stoppedAt
                                             ? $"The charge on the ticket {idToken} ended at {stoppedAt:HH:mm:ss} UTC ({started.StopReason})."
                                             : $"The charge on the ticket {idToken} is over.",
                                         idToken, started.Id);

            if (ticketWatches.TryGetValue(started.EVSE, out var watch) && ReferenceEquals(watch.Session, session))
                StopWatching(started.EVSE, watch);

            SetCharging(started.EVSE, false);
            SessionEnded(started.EVSE, TransactionStop.Local);

            #endregion

            return TicketStop.Stop(idToken, started.EVSE, started.Id);

        }

        #endregion

        #region (private static) SameBytes(Base64, Bytes)

        private static Boolean SameBytes(String  Base64,
                                         Byte[]  Bytes)
        {
            try
            {
                return Convert.FromBase64String(Base64).AsSpan().SequenceEqual(Bytes);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        #endregion

    }

}
