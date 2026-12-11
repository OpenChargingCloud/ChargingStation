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

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.ChargingStation.Transactions;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// A reading the meter signs where the price of energy changes during a
    /// charge: the CSMS never works out how much energy flowed before and
    /// after a change, it bills what the meter signed - and the lower price
    /// where the meter signed nothing at the change (WebPaymentSettlement in
    /// the CSMS; docs/SignedTariffChange-Proposal.md in CSMSCLI).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>When.</b> The tariff of a charge is the default tariff of its EVSE
    /// when it began, kept for the whole of it. From the prices of energy and
    /// their conditions of the clock - the date, the day of the week, the
    /// time of day, in the station's local time - and of the duration since
    /// the start, the station works out the next moment the price of energy
    /// changes. A change that hangs on the energy so far needs no reading:
    /// the CSMS cuts the energy itself.
    /// </para>
    /// <para>
    /// <b>Ahead of it</b> the meter is told the moment (command 3 of the
    /// session model with "at"), and takes the reading by its own clock then,
    /// OCMF "T", into the document it signs at the end. A moment later the
    /// station reads the reading back, tells the CSMS - a TransactionEvent
    /// Updated with the trigger reason TariffChanged and that reading - and
    /// tells the meter the next change.
    /// </para>
    /// <para>
    /// <b>A meter that cannot</b> - its session model of before such readings,
    /// or no room left in the document - is said in the log, and the CSMS is
    /// told of the change all the same, with the station's own reading; it
    /// bills the lower price then.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// How long after a change the station reads the meter's reading back.
        /// </summary>
        internal TimeSpan  TariffChangeReadBack     { get; set; } = TimeSpan.FromSeconds(3);

        /// <summary>
        /// How far ahead a change is looked for.
        /// </summary>
        internal TimeSpan  TariffChangeHorizon      { get; set; } = TimeSpan.FromDays(8);

        private sealed class TariffPlan(Byte             EVSE,
                                        OCPPv2_1.Tariff  Tariff,
                                        DateTimeOffset   StartedAt)
        {
            public Byte             EVSE       { get; } = EVSE;
            public OCPPv2_1.Tariff  Tariff     { get; } = Tariff;
            public DateTimeOffset   StartedAt  { get; } = StartedAt;
            public ITimer?          Timer      { get; set; }
            public Boolean          Said       { get; set; }
        }

        private readonly ConcurrentDictionary<String, TariffPlan>  tariffPlans  = new();

        #endregion


        #region (private) KeepTheTariffOf(EVSEId, SignedId, StartedAt)

        /// <summary>
        /// The tariff a signed session began with: the default tariff of its
        /// EVSE then, for the whole of it.
        /// </summary>
        private void KeepTheTariffOf(Byte            EVSEId,
                                     String          SignedId,
                                     DateTimeOffset  StartedAt)
        {
            if (DefaultTariffOf(EVSEId) is OCPPv2_1.Tariff tariff)
                tariffPlans[SignedId] = new TariffPlan(EVSEId, tariff, StartedAt);
        }

        #endregion

        #region (private) PlanTariffChange(Meter, SignedId, After)

        /// <summary>
        /// Tell the meter of a signed session the next moment the price of
        /// energy changes after the given one, where there is one, and read
        /// it back a moment after it. Done in the order of what the meter of
        /// the EVSE is told - see <see cref="Signing"/>.
        /// </summary>
        private async Task PlanTariffChange(EVSEMeter       Meter,
                                            String          SignedId,
                                            DateTimeOffset  After)
        {

            if (!tariffPlans.TryGetValue(SignedId, out var plan) ||
                !signing.TryGetValue(plan.EVSE, out var current) || current != SignedId)
                return;

            if (NextEnergyPriceChange(plan.Tariff, plan.StartedAt, After) is not DateTimeOffset change)
                return;

            var answer = await Meter.TariffChange(SignedId, null, change, signingStops.Token);

            if (!answer.Done)
                Say(plan, Meter, answer);

            var due = change + TariffChangeReadBack - TimeProvider.GetUtcNow();

            plan.Timer?.Dispose();
            plan.Timer = TimeProvider.CreateTimer(
                             _ => Signing(plan.EVSE, () => TariffChanged(plan.EVSE, SignedId, change)),
                             null,
                             due > TimeSpan.Zero ? due : TimeSpan.Zero,
                             Timeout.InfiniteTimeSpan
                         );

        }

        /// <summary>
        /// What the meter could not: once a session for a meter that takes no
        /// such readings, every time for another reason.
        /// </summary>
        private void Say(TariffPlan          Plan,
                         EVSEMeter           Meter,
                         TariffChangeAnswer  Answer)
        {

            if (!Answer.Known && Plan.Said)
                return;

            Plan.Said = true;

            Log.Warning($"{Meter.About}: the meter takes no reading where the price of energy changes, so the energy across the change is billed at the lower price: {Answer.Error}",
                        "meter", "sessions", "tariffs");

        }

        #endregion

        #region (private) TariffChanged(EVSEId, SignedId, Change)

        /// <summary>
        /// A moment after a change of the price of energy: the reading the
        /// meter took read back, the CSMS told, the next change planned.
        /// </summary>
        private async Task TariffChanged(Byte            EVSEId,
                                         String          SignedId,
                                         DateTimeOffset  Change)
        {

            if (!tariffPlans.TryGetValue(SignedId, out var plan) ||
                !signing.TryGetValue(EVSEId, out var current) || current != SignedId)
                return;

            if (MeterOf(EVSEId) is not EVSEMeter meter)
                return;

            var answer  = await meter.TariffChanges(signingStops.Token);

            // The meter's own, where it took one at the change; the station's
            // reading otherwise.
            var signed  = answer.Done && answer.LastAt is DateTimeOffset lastAt && answer.Last_kWh is Decimal last_kWh &&
                          lastAt >= Change.AddSeconds(-1) && lastAt <= Change + TariffChangeReadBack + TimeSpan.FromSeconds(1);

            DateTimeOffset at;
            Decimal?       wh;

            if (signed)
            {
                at = answer.LastAt!.Value;
                wh = answer.Last_kWh!.Value * 1000m;
                Log.Info($"{meter.About}: the meter took its reading at the change of the price of energy at {at.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z: {wh} Wh.",
                         "meter", "sessions", "tariffs");
            }
            else
            {

                at = Change;
                wh = meter.Reading?.Imported_Wh;

                if (answer.Known)
                    Log.Warning($"{meter.About}: the meter took no reading at the change of the price of energy at {Change.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z" +
                                (answer.Error is not null ? $": {answer.Error}" : "."),
                                "meter", "sessions", "tariffs");

            }

            if (wh is Decimal value)
                QueueTariffChanged(SignedId, at, value);

            await PlanTariffChange(meter, SignedId, Change);

        }

        #endregion

        #region (private) QueueTariffChanged(SignedId, At, Wh)

        /// <summary>
        /// Tell the owner of the transaction of a signed session that the
        /// price of energy changed: a TransactionEvent Updated with the trigger
        /// reason TariffChanged in OCPP 2.1, a MeterValues in OCPP 1.6 - with
        /// the reading at the change.
        /// </summary>
        private void QueueTariffChanged(String          SignedId,
                                        DateTimeOffset  At,
                                        Decimal         Wh)
        {

            try
            {

                lock (transactionsLock)
                {

                    if (Transactions.Running.FirstOrDefault(transaction => transaction.SignedSession == SignedId) is not StationTransaction transaction)
                        return;

                    if (OwnerOf(transaction) is not (String peer, ConnectionEntry connection))
                        return;

                    // After its start, which the owner may not have been told of yet.
                    QueueStart(transaction.Id, peer, connection);

                    if (Transactions.Of(transaction.Id) is not StationTransaction counted)
                        return;

                    var payload = new JObject(
                                      new JProperty("transaction",  counted.Id),
                                      new JProperty("peer",         peer),
                                      new JProperty("eventType",    "Updated"),
                                      new JProperty("trigger",      OCPPv2_1.TriggerReason.TariffChanged.ToString()),
                                      new JProperty("timestamp",    StationTransaction.Moment(At)),
                                      new JProperty("evse",         counted.EVSE),
                                      new JProperty("connector",    counted.Connector),
                                      new JProperty("sampled",      new JArray(
                                                                        new JObject(
                                                                            new JProperty("measurand",  "Energy.Active.Import.Register"),
                                                                            new JProperty("value",      Wh),
                                                                            new JProperty("unit",       "Wh"),
                                                                            new JProperty("context",    "Other")
                                                                        )
                                                                    ))
                                  );

                    if (connection.OCPPVersion == OCPPVersion.OCPP1_6)
                        _ = cs01.QueueAsync(MeterValuesKind, payload, QueuedMessageClass.Transaction, DestinationOf(connection));

                    else
                    {
                        var peerOf          = counted.PeerOf(peer);
                        payload["seqNo"]    = peerOf.NextSeqNo;
                        Transactions.Change(counted.Id, current => current.WithPeer(peer, peerOf with { NextSeqNo = peerOf.NextSeqNo + 1 }), TimeProvider.GetUtcNow());
                        _ = cs02.QueueAsync(TransactionEventKind, payload, QueuedMessageClass.Transaction, DestinationOf(connection));
                    }

                }

            }
            catch (Exception e)
            {
                Log.Warning($"The change of the price of energy of the signed session '{SignedId}' could not be told: {e.Message}", "ocpp", "transactions");
            }

        }

        #endregion

        #region (private) ForgetTariffChanges(SignedId) / ForgetAllTariffChanges()

        /// <summary>
        /// A signed session ended: no change of its tariff to wait for any more.
        /// What the meter was told for later it drops at the stop.
        /// </summary>
        private void ForgetTariffChanges(String SignedId)
        {
            if (tariffPlans.TryRemove(SignedId, out var plan))
                plan.Timer?.Dispose();
        }

        private void ForgetAllTariffChanges()
        {
            foreach (var signedId in tariffPlans.Keys.ToArray())
                ForgetTariffChanges(signedId);
        }

        #endregion


        #region (internal) NextEnergyPriceChange(Tariff, StartedAt, After)

        /// <summary>
        /// The first moment after the given one at which the price of energy of
        /// a charge that began at the given moment changes, to the second;
        /// null where it does not within <see cref="TariffChangeHorizon"/>.
        /// </summary>
        /// <remarks>
        /// Looked for minute by minute, then to the second: a meter takes its
        /// reading at a whole second, and the CSMS takes one up to two seconds
        /// after the change as the reading at it.
        /// </remarks>
        internal DateTimeOffset? NextEnergyPriceChange(OCPPv2_1.Tariff  Tariff,
                                                       DateTimeOffset   StartedAt,
                                                       DateTimeOffset   After)
        {

            if (Tariff.Energy is null || !Tariff.Energy.Prices.Any())
                return null;

            var from    = new DateTimeOffset(After.UtcTicks - After.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
            var price   = EnergyPriceAt(Tariff, StartedAt, from);
            var before  = from;
            var minute  = new DateTimeOffset(from.UtcTicks - from.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero).AddMinutes(1);
            var until   = from + TariffChangeHorizon;

            for (; minute <= until; minute = minute.AddMinutes(1))
            {

                if (EnergyPriceAt(Tariff, StartedAt, minute) == price)
                {
                    before = minute;
                    continue;
                }

                // Somewhere after before and no later than this minute.
                var low  = before;
                var high = minute;

                while (high - low > TimeSpan.FromSeconds(1))
                {

                    var middle = low.AddSeconds(Math.Floor((high - low).TotalSeconds / 2));

                    if (EnergyPriceAt(Tariff, StartedAt, middle) == price)
                        low  = middle;
                    else
                        high = middle;

                }

                return high;

            }

            return null;

        }

        /// <summary>
        /// The price of energy at a moment by the conditions of the clock and
        /// of the duration since the start alone: those of the energy, the
        /// power and the current are the CSMS's to cut.
        /// </summary>
        private Decimal? EnergyPriceAt(OCPPv2_1.Tariff  Tariff,
                                       DateTimeOffset   StartedAt,
                                       DateTimeOffset   At)
        {

            if (Tariff.ValidFrom is DateTimeOffset validFrom && At < validFrom ||
                Tariff.ValidTo   is DateTimeOffset validTo   && At >= validTo)
                return null;

            var local    = InLocalTime(At);
            var elapsed  = At - StartedAt;

            foreach (var price in Tariff.Energy?.Prices ?? [])
            {

                if (!HoldsAt(price.Conditions, local))
                    continue;

                if (price.Conditions is OCPPv2_1.TariffConditions conditions &&
                    (conditions.MinTime is TimeSpan least && elapsed <  least ||
                     conditions.MaxTime is TimeSpan most  && elapsed >= most))
                    continue;

                return price.PriceKWh;

            }

            return null;

        }

        #endregion


    }

}
