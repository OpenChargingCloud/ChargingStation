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

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.ChargingTickets;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.ChargingStation.Tickets
{

    /// <summary>
    /// A challenge this station gave a phone before it hands over a charging
    /// ticket (white paper "Charging Tickets", section 10.5): 16 random bytes
    /// a start request of version 2 has to carry, good for one attempt and
    /// for a short time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One challenge is good for every EVSE of the station - the paper's
    /// challenge lists them all, and the start request names the one it is
    /// for -, once, and for <see cref="ChargingStation.TicketChallengeLifetime"/>
    /// at the most. Any attempt takes it, started or not.
    /// </para>
    /// <para>
    /// The phone gets it signed with the station key, over what section 10.5
    /// says - the station, its EVSEs, its clock, the app's nonce and these
    /// bytes (<see cref="ChargingStation.TryIssueStationChallenge"/>).
    /// </para>
    /// </remarks>
    /// <param name="Value">The 16 random bytes.</param>
    /// <param name="Nonce">The 16 bytes the app sent first, where it sent them: the challenge answers them.</param>
    /// <param name="EVSEs">The ids of the EVSEs a ticket may be started at, as the roaming networks name them.</param>
    /// <param name="IssuedAt">When it was given, by the station's clock.</param>
    /// <param name="NotAfter">Until when it is good.</param>
    public sealed record TicketChallenge(Byte[]                 Value,
                                         Byte[]?                Nonce,
                                         IReadOnlyList<String>  EVSEs,
                                         DateTimeOffset         IssuedAt,
                                         DateTimeOffset         NotAfter)
    {

        /// <summary>
        /// Whether it is over at the given time.
        /// </summary>
        public Boolean IsOver(DateTimeOffset Now)
            => Now >= NotAfter;

        /// <summary>
        /// Says when it was given and until when it is good - not its bytes.
        /// </summary>
        public override String ToString()
            => $"a challenge given at {IssuedAt:HH:mm:ss}, good until {NotAfter:HH:mm:ss}";

    }


    /// <summary>
    /// What this station did with a charging ticket a phone handed over:
    /// started a charge on it, at which EVSE, as which transaction and held
    /// to which limits - or refused it, and why.
    /// </summary>
    /// <remarks>
    /// <see cref="ToAnswer"/> is what the phone is told over NFC or BLE
    /// (section 10.7) - unsigned, as the paper has it. <see cref="Why"/> is
    /// for the log and the operator, never for the phone.
    /// </remarks>
    public sealed class TicketStart
    {

        #region Properties

        /// <summary>Whether a charge was started.</summary>
        [MemberNotNullWhen(true,  nameof(Decision), nameof(EVSE), nameof(Limits))]
        [MemberNotNullWhen(false, nameof(Reason),   nameof(Why))]
        public Boolean                  Started         { get; }

        /// <summary>Why not, as the answer to the app names it.</summary>
        public TicketRefusal?           Reason          { get; }

        /// <summary>Why not, in words: for the log, not for the app.</summary>
        public String?                  Why             { get; }

        /// <summary>What the check of section 10.8 decided, where it was asked.</summary>
        public OfflineTicketDecision?   Decision        { get; }

        /// <summary>The station's EVSE the charge was started at, as this station numbers it.</summary>
        public Byte?                    EVSE            { get; }

        /// <summary>The transaction the charge is, where it could be kept.</summary>
        public String?                  TransactionId   { get; }

        /// <summary>The limits the charge is held to: the ticket's, narrowed to the operator's.</summary>
        public StationTicketLimits?            Limits          { get; }

        #endregion

        #region Constructor(s)

        private TicketStart(Boolean                 Started,
                            TicketRefusal?          Reason,
                            String?                 Why,
                            OfflineTicketDecision?  Decision,
                            Byte?                   EVSE,
                            String?                 TransactionId,
                            StationTicketLimits?           Limits)
        {
            this.Started        = Started;
            this.Reason         = Reason;
            this.Why            = Why;
            this.Decision       = Decision;
            this.EVSE           = EVSE;
            this.TransactionId  = TransactionId;
            this.Limits         = Limits;
        }

        /// <summary>
        /// A charge started on a ticket.
        /// </summary>
        public static TicketStart Start(OfflineTicketDecision  Decision,
                                        Byte                   EVSE,
                                        String?                TransactionId,
                                        StationTicketLimits           Limits)

            => new (true, null, null, Decision, EVSE, TransactionId, Limits);

        /// <summary>
        /// A ticket refused.
        /// </summary>
        public static TicketStart Refuse(TicketRefusal           Reason,
                                         String                  Why,
                                         OfflineTicketDecision?  Decision   = null)

            => new (false, Reason, Why, Decision, null, null, null);

        #endregion

        #region ToAnswer()

        /// <summary>
        /// The station's answer to the app (section 10.7), unsigned, as CBOR:
        /// {"started": true}, or {"started": false, "reason": "..."}.
        /// </summary>
        public Byte[] ToAnswer()

            => (Started
                    ? CBORValue.FromMap([ new ("started", true) ])
                    : CBORValue.FromMap([ new ("started", false),
                                          new ("reason",  Reason.ToString()) ])
               ).ToByteArray();

        #endregion

        public override String ToString()
            => Started
                   ? $"started at EVSE {EVSE}, held to {Limits}"
                   : $"refused: {Reason} - {Why}";

    }

}
