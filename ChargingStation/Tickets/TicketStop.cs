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

#endregion

namespace cloud.charging.open.ChargingStation.Tickets
{

    /// <summary>
    /// Why this station stopped no charge on a ticket when a phone asked it
    /// to (white paper "Charging Tickets", section 10.7) - the reasons of a
    /// stop, of those the paper lists.
    /// </summary>
    public enum TicketStopRefusal
    {

        /// <summary>
        /// This station started no charge on the ticket, or the stop request
        /// is none of version 2 for it, or its "start" is not that of the start.
        /// </summary>
        BadStartRequest,

        /// <summary>The ticket cannot be read, or the stop request is not signed by the ticket's key.</summary>
        BadSignature,

        /// <summary>The stop request does not carry the challenge the station just gave.</summary>
        BadChallenge,

        /// <summary>The charge it ends is over already: unplugged, or at its limit. Done, not an error, to the phone.</summary>
        NotCharging,

        /// <summary>Anything else.</summary>
        Unknown

    }


    /// <summary>
    /// What this station did when a phone asked it to stop a charge on a
    /// charging ticket (section 10.6): stopped it, at which EVSE - or not, and
    /// why.
    /// </summary>
    /// <remarks>
    /// <see cref="ToAnswer"/> is what the phone is told over NFC or BLE,
    /// unsigned; <see cref="Why"/> is for the log, never for the phone.
    /// </remarks>
    public sealed class TicketStop
    {

        #region Properties

        /// <summary>Whether the charge was stopped by this request.</summary>
        [MemberNotNullWhen(true,  nameof(EVSE))]
        [MemberNotNullWhen(false, nameof(Reason), nameof(Why))]
        public Boolean             Stopped         { get; }

        /// <summary>Why not, as the answer to the app names it.</summary>
        public TicketStopRefusal?  Reason          { get; }

        /// <summary>Why not, in words: for the log, not for the app.</summary>
        public String?             Why             { get; }

        /// <summary>The ticket's idToken, where the ticket could be read.</summary>
        public String?             IdToken         { get; }

        /// <summary>The station's EVSE the charge was stopped at.</summary>
        public Byte?               EVSE            { get; }

        /// <summary>The transaction the charge was, where it is known.</summary>
        public String?             TransactionId   { get; }

        #endregion

        #region Constructor(s)

        private TicketStop(Boolean             Stopped,
                           TicketStopRefusal?  Reason,
                           String?             Why,
                           String?             IdToken,
                           Byte?               EVSE,
                           String?             TransactionId)
        {
            this.Stopped        = Stopped;
            this.Reason         = Reason;
            this.Why            = Why;
            this.IdToken        = IdToken;
            this.EVSE           = EVSE;
            this.TransactionId  = TransactionId;
        }

        /// <summary>
        /// A charge stopped.
        /// </summary>
        public static TicketStop Stop(String   IdToken,
                                      Byte     EVSE,
                                      String?  TransactionId)

            => new (true, null, null, IdToken, EVSE, TransactionId);

        /// <summary>
        /// A stop refused.
        /// </summary>
        public static TicketStop Refuse(TicketStopRefusal  Reason,
                                        String             Why,
                                        String?            IdToken        = null,
                                        String?            TransactionId  = null)

            => new (false, Reason, Why, IdToken, null, TransactionId);

        #endregion


        #region ToAnswer()

        /// <summary>
        /// The station's answer to the app (section 10.7), unsigned, as CBOR:
        /// {"stopped": true}, or {"stopped": false, "reason": "..."}.
        /// </summary>
        public Byte[] ToAnswer()

            => TicketTransport.Answer("stop", Stopped, Reason?.ToString());

        #endregion


        public override String ToString()

            => Stopped
                   ? $"stopped at EVSE {EVSE}"
                   : $"refused: {Reason} - {Why}";

    }

}
