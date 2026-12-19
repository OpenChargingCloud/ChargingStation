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
using System.Globalization;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.ChargingTickets;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Tickets;
using org.GraphDefined.Vanaheimr.COSE;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// What this station holds to start a charge on a charging ticket by
    /// itself, when it does not reach its CSMS or the phone does not reach the
    /// EMSP (white paper "Charging Tickets", section 10): who it is, its
    /// EVSEs, the ticket issuers and the status list of every EMSP its CSMS
    /// gave them of, the tickets it started on, and what its operator takes of
    /// each EMSP's tickets.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Who it is, is its operator's party id and country - the "operator"
    /// section - and the id of each of its EVSEs in the roaming networks -
    /// "evses", "evseId". A station without a party id or without an EVSE
    /// that has an id starts no ticket by itself, and runs as it did
    /// otherwise.
    /// </para>
    /// <para>
    /// The issuers and the status lists come from the CSMS over OCPP 2.1,
    /// SetTicketIssuers and SetTicketStatus (section 10.11), each at
    /// "tickets:edit" - which WWCP_OCPP holds a connection to before this
    /// station is asked. What they are is kept on its disk - see
    /// <see cref="TicketStore"/> -, and what the operator takes of an EMSP at
    /// the most is the "tickets" section of the configuration - see
    /// <see cref="Configuration.TicketsConfiguration"/>.
    /// </para>
    /// </remarks>
    public partial class ChargingStation : IOfflineTicketHolder
    {

        #region Data

        /// <summary>The reason code of a SetTicketIssuers refused for an issuer that is not believed.</summary>
        public const String  InvalidIssuerReason  = "InvalidIssuer";

        /// <summary>The reason code of a SetTicketIssuers or SetTicketStatus that could not be written down.</summary>
        public const String  NotSavedReason       = "NotSaved";

        /// <summary>The reason code of a SetTicketStatus refused for a list signed by no issuer this station holds of that EMSP.</summary>
        public const String  UnknownIssuerReason  = "UnknownIssuer";

        /// <summary>The reason code of a SetTicketStatus refused for a list not signed later than the one held.</summary>
        public const String  NotLaterReason       = "NotLater";

        /// <summary>The reason code of a SetTicketStatus refused for anything else.</summary>
        public const String  InvalidValueReason   = "InvalidValue";

        private readonly Lock ticketsLock = new();

        #endregion

        #region Properties

        /// <summary>
        /// The ticket issuers and the status lists this station holds, its
        /// clock floor and the tickets it started on - on its disk.
        /// </summary>
        public TicketStore            Tickets                { get; }

        /// <summary>
        /// What the operator of this station takes of an EMSP's tickets at the
        /// most: the "tickets" section.
        /// </summary>
        public TicketsConfiguration   TicketsConfiguration   { get; private set; }

        /// <summary>
        /// The station's CPO, as its party - the operator's "partyId" -, or ""
        /// where it has none: then it starts no ticket by itself.
        /// </summary>
        public String                 CPO
            => Operator.PartyId ?? "";

        /// <summary>
        /// The country the station stands in - the operator's "country" -, or
        /// null where it is not told.
        /// </summary>
        public String?                Country
            => Operator.Country;

        /// <summary>
        /// The EVSEs a ticket may name: those with an id in the roaming
        /// networks, each with the OCPI power types of its connectors.
        /// </summary>
        public IReadOnlyList<OfflineTicketEVSE> TicketEVSEs

            => [.. EVSEs.Where (evse => evse.EVSEId is not null).
                         Select(evse => new OfflineTicketEVSE(evse.EVSEId!, evse.PowerTypes))];

        IEnumerable<OfflineTicketEVSE> IOfflineTicketHolder.EVSEs
            => TicketEVSEs;

        /// <summary>
        /// Why this station starts no ticket by itself - who it is is not said
        /// well enough -, or null where it does.
        /// </summary>
        public String?                WhyNoTickets

            => Operator.PartyId is null
                   ? $"The operator has no party id: '{OperatorConfiguration.SectionName}.partyId', such as \"DE*GEF\"."
                   : !EVSEs.Any(evse => evse.EVSEId is not null)
                         ? "No EVSE has an id in the roaming networks: 'evseId', such as \"DE*GEF*E2*1\"."
                         : null;

        /// <summary>
        /// The latest "iat" of any status list this station ever took, or null:
        /// it never takes now as earlier than that.
        /// </summary>
        public DateTimeOffset?        TicketClockFloor
            => Tickets.ClockFloor;

        /// <summary>
        /// What time it is to a ticket: the station's clock, and never earlier
        /// than its floor - a clock that went back makes no list young again.
        /// </summary>
        public DateTimeOffset         TicketTime
        {
            get
            {

                var now = TimeProvider.GetUtcNow();

                return Tickets.ClockFloor is DateTimeOffset floor && floor > now
                           ? floor
                           : now;

            }
        }

        #endregion


        #region IssuersOf(EMSP) / StatusListOf(EMSP) / WasStartedOn(TicketId) / LimitsOf(EMSP)

        /// <summary>
        /// The ticket issuers this station holds of the given EMSP.
        /// </summary>
        public IEnumerable<TicketIssuerCertificate> IssuersOf(String EMSP)
            => Tickets.IssuersOf(EMSP).Select(issuer => issuer.Certificate);

        /// <summary>
        /// The status list of the given EMSP this station holds, or null.
        /// </summary>
        public TicketStatusList? StatusListOf(String EMSP)
            => Tickets.StatusListOf(EMSP);

        /// <summary>
        /// Whether this station started on the ticket of the given id before,
        /// and the ticket is not over.
        /// </summary>
        public Boolean WasStartedOn(Byte[] TicketId)
            => Tickets.WasStartedOn(TicketId);

        /// <summary>
        /// What the operator takes of the given EMSP's tickets at the most, or
        /// null for whatever a ticket says.
        /// </summary>
        public StationTicketLimits? LimitsOf(String EMSP)
            => TicketsConfiguration.LimitsOf(EMSP);

        #endregion


        #region (private) AttachTickets(ChargePoint, ChargingStation)

        /// <summary>
        /// Answer what the CSMS gives of the EMSPs' tickets, over OCPP 2.1 and
        /// over OCPP 1.6, where SetTicketIssuers and SetTicketStatus are messages
        /// of their own as well (Achim, 2026-12-11): their ticket issuers and
        /// their status lists.
        /// </summary>
        private void AttachTickets(OCPPv1_6.TestChargePointNode         ChargePoint,
                                   OCPPv2_1.CS.TestChargingStationNode  ChargingStation)
        {

            ChargePoint.OCPP.IN.OnSetTicketIssuers += (timestamp, sender, connection, request, cancellationToken) => {

                var taken = TrySetTicketIssuers(request.EMSP,
                                                [.. request.Issuers.Select(issuer => (issuer.Algorithm, issuer.KeyId, issuer.PEM))],
                                                out var reasonCode,
                                                out var error);

                return Task.FromResult(
                           new OCPPv1_6.CP.SetTicketIssuersResponse(
                               request,
                               taken
                                   ? OCPPv1_6.GenericStatus.Accepted
                                   : OCPPv1_6.GenericStatus.Rejected,
                               taken
                                   ? null
                                   : new OCPPv1_6.NetworkTimeStatusInfo(reasonCode!, error)
                           )
                       );

            };

            ChargePoint.OCPP.IN.OnSetTicketStatus += (timestamp, sender, connection, request, cancellationToken) => {

                var taken = TryTakeTicketStatus(request.EMSP,
                                                request.Status,
                                                out var reasonCode,
                                                out var error);

                return Task.FromResult(
                           new OCPPv1_6.CP.SetTicketStatusResponse(
                               request,
                               taken
                                   ? OCPPv1_6.GenericStatus.Accepted
                                   : OCPPv1_6.GenericStatus.Rejected,
                               taken
                                   ? null
                                   : new OCPPv1_6.NetworkTimeStatusInfo(reasonCode!, error)
                           )
                       );

            };

            ChargingStation.OCPP.IN.OnSetTicketIssuers += (timestamp, sender, connection, request, cancellationToken) => {

                var taken = TrySetTicketIssuers(request.EMSP,
                                                [.. request.Issuers.Select(issuer => (issuer.Algorithm, issuer.KeyId, issuer.PEM))],
                                                out var reasonCode,
                                                out var error);

                return Task.FromResult(
                           new OCPPv2_1.CS.SetTicketIssuersResponse(
                               request,
                               taken
                                   ? OCPPv2_1.GenericStatus.Accepted
                                   : OCPPv2_1.GenericStatus.Rejected,
                               taken
                                   ? null
                                   : new OCPPv2_1.StatusInfo(reasonCode!, error)
                           )
                       );

            };

            ChargingStation.OCPP.IN.OnSetTicketStatus += (timestamp, sender, connection, request, cancellationToken) => {

                var taken = TryTakeTicketStatus(request.EMSP,
                                                request.Status,
                                                out var reasonCode,
                                                out var error);

                return Task.FromResult(
                           new OCPPv2_1.CS.SetTicketStatusResponse(
                               request,
                               taken
                                   ? OCPPv2_1.GenericStatus.Accepted
                                   : OCPPv2_1.GenericStatus.Rejected,
                               taken
                                   ? null
                                   : new OCPPv2_1.StatusInfo(reasonCode!, error)
                           )
                       );

            };

        }

        #endregion

        #region TrySetTicketIssuers(EMSP, Issuers, out ReasonCode, out Error)

        /// <summary>
        /// Hold the given ticket issuers of an EMSP in place of the ones held
        /// before, as SetTicketIssuers gives them: all or nothing. Every one is
        /// read, and believed no further than its kid, its algorithm and its
        /// certificate agree; one that is not refuses them all, and nothing
        /// changes. None takes them all away: the station then believes no
        /// ticket of that EMSP.
        /// </summary>
        /// <param name="EMSP">The EMSP, as its party: "DE*GDF".</param>
        /// <param name="Issuers">Its issuers: the name of the algorithm, the kid as hex and the certificate as PEM of each.</param>
        /// <param name="ReasonCode">Why not, as OCPP's StatusInfo says it: "InvalidIssuer" or "NotSaved".</param>
        /// <param name="Error">Why not, in words.</param>
        public Boolean TrySetTicketIssuers(String                                                    EMSP,
                                           IReadOnlyList<(String Algorithm, String KeyId, String PEM)> Issuers,
                                           [NotNullWhen(false)] out String?                           ReasonCode,
                                           [NotNullWhen(false)] out String?                           Error)
        {

            ReasonCode  = null;
            Error       = null;

            var emsp    = EMSP.Trim();
            var held    = new List<HeldTicketIssuer>();

            foreach (var (algorithm, keyId, pem) in Issuers)
            {

                if (!HeldTicketIssuer.TryParse(algorithm, keyId, pem, out var issuer, out var notBelieved))
                {

                    ReasonCode  = InvalidIssuerReason;
                    Error       = notBelieved;

                    Log.Warning($"The CSMS gave ticket issuers of {emsp}, one of which is not believed - none of them is taken: {notBelieved}", "tickets", "ocpp");

                    return false;

                }

                if (held.Any(other => other.Certificate.KeyId.AsSpan().SequenceEqual(issuer.Certificate.KeyId)))
                {

                    ReasonCode  = InvalidIssuerReason;
                    Error       = $"The ticket issuer {issuer.Certificate.Fingerprint} is given twice.";

                    return false;

                }

                held.Add(issuer);

            }

            lock (ticketsLock)
            {

                if (!Tickets.TryReplaceIssuers(emsp, held, out var notSaved))
                {

                    ReasonCode  = NotSavedReason;
                    Error       = notSaved;

                    Log.Error($"The ticket issuers of {emsp} could not be kept: {notSaved}", "tickets", "ocpp");

                    return false;

                }

            }

            Log.Notice(held.Count == 0
                           ? $"This station holds no ticket issuer of {emsp} any more: it believes no ticket of {emsp}."
                           : $"The ticket issuers of {emsp} this station holds: {String.Join("; ", held.Select(issuer => issuer.Certificate))}.",
                       "tickets", "ocpp");

            return true;

        }

        #endregion

        #region TryTakeTicketStatus(EMSP, Status, out ReasonCode, out Error)

        /// <summary>
        /// Take the status list of an EMSP, as SetTicketStatus gives it, where
        /// it is signed by a ticket issuer of that EMSP this station holds, is
        /// that EMSP's, and is signed later than the one it holds - and raise
        /// the clock floor to its "iat".
        /// </summary>
        /// <param name="EMSP">The EMSP, as its party: "DE*GDF".</param>
        /// <param name="Status">The list, the bytes the EMSP signed.</param>
        /// <param name="ReasonCode">Why not, as OCPP's StatusInfo says it: "UnknownIssuer", "NotLater", "InvalidValue" or "NotSaved".</param>
        /// <param name="Error">Why not, in words.</param>
        public Boolean TryTakeTicketStatus(String                            EMSP,
                                           Byte[]                            Status,
                                           [NotNullWhen(false)] out String?  ReasonCode,
                                           [NotNullWhen(false)] out String?  Error)
        {

            var emsp = EMSP.Trim();

            lock (ticketsLock)
            {

                var now      = TicketTime;
                var issuers  = IssuersOf(emsp).ToArray();
                var held     = StatusListOf(emsp);

                if (!OfflineTicketCheck.TryAcceptStatusList(Status, emsp, issuers, held, now, out var list, out Error))
                {

                    ReasonCode = WhyNotTaken(Status, emsp, issuers, held, now);

                    Log.Warning($"The CSMS gave a status list of {emsp} that is not taken ({ReasonCode}): {Error}", "tickets", "ocpp");

                    return false;

                }

                if (!Tickets.TryKeepStatusList(emsp, Status, list, out Error))
                {

                    ReasonCode = NotSavedReason;

                    Log.Error($"The status list of {emsp} could not be kept: {Error}", "tickets", "ocpp");

                    return false;

                }

                ReasonCode = null;

                Log.Notice($"The status list of {emsp} this station holds was signed at {list.IssuedAt:yyyy-MM-dd HH:mm:ss} UTC " +
                           $"and is believed until {list.NotAfter:yyyy-MM-dd HH:mm:ss} UTC; {list.Revoked.Count} ticket(s) taken back.",
                           "tickets", "ocpp");

                return true;

            }

        }

        #endregion

        #region (private static) WhyNotTaken(Status, EMSP, Issuers, Held, Now)

        /// <summary>
        /// Why OfflineTicketCheck did not take a status list, as the reason
        /// code SetTicketStatus answers with: "UnknownIssuer" where the
        /// station holds no issuer of that EMSP that is not over, or the list
        /// - a list of the right shape - is signed by none of them; "NotLater"
        /// where it is not signed later than the one held; "InvalidValue"
        /// otherwise.
        /// </summary>
        private static String WhyNotTaken(Byte[]                     Status,
                                          String                     EMSP,
                                          TicketIssuerCertificate[]  Issuers,
                                          TicketStatusList?          Held,
                                          DateTimeOffset             Now)
        {

            var believed = Issuers.Where(issuer => issuer.IsValid(Now)).ToArray();

            if (believed.Length == 0)
                return UnknownIssuerReason;

            if (TicketStatusList.TryVerify(Status, TicketIssuerCertificate.AsVerifiers(believed), out var list, out _))
                return list.EMSP == EMSP && Held is not null && list.IssuedAt <= Held.IssuedAt
                           ? NotLaterReason
                           : InvalidValueReason;

            // Not verified: a list as it has to be, then it was the signature.
            return COSESign.TryParse(Status, out var message, out _) &&
                   message.Payload is not null &&
                   message.ProtectedHeader.ContentType?.TryGetText(out var contentType) == true &&
                   contentType == TicketStatusList.ContentType &&
                   TicketStatusList.TryDecode(message.Payload, out _, out _)
                       ? UnknownIssuerReason
                       : InvalidValueReason;

        }

        #endregion


        #region TicketsJSON()

        /// <summary>
        /// What this station holds of the EMSPs' tickets, and whether it starts
        /// a charge on one by itself: GET /api/v1/tickets.
        /// </summary>
        public JObject TicketsJSON()
        {

            var now   = TicketTime;
            var why   = WhyNoTickets;

            return new JObject(

                       new JProperty("now",         Moment(now)),
                       new JProperty("clockFloor",  Tickets.ClockFloor is DateTimeOffset floor ? Moment(floor) : null),
                       new JProperty("startedOn",   Tickets.StartedOn(now)),

                       new JProperty("identity",    new JObject(
                           new JProperty("partyId",   Operator.PartyId),
                           new JProperty("country",   Operator.Country),
                           new JProperty("evses",     new JArray(EVSEs.Select(evse => new JObject(
                                                          new JProperty("id",          evse.Id),
                                                          new JProperty("evseId",      evse.EVSEId),
                                                          new JProperty("powerTypes",  new JArray(evse.PowerTypes))
                                                      )))),
                           new JProperty("complete",  why is null),
                           new JProperty("why",       why)
                       )),

                       new JProperty("limits",      TicketsConfiguration.ToJSON()["limits"] ?? new JObject()),

                       new JProperty("emsps",       new JArray(Tickets.EMSPs.Select(emsp => {

                           var list = Tickets.StatusListOf(emsp);

                           return new JObject(
                                      new JProperty("emsp",        emsp),
                                      new JProperty("issuers",     new JArray(Tickets.IssuersOf(emsp).Select(issuer => new JObject(
                                                                       new JProperty("algorithm",  issuer.Certificate.Algorithm.Name),
                                                                       new JProperty("kid",        issuer.Certificate.Fingerprint),
                                                                       new JProperty("notAfter",   Moment(issuer.Certificate.NotAfter)),
                                                                       new JProperty("valid",      issuer.Certificate.IsValid(now))
                                                                   )))),
                                      new JProperty("statusList",  list is null
                                                                       ? null
                                                                       : new JObject(
                                                                             new JProperty("iat",      Moment(list.IssuedAt)),
                                                                             new JProperty("exp",      Moment(list.NotAfter)),
                                                                             new JProperty("revoked",  list.Revoked.Count),
                                                                             new JProperty("over",     now >= list.NotAfter)
                                                                         ))
                                  );

                       }))),

                       new JProperty("stationKey",  StationKeyJSON()),

                       new JProperty("file",        Tickets.Path)

                   );

        }

        #endregion

        #region TicketsConfigurationJSON()

        /// <summary>
        /// What the operator takes of an EMSP's tickets at the most, and how
        /// much may be said: GET /api/v1/configuration/tickets.
        /// </summary>
        public JObject TicketsConfigurationJSON()

            => new (
                   new JProperty("limits",      TicketsConfiguration.ToJSON()["limits"] ?? new JObject()),
                   new JProperty("maxKW",       TicketsConfiguration.MaxKW),
                   new JProperty("maxMinutes",  TicketsConfiguration.MaxMinutes),
                   new JProperty("maxKWh",      TicketsConfiguration.MaxKWh),
                   new JProperty("file",        ConfigFile.Path)
               );

        #endregion

        #region TryUpdateTickets(JSON, out Error, out NotSaved)

        /// <summary>
        /// Change what the operator takes of an EMSP's tickets at the most:
        /// "limits", all of them at once, as the "tickets" section says them -
        /// null for none. Written to the configuration file first.
        /// </summary>
        /// <param name="JSON">What changes, in the shape of the "tickets" section.</param>
        /// <param name="Error">Why nothing was changed.</param>
        /// <param name="NotSaved">True where the configuration file could not be read or written: nothing about the change was wrong, and nothing was changed.</param>
        public Boolean TryUpdateTickets(JObject                           JSON,
                                        [NotNullWhen(false)] out String?  Error,
                                        out Boolean                       NotSaved)
        {

            NotSaved = false;

            if (!JSON.ContainsKey("limits"))
            {
                Error = null;
                return true;
            }

            if (!TicketsConfiguration.TryParseLimits(JSON["limits"], "limits", out var limits, out Error))
                return false;

            var changed = new TicketsConfiguration(limits ?? new Dictionary<String, StationTicketLimits>());

            lock (ticketsLock)
            {

                if (!ConfigFile.TryReplaceSection(TicketsConfiguration.SectionName, changed.ToJSON(), out Error))
                {
                    NotSaved = true;
                    return false;
                }

                TicketsConfiguration = changed;

            }

            Log.Notice($"Of the EMSPs' charging tickets this station takes at the most: {changed}.", "tickets", "config");

            return true;

        }

        #endregion

        #region (private static) Moment(Time)

        private static String Moment(DateTimeOffset Time)
            => Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        #endregion

    }

}
