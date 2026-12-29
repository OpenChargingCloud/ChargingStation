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

using System.Collections.Concurrent;
using System.Security.Cryptography;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.ChargingTickets;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.ChargingStation.Tickets;
using cloud.charging.open.ChargingStation.Transactions;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// Starting a charge on a charging ticket a phone hands over at the
    /// station (white paper "Charging Tickets", sections 10.5 to 10.8): the
    /// challenge the phone is given first, the decision on the ticket, the
    /// session it starts, and the limits it is held to while it runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The station decides by itself, always - whether it reaches its CSMS or
    /// not. Its transaction tells the CSMS whether it did, as the "offline"
    /// of its start, and carries the ticket, the start request and the
    /// challenge as the evidence in every case.
    /// </para>
    /// <para>
    /// One ticket, one charge: the ticket is written down as started on -
    /// on the disk, see <see cref="TicketStore.TryMarkStarted"/> - before
    /// its session starts, and a ticket that cannot be written down starts
    /// nothing.
    /// </para>
    /// <para>
    /// How the phone reaches the station - NFC or BLE - is not here, but in
    /// <see cref="Tickets.NFCTicketReader"/> and
    /// <see cref="Tickets.BLETicketService"/>: a
    /// <see cref="Tickets.TicketConversation"/> of each NFC field or BLE
    /// connection asks for a signed challenge, hands the ticket and the start
    /// request to <see cref="TryStartOnTicket"/> - or the stop request to
    /// <see cref="TryStopOnTicket"/> -, and the answer goes back.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// How long a challenge is good for: a minute, the most section 10.5
        /// allows.
        /// </summary>
        public static readonly TimeSpan  TicketChallengeLifetime    = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How many challenges this station holds at once - one for each NFC
        /// field or BLE connection; the oldest is let go of for a new one.
        /// </summary>
        public const           Int32     MaxTicketChallenges        = 16;

        /// <summary>
        /// How often the limits of a charge on a ticket are looked at.
        /// </summary>
        public static readonly TimeSpan  TicketLimitsCheckInterval  = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The type of the additional info of a ticket's idToken that names
        /// its EMSP (section 10.11): {"additionalIdToken": "DE*GDF", "type": "EMSP"}.
        /// </summary>
        public const           String    TicketEMSPInfoType         = "EMSP";

        private readonly Lock                                     ticketStartLock   = new();
        private readonly Dictionary<String, TicketChallenge>     ticketChallenges  = [];
        private readonly ConcurrentDictionary<Byte, TicketWatch>  ticketWatches     = [];

        #endregion


        #region IssueTicketChallenge(Nonce = null)

        /// <summary>
        /// Give a phone a challenge before it hands over a ticket (section
        /// 10.5): 16 random bytes, good for one attempt at any EVSE of this
        /// station, for a minute at the most.
        /// </summary>
        /// <param name="Nonce">The 16 bytes the app sent first, where it sent them.</param>
        public TicketChallenge IssueTicketChallenge(Byte[]? Nonce = null)
        {

            var now        = TimeProvider.GetUtcNow();

            var challenge  = new TicketChallenge(
                                 RandomNumberGenerator.GetBytes(TicketRequest.ChallengeLength),
                                 Nonce,
                                 [.. TicketEVSEs.Select(evse => evse.Id)],
                                 now,
                                 now + TicketChallengeLifetime
                             );

            lock (ticketStartLock)
            {

                foreach (var over in ticketChallenges.Where(held => held.Value.IsOver(now)).Select(held => held.Key).ToArray())
                    ticketChallenges.Remove(over);

                while (ticketChallenges.Count >= MaxTicketChallenges)
                    ticketChallenges.Remove(ticketChallenges.MinBy(held => held.Value.IssuedAt).Key);

                ticketChallenges[Convert.ToHexString(challenge.Value)] = challenge;

            }

            return challenge;

        }

        #endregion

        #region TryStartOnTicket(Challenge, Ticket, StartRequest)

        /// <summary>
        /// Start a charge on a charging ticket, where this station believes it
        /// (section 10.8), at the EVSE its start request names - free, in
        /// service, and not held for anybody else.
        /// </summary>
        /// <remarks>
        /// The challenge is taken by any attempt, whatever comes of it. The
        /// charge started is held to the ticket's limits, narrowed to what the
        /// operator takes of its EMSP: its power never more than their kW, and
        /// ended once it took their kWh or ran their minutes.
        /// </remarks>
        /// <param name="Challenge">The challenge this station gave on the connection the ticket came over.</param>
        /// <param name="Ticket">The ticket, the COSE_Sign as it came.</param>
        /// <param name="StartRequest">The start request of version 2, the COSE_Sign as it came.</param>
        public TicketStart TryStartOnTicket(Byte[]?  Challenge,
                                            Byte[]   Ticket,
                                            Byte[]   StartRequest)
        {

            TicketStart decided;

            lock (ticketStartLock)
                decided = StartOnTicket(Challenge, Ticket, StartRequest);

            if (decided.Started)
                Log.Notice($"A charge was started on the charging ticket {decided.Decision.IdToken} of {decided.Decision.Ticket!.EMSP} at EVSE {decided.EVSE}, " +
                           $"held to {decided.Limits}{(decided.TransactionId is not null ? $" (transaction {decided.TransactionId})" : "")}.",
                           "tickets", "transactions");

            else
                Log.Warning($"A charging ticket{(decided.Decision?.IdToken is String id ? $" ({id})" : "")} was refused ({decided.Reason}): {decided.Why}",
                            "tickets", "transactions");

            return decided;

        }

        #endregion

        #region (private) StartOnTicket(Challenge, Ticket, StartRequest)

        /// <summary>
        /// What <see cref="TryStartOnTicket"/> does, with the challenges locked.
        /// </summary>
        private TicketStart StartOnTicket(Byte[]?  Challenge,
                                          Byte[]   Ticket,
                                          Byte[]   StartRequest)
        {

            var now = TimeProvider.GetUtcNow();

            #region The challenge is taken, by any attempt

            TicketChallenge? given = null;

            if (Challenge is { Length: TicketRequest.ChallengeLength } &&
                ticketChallenges.Remove(Convert.ToHexString(Challenge), out var held))
                given = held;

            #endregion

            #region Who this station is

            if (WhyNoTickets is String notWho)
                return TicketStart.Refuse(TicketRefusal.Unknown, $"This station starts no ticket by itself: {notWho}");

            #endregion

            #region The challenge, given and not over

            if (given is null)
                return TicketStart.Refuse(TicketRefusal.BadChallenge, "This station holds no such challenge: it never gave it, or it was taken by an attempt before.");

            if (given.IsOver(now))
                return TicketStart.Refuse(TicketRefusal.BadChallenge, $"The challenge was good until {given.NotAfter:HH:mm:ss} UTC, and it is {now:HH:mm:ss} UTC.");

            #endregion

            #region The checks of section 10.8

            var decision = OfflineTicketCheck.Check(Ticket, StartRequest, given.Value, this, TicketTime);

            if (!decision.Started)
                return TicketStart.Refuse(decision.Reason!.Value, decision.Why, decision);

            #endregion

            #region The EVSE: one of this station's, in service, free and not held for anybody else

            var evse = EVSEs.FirstOrDefault(candidate => candidate.EVSEId is not null && candidate.EVSEId == decision.EVSE);

            if (evse is null)
                return TicketStart.Refuse(TicketRefusal.Unknown, $"The EVSE '{decision.EVSE}' is not one of this station's any more.", decision);

            var idToken      = new OCPPv2_1.IdToken(decision.IdToken!, OCPPv2_1.IdTokenType.ChargingTicket);
            var reservation  = cs02.ReservationOf(OCPPv2_1.EVSE_Id.Parse(evse.Id));

            var busy         = !IsInService(evse)
                                   ? $"EVSE {evse.Id} is out of service."
                                   : WhyNoSessionStarts() is String notNow
                                         ? notNow
                                         : sessions.ContainsKey(evse.Id)
                                               ? $"EVSE {evse.Id} is already charging."
                                               : WhilePaying(evse.Id, now) is String paying
                                                     ? paying
                                                     : reservation is not null && !reservation.Admits(idToken)
                                                           ? $"EVSE {evse.Id} is reserved until {reservation.ExpiryDate:HH:mm} UTC."
                                                           : null;

            if (busy is not null)
                return TicketStart.Refuse(TicketRefusal.Unknown, busy, decision);

            #endregion

            #region The EVSE taken for the session first: a card or an app may want it this moment

            var limits   = decision.Limits;

            var session  = new ChargingSession(
                               evse.Id,
                               AuthorizationMethod.ChargingTicket,
                               decision.IdToken,
                               ProviderOf(decision.Ticket.EMSP),
                               now
                           ) {
                               MaxPower_kW = limits.KW
                           };

            if (!sessions.TryAdd(evse.Id, session))
                return TicketStart.Refuse(TicketRefusal.Unknown, $"EVSE {evse.Id} is already charging.", decision);

            #endregion

            #region One ticket, one charge: written down before it starts

            // Nothing has started yet: where it cannot be written down, the
            // EVSE is given back, and the ticket stays as good as it was.
            if (!Tickets.TryMarkStarted(decision.Ticket.Id, decision.Ticket.NotAfter, out var notMarked))
            {

                sessions.TryRemove(new KeyValuePair<Byte, ChargingSession>(evse.Id, session));

                return Tickets.WasStartedOn(decision.Ticket.Id)
                           ? TicketStart.Refuse(TicketRefusal.AlreadyUsed, notMarked, decision)
                           : TicketStart.Refuse(TicketRefusal.Unknown,     $"That this station started on the ticket could not be written down, so it starts nothing: {notMarked}", decision);

            }

            #endregion

            #region The session, held to the limits

            SetCharging(evse.Id, true);

            SessionBegan(
                evse.Id,
                Ticket:   new TransactionTicket(
                              decision.Ticket.EMSP,
                              Convert.ToBase64String(Ticket),
                              Convert.ToBase64String(StartRequest),
                              Convert.ToBase64String(given.Value),
                              limits.KW,
                              limits.Minutes,
                              limits.KWh
                          ),
                Offline:  !ReachesItsBackEnd()
            );

            WatchTicketLimits(evse.Id, session, limits);

            #endregion

            return TicketStart.Start(decision, evse.Id, Transactions.RunningAt(evse.Id)?.Id, limits);

        }

        #endregion

        #region (private) ReachesItsBackEnd()

        /// <summary>
        /// Whether this station reaches its back end now: the primary of
        /// either version accepted it, and its connection is up - as when a
        /// card is asked about.
        /// </summary>
        private Boolean ReachesItsBackEnd()

            => (ReachableRegistrationOf(cs02) ?? ReachableRegistrationOf(cs01)) is not null;

        #endregion

        #region (static) TicketIdTag16(EMSP, TicketId)

        /// <summary>
        /// The idTag a charge on a charging ticket is told by over OCPP 1.6 -
        /// in StartTransaction and StopTransaction: its EMSP, as the 2.1
        /// additionalInfo names it, "*", and the ticket's id, all 32
        /// hexadecimal characters in lower case - "DE*GDF*3f2a...a55", 39
        /// characters. Longer than the CiString20 of OCPP 1.6 on purpose (Achim,
        /// 2026-12-07): by the first 20 of the id alone a CSMS can tell a
        /// ticket from a card no more than it learns whose ticket it is.
        /// </summary>
        /// <param name="EMSP">The ticket's EMSP: "DE*GDF".</param>
        /// <param name="TicketId">The ticket's id, as hex.</param>
        public static String TicketIdTag16(String  EMSP,
                                           String  TicketId)

            => $"{EMSP}*{TicketId.ToLowerInvariant()}";

        #endregion

        #region (private static) TicketEvidenceJSON(Ticket)

        /// <summary>
        /// The evidence of a charge on a ticket, as the customData of its start
        /// carries it (section 10.11) - the TransactionEvent Started of OCPP 2.1
        /// and the StartTransaction of OCPP 1.6: the ticket and the start
        /// request as they came, and the challenge, Base64 - and the limits
        /// the charge was held to, the power among them, which OCPP's own
        /// transaction limits do not know.
        /// </summary>
        private static JObject TicketEvidenceJSON(TransactionTicket Ticket)
        {

            var limits = new JObject();

            if (Ticket.KW      is Decimal kW)      limits["kW"]      = kW;
            if (Ticket.Minutes is UInt32  minutes) limits["minutes"] = minutes;
            if (Ticket.KWh     is Decimal kWh)     limits["kWh"]     = kWh;

            return new JObject(
                       new JProperty("ticket",        Ticket.Ticket),
                       new JProperty("startRequest",  Ticket.StartRequest),
                       new JProperty("challenge",     Ticket.Challenge),
                       new JProperty("limits",        limits)
                   );

        }

        #endregion


        #region (private class) TicketWatch

        /// <summary>
        /// A charge whose limits are looked at - one on a ticket, or one the
        /// CSMS started or answered with a limit: its session, the energy and
        /// the time it is held to, what the meter of its EVSE said when it
        /// began, and the timer that looks. The limits of the CSMS may be
        /// raised while it runs; they are read and changed under the watch.
        /// </summary>
        private sealed class TicketWatch(ChargingSession  Session,
                                         Decimal?         KWh,
                                         TimeSpan?        MaxTime,
                                         Decimal?         MeterStart_Wh,
                                         Boolean          ByTheCSMS)
        {
            public ChargingSession  Session        { get; } = Session;
            public Decimal?         KWh            { get; set; } = KWh;
            public TimeSpan?        MaxTime        { get; set; } = MaxTime;
            public Decimal?         MeterStart_Wh  { get; } = MeterStart_Wh;
            public Boolean          ByTheCSMS      { get; } = ByTheCSMS;
            public ITimer?          Timer          { get; set; }
        }

        #endregion

        #region (private) WatchTicketLimits(EVSEId, Session, Limits) / WatchLimits(...) / StopWatching(EVSEId, Watch) / StopWatchingTicketLimits()

        /// <summary>
        /// Look every second at whether a charge on a ticket took the energy
        /// or ran the time it is held to, and end it when it did.
        /// </summary>
        private void WatchTicketLimits(Byte                 EVSEId,
                                       ChargingSession      Session,
                                       StationTicketLimits  Limits)

            => WatchLimits(EVSEId,
                           Session,
                           Limits.KWh,
                           Limits.Minutes is UInt32 minutes ? TimeSpan.FromMinutes(minutes) : null,
                           ByTheCSMS: false);

        /// <summary>
        /// Look every second at whether a charge took the energy or ran the
        /// time it is held to, and end it when it did: EnergyLimitReached,
        /// TimeLimitReached - as every other end, to its owner and its copies.
        /// </summary>
        private void WatchLimits(Byte             EVSEId,
                                 ChargingSession  Session,
                                 Decimal?         KWh,
                                 TimeSpan?        MaxTime,
                                 Boolean          ByTheCSMS)
        {

            if (KWh is null && MaxTime is null)
                return;

            var watch    = new TicketWatch(Session, KWh, MaxTime, Transactions.RunningAt(EVSEId)?.MeterStart_Wh, ByTheCSMS);

            if (ticketWatches.TryRemove(EVSEId, out var before))
                before.Timer?.Dispose();

            ticketWatches[EVSEId] = watch;

            watch.Timer  = TimeProvider.CreateTimer(_ => CheckTicketLimits(EVSEId, watch),
                                                    null,
                                                    TicketLimitsCheckInterval,
                                                    TicketLimitsCheckInterval);

        }

        /// <summary>
        /// Stop looking at the limits of a charge.
        /// </summary>
        private void StopWatching(Byte         EVSEId,
                                  TicketWatch  Watch)
        {

            Watch.Timer?.Dispose();

            ticketWatches.TryRemove(new KeyValuePair<Byte, TicketWatch>(EVSEId, Watch));

        }

        /// <summary>
        /// Stop looking at the limits of every charge - what a station does
        /// when it stops.
        /// </summary>
        private void StopWatchingTicketLimits()
        {
            foreach (var evseId in ticketWatches.Keys.ToArray())
                if (ticketWatches.TryRemove(evseId, out var watch))
                    watch.Timer?.Dispose();
        }

        #endregion

        #region (private) LimitsOfTheCSMS(EVSEId, Session, Limits)

        /// <summary>
        /// The CSMS limits a charge it started, or the one running under a
        /// transaction it answered: the energy and the time of OCPP 2.1's
        /// transactionLimit are kept to from now on - a limit given anew
        /// replaces the one before, which is how the CSMS raises it while the
        /// charge runs. A cost or a state of charge is not counted here: this
        /// station has no tariff, and knows no state of charge.
        /// </summary>
        private void LimitsOfTheCSMS(Byte                         EVSEId,
                                     ChargingSession              Session,
                                     OCPPv2_1.TransactionLimits   Limits)
        {

            var kWh      = Limits.MaxEnergy?.kWh;
            var maxTime  = Limits.MaxTime;

            if (kWh is null && maxTime is null)
                return;

            if (ticketWatches.TryGetValue(EVSEId, out var watch) && ReferenceEquals(watch.Session, Session))
            {

                // A charge on a ticket is held to what its ticket says, and
                // to nothing the CSMS says instead.
                if (!watch.ByTheCSMS)
                {
                    Log.Notice($"EVSE {EVSEId}: the CSMS gave a limit to a charge on a charging ticket, which keeps the limits of its ticket.", "ocpp", "tickets", "transactions");
                    return;
                }

                lock (watch)
                {
                    if (kWh     is not null) watch.KWh      = kWh;
                    if (maxTime is not null) watch.MaxTime  = maxTime;
                }

                Log.Info($"EVSE {EVSEId}: the CSMS holds the charge to {LimitsText(watch)} from now on.", "ocpp", "transactions");

                return;

            }

            WatchLimits(EVSEId, Session, kWh, maxTime, ByTheCSMS: true);

            Log.Info($"EVSE {EVSEId}: the CSMS holds the charge to {LimitsText(kWh, maxTime)}.", "ocpp", "transactions");

        }

        private static String LimitsText(TicketWatch Watch)
        {
            lock (Watch)
                return LimitsText(Watch.KWh, Watch.MaxTime);
        }

        private static String LimitsText(Decimal?   KWh,
                                         TimeSpan?  MaxTime)

            => String.Join(" and ", new[] {
                                        KWh     is Decimal  kWh  ? $"{kWh:0.###} kWh"                     : null,
                                        MaxTime is TimeSpan time ? $"{time.TotalMinutes:0.##} minutes" : null
                                    }.OfType<String>());

        #endregion

        #region (private) CheckTicketLimits(EVSEId, Watch)

        /// <summary>
        /// End a charge that took the energy or ran the time it is held to:
        /// EnergyLimitReached, TimeLimitReached. A session that ended
        /// otherwise is looked at no more.
        /// </summary>
        private void CheckTicketLimits(Byte         EVSEId,
                                       TicketWatch  Watch)
        {

            try
            {

                var session = Watch.Session;

                if (!sessions.TryGetValue(EVSEId, out var running) || !ReferenceEquals(running, session))
                {
                    StopWatching(EVSEId, Watch);
                    return;
                }

                Decimal?   kWh;
                TimeSpan?  maxTime;

                lock (Watch)
                {
                    kWh      = Watch.KWh;
                    maxTime  = Watch.MaxTime;
                }

                var now      = TimeProvider.GetUtcNow();
                var energy   = EnergyOf(EVSEId, session, Watch.MeterStart_Wh, now);

                TransactionStop? reached = kWh is Decimal most && energy >= most
                                               ? TransactionStop.EnergyLimitReached
                                               : maxTime is TimeSpan longest && now - session.StartedAt >= longest
                                                     ? TransactionStop.TimeLimitReached
                                                     : null;

                if (reached is null)
                    return;

                // Ended once, by whichever look came first.
                if (!sessions.TryRemove(new KeyValuePair<Byte, ChargingSession>(EVSEId, session)))
                    return;

                StopWatching(EVSEId, Watch);

                SetCharging(EVSEId, false);
                SessionEnded(EVSEId, reached.Value);

                var what = Watch.ByTheCSMS
                               ? "the charge the CSMS limited"
                               : $"the charge on the charging ticket {session.TokenUID}";

                Log.Notice(reached == TransactionStop.EnergyLimitReached
                               ? $"EVSE {EVSEId}: {what} took the {kWh:0.###} kWh it is held to, and was ended."
                               : $"EVSE {EVSEId}: {what} ran the {maxTime!.Value.TotalMinutes:0.##} minutes it is held to, and was ended.",
                           Watch.ByTheCSMS ? "ocpp" : "tickets", "transactions");

            }
            catch (Exception e)
            {
                Log.Warning($"EVSE {EVSEId}: the limits of a charge could not be looked at: {e.Message}", "tickets", "transactions");
            }

        }

        #endregion

        #region (private) EnergyOf(EVSEId, Session, MeterStart_Wh, Now)

        /// <summary>
        /// What a charge took so far, in kWh: what the meter of its EVSE counted
        /// since it began, where one is read; what the simulated charge would
        /// have drawn otherwise.
        /// </summary>
        private Decimal EnergyOf(Byte             EVSEId,
                                 ChargingSession  Session,
                                 Decimal?         MeterStart_Wh,
                                 DateTimeOffset   Now)

            => MeterOf(EVSEId)?.Reading?.Imported_Wh is Decimal now_Wh && MeterStart_Wh is Decimal start_Wh
                   ? (now_Wh - start_Wh) / 1000m
                   : Session.SimulatedEnergy_kWh(Now, EVSEs.FirstOrDefault(evse => evse.Id == EVSEId)?.MaxPower_kW ?? 0m);

        #endregion

    }

}
