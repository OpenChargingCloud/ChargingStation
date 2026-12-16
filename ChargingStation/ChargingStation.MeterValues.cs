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

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.ChargingStation.Transactions;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// What the owner of a transaction is told of the meter of its EVSE while
    /// the transaction runs: every so many seconds from its start, the
    /// measurands this station is set to - a TransactionEvent Updated of
    /// trigger MeterValuePeriodic in OCPP 2.1, a MeterValues in OCPP 1.6
    /// (Node-Connections-Concept.md 3.6.10, round T1b).
    /// </summary>
    /// <remarks>
    /// <para>
    /// One setting of the station - see <see cref="MeterValuesConfiguration"/>:
    /// in the configuration file, on the page of the meters, at the console,
    /// and over OCPP as MeterValueSampleInterval and MeterValuesSampledData
    /// (1.6) or as SampledDataCtrlr's TxUpdatedInterval and
    /// TxUpdatedMeasurands (2.1). None by default.
    /// </para>
    /// <para>
    /// A sample is what the meter said when it was last read - the station
    /// reads its meters by itself, see ChargingStation.Meters.cs -, with the
    /// time it said it. A meter that was not read again since the last
    /// sample gives none: the same reading twice is no news, and a meter out
    /// of reach is not made to look as if it were read.
    /// </para>
    /// <para>
    /// A sample waits in the queue as the start and the end do, after the
    /// start and before the end. Periodic values are not signed: the meter
    /// signs the session as a whole, and its OCMF document goes with the end
    /// - see ChargingStation.Transactions.cs.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// What a MeterValues of OCPP 1.6 waits in the queue as.
        /// </summary>
        public const String MeterValuesKind = "MeterValues";

        /// <summary>
        /// The transactions sampled now, by their id: the timer, and when the
        /// reading of the last sample was taken.
        /// </summary>
        private readonly Dictionary<String, Sampler>  samplers         = [];

        private readonly Lock                         meterValuesLock  = new();

        private sealed class Sampler(ITimer Timer)
        {
            public ITimer           Timer   { get; } = Timer;
            public DateTimeOffset?  LastAt  { get; set; }
        }

        #endregion

        #region Properties

        /// <summary>
        /// How many seconds apart the owner of a transaction is told of the
        /// meter while it runs, from its start; 0 for never.
        /// </summary>
        public UInt32                 MeterValuesInterval_s  { get; private set; }

        /// <summary>
        /// What it is told of each time.
        /// </summary>
        public IReadOnlyList<String>  MeterValuesMeasurands  { get; private set; }

        /// <summary>
        /// When the signed value of a meter carries its public key over OCPP
        /// 1.6: Never, OncePerTransaction or EveryMeterValue - see
        /// <see cref="MeterValuesConfiguration"/>.
        /// </summary>
        public String                 MeterPublicKeyWith     { get; private set; }

        #endregion


        #region MeterValuesJSON()

        /// <summary>
        /// What this station tells the owner of a transaction while it runs,
        /// and what it could tell.
        /// </summary>
        public JObject MeterValuesJSON()

            => new (
                   new JProperty("interval",     MeterValuesInterval_s),
                   new JProperty("measurands",   new JArray(MeterValuesMeasurands)),
                   new JProperty("publicKey",         MeterPublicKeyWith),
                   new JProperty("publicKeyChoices",  new JArray(MeterValuesConfiguration.PublicKeyChoices)),
                   new JProperty("supported",    new JArray(MeterValuesConfiguration.SupportedMeasurands)),
                   new JProperty("maxInterval",  MeterValuesConfiguration.MaxInterval_s)
               );

        #endregion

        #region TryUpdateMeterValues(JSON, out Error, out NotSaved)

        /// <summary>
        /// Change what this station tells the owner of a transaction while it
        /// runs: of what the given object says - "interval", "measurands",
        /// "publicKey" -,
        /// and of nothing else. Written to the configuration file first; the
        /// transactions running now are sampled at the new interval from now.
        /// </summary>
        /// <param name="JSON">What changes, in the shape of the "meterValues" section.</param>
        /// <param name="Error">Why nothing was changed.</param>
        /// <param name="NotSaved">True where the configuration file could not be read or written: nothing about the change was wrong, and nothing was changed.</param>
        public Boolean TryUpdateMeterValues(JObject                           JSON,
                                            [NotNullWhen(false)] out String?  Error,
                                            out Boolean                       NotSaved)
        {

            NotSaved = false;

            if (!MeterValuesConfiguration.TryParseInterval  (JSON["interval"],   "interval",   out var interval,   out Error) ||
                !MeterValuesConfiguration.TryParseMeasurands(JSON["measurands"], "measurands", out var measurands, out Error) ||
                !MeterValuesConfiguration.TryParsePublicKey (JSON["publicKey"],  "publicKey",  out var publicKey,  out Error))
            {
                return false;
            }

            lock (meterValuesLock)
            {

                var newInterval    = interval   ?? MeterValuesInterval_s;
                var newMeasurands  = measurands ?? MeterValuesMeasurands;
                var newPublicKey   = publicKey  ?? MeterPublicKeyWith;

                if (newInterval == MeterValuesInterval_s && newMeasurands.SequenceEqual(MeterValuesMeasurands) && newPublicKey == MeterPublicKeyWith)
                    return true;

                if (!ConfigFile.TryReplaceSection(MeterValuesConfiguration.SectionName,
                                                  new MeterValuesConfiguration(newInterval,
                                                                               newMeasurands,
                                                                               // The default says nothing in the file.
                                                                               newPublicKey == MeterValuesConfiguration.DefaultPublicKey ? null : newPublicKey).ToJSON(),
                                                  out Error))
                {
                    NotSaved = true;
                    return false;
                }

                var intervalChanged    = newInterval != MeterValuesInterval_s;

                MeterValuesInterval_s  = newInterval;
                MeterValuesMeasurands  = newMeasurands;

                if (newPublicKey != MeterPublicKeyWith)
                {
                    MeterPublicKeyWith = newPublicKey;
                    Log.Notice($"The signed value of a meter carries its public key over OCPP 1.6: {newPublicKey}.", "ocpp", "transactions", "meters");
                }

                Log.Notice($"During a transaction this station tells its owner: {new MeterValuesConfiguration(newInterval, newMeasurands)}.", "ocpp", "transactions");

                if (intervalChanged)
                    SampleTheRunningTransactions();

                return true;

            }

        }

        #endregion


        #region (private) StartSampling(Transaction) / StopSampling(TransactionId) / SampleTheRunningTransactions() / StopAllSampling()

        /// <summary>
        /// Sample a running transaction at the interval of now, from now on;
        /// nothing where the interval is 0 or nobody is told of it.
        /// </summary>
        private void StartSampling(StationTransaction Transaction)
        {

            lock (meterValuesLock)
            {

                StopSampling(Transaction.Id);

                if (MeterValuesInterval_s == 0 || Transaction.Owner is null || !Transaction.IsRunning)
                    return;

                var every   = TimeSpan.FromSeconds(MeterValuesInterval_s);
                var id      = Transaction.Id;

                samplers[id] = new Sampler(TimeProvider.CreateTimer(_ => Sample(id), null, every, every));

            }

        }

        /// <summary>
        /// Stop sampling a transaction.
        /// </summary>
        private void StopSampling(String TransactionId)
        {
            lock (meterValuesLock)
            {
                if (samplers.Remove(TransactionId, out var sampler))
                    sampler.Timer.Dispose();
            }
        }

        /// <summary>
        /// Sample every running transaction at the interval of now, from now on.
        /// </summary>
        private void SampleTheRunningTransactions()
        {
            foreach (var transaction in Transactions.All.Where(transaction => transaction.IsRunning))
                StartSampling(transaction);
        }

        /// <summary>
        /// Stop sampling anything - what a station does when it stops.
        /// </summary>
        private void StopAllSampling()
        {
            lock (meterValuesLock)
            {
                foreach (var sampler in samplers.Values)
                    sampler.Timer.Dispose();
                samplers.Clear();
            }
        }

        #endregion

        #region (private) Sample(TransactionId)

        /// <summary>
        /// Queue what the meter of a running transaction's EVSE said last, for
        /// its owner: where it was read since the last sample, and measures
        /// any of the measurands of now.
        /// </summary>
        private void Sample(String TransactionId)
        {

            try
            {

                lock (transactionsLock)
                {

                    if (Transactions.Of(TransactionId) is not StationTransaction transaction || !transaction.IsRunning)
                    {
                        StopSampling(TransactionId);
                        return;
                    }

                    if (MeterOf(transaction.EVSE)?.Reading is not MeterReading reading)
                        return;

                    lock (meterValuesLock)
                    {

                        if (!samplers.TryGetValue(TransactionId, out var sampler) ||
                            (sampler.LastAt.HasValue && reading.At <= sampler.LastAt.Value))
                            return;

                        sampler.LastAt = reading.At;

                    }

                    var sampled = SampledOf(reading, MeterValuesMeasurands);

                    if (sampled.Count == 0)
                        return;

                    if (OwnerOf(transaction) is (String peer, ConnectionEntry connection))
                    {

                        // After its start, which the owner may not have been told of yet.
                        QueueStart(transaction.Id, peer, connection);

                        QueueSample(transaction.Id, peer, connection, reading.At, sampled);

                    }

                    // And to every back end told copies of it: a TransactionEvent
                    // Updated in OCPP 2.1, MeterValues in OCPP 1.6
                    // (Node-Connections-Concept.md 3.6.10, point 8).
                    foreach (var copy in Transactions.Of(TransactionId)?.Copies.ToArray() ?? [])
                        if (CopyConnectionOf(TransactionId, copy) is ConnectionEntry copyConnection)
                            QueueSample(TransactionId, copy, copyConnection, reading.At, sampled);

                }

            }
            catch (Exception e)
            {
                Log.Warning($"Transaction {TransactionId}: the meter could not be sampled: {e.Message}", "ocpp", "transactions");
            }

        }

        #endregion

        #region (private) RunningToTrigger(EVSE) / TriggeredTransactionEvents(EVSE)

        /// <summary>
        /// The transactions under way a TriggerMessage(TransactionEvent) of
        /// OCPP 2.1 is about: the one at the EVSE asked for, or every one.
        /// </summary>
        private StationTransaction[] RunningToTrigger(OCPPv2_1.EVSE? EVSE)
        {
            lock (transactionsLock)
            {
                return [.. Transactions.Running.Where(transaction => EVSE is null || transaction.EVSE == EVSE.Id.Value)];
            }
        }

        /// <summary>
        /// A TriggerMessage(TransactionEvent) was answered: a TransactionEvent
        /// Updated with the trigger reason Trigger for each transaction it is
        /// about, to its owner, with what the meter of its EVSE said last -
        /// and the owner's answer to it, a limit it raised say, taken as that
        /// to any other.
        /// </summary>
        private void TriggeredTransactionEvents(OCPPv2_1.EVSE? EVSE)
        {

            try
            {

                lock (transactionsLock)
                {

                    foreach (var transaction in RunningToTrigger(EVSE))
                    {

                        if (OwnerOf(transaction) is not (String peer, ConnectionEntry connection) ||
                            connection.OCPPVersion == OCPPVersion.OCPP1_6)
                            continue;

                        // After its start, which the owner may not have been told of yet.
                        QueueStart(transaction.Id, peer, connection);

                        if (Transactions.Of(transaction.Id) is not StationTransaction counted)
                            continue;

                        var reading  = MeterOf(transaction.EVSE)?.Reading;
                        var sampled  = reading is not null
                                           ? SampledOf(reading, MeterValuesMeasurands.Count > 0 ? MeterValuesMeasurands : [ "Energy.Active.Import.Register" ])
                                           : new JArray();

                        // Read because it was asked for.
                        foreach (var sample in sampled.OfType<JObject>())
                            sample["context"] = "Trigger";

                        var payload  = new JObject(
                                           new JProperty("transaction",  counted.Id),
                                           new JProperty("peer",         peer),
                                           new JProperty("eventType",    "Updated"),
                                           new JProperty("trigger",      OCPPv2_1.TriggerReason.Trigger.ToString()),
                                           new JProperty("timestamp",    StationTransaction.Moment(reading?.At ?? TimeProvider.GetUtcNow())),
                                           new JProperty("evse",         counted.EVSE),
                                           new JProperty("connector",    counted.Connector),
                                           new JProperty("sampled",      sampled)
                                       );

                        var peerOf          = counted.PeerOf(peer);
                        payload["seqNo"]    = peerOf.NextSeqNo;
                        Transactions.Change(counted.Id, current => current.WithPeer(peer, peerOf with { NextSeqNo = peerOf.NextSeqNo + 1 }), TimeProvider.GetUtcNow());
                        _ = cs02.QueueAsync(TransactionEventKind, payload, QueuedMessageClass.Transaction, DestinationOf(connection));

                        Log.Info($"Transaction {counted.Id}: a TransactionEvent was asked for by a TriggerMessage, and is sent.", "ocpp", "transactions");

                    }

                }

            }
            catch (Exception e)
            {
                Log.Warning($"A TransactionEvent asked for by a TriggerMessage could not be sent: {e.Message}", "ocpp", "transactions");
            }

        }

        #endregion

        #region (private) QueueSample(TransactionId, Peer, Connection, At, Sampled)

        /// <summary>
        /// Queue what the meter said for one back end of a transaction, in the
        /// version its connection speaks. Called with the transactions locked.
        /// </summary>
        private void QueueSample(String           TransactionId,
                                 String           Peer,
                                 ConnectionEntry  Connection,
                                 DateTimeOffset   At,
                                 JArray           Sampled)
        {

            if (Transactions.Of(TransactionId) is not StationTransaction counted)
                return;

            var payload = new JObject(
                              new JProperty("transaction",  counted.Id),
                              new JProperty("peer",         Peer),
                              new JProperty("eventType",    "Updated"),
                              new JProperty("timestamp",    StationTransaction.Moment(At)),
                              new JProperty("evse",         counted.EVSE),
                              new JProperty("connector",    counted.Connector),
                              new JProperty("sampled",      Sampled.DeepClone())
                          );

            if (Connection.OCPPVersion == OCPPVersion.OCPP1_6)
                _ = cs01.QueueAsync(MeterValuesKind, payload, QueuedMessageClass.Transaction, DestinationOf(Connection));

            else
            {
                var peerOf          = counted.PeerOf(Peer);
                payload["seqNo"]    = peerOf.NextSeqNo;
                Transactions.Change(counted.Id, current => current.WithPeer(Peer, peerOf with { NextSeqNo = peerOf.NextSeqNo + 1 }), TimeProvider.GetUtcNow());
                _ = cs02.QueueAsync(TransactionEventKind, payload, QueuedMessageClass.Transaction, DestinationOf(Connection));
            }

        }

        #endregion

        #region (private static) SampledOf(Reading, Measurands)

        /// <summary>
        /// The given measurands of a reading, as they wait in the queue: each
        /// with its value and its unit; one the meter did not say is left out.
        /// </summary>
        private static JArray SampledOf(MeterReading           Reading,
                                        IReadOnlyList<String>  Measurands)
        {

            var sampled = new JArray();

            foreach (var measurand in Measurands)
            {

                (Decimal? Value, String? Unit) value = measurand switch {
                    "Energy.Active.Import.Register"  => (Reading.Imported_Wh,   "Wh"),
                    "Energy.Active.Export.Register"  => (Reading.Exported_Wh,   "Wh"),
                    "Power.Active.Import"            => (Reading.Power_W.All,   "W"),
                    "Current.Import"                 => (Reading.Current_A.All, "A"),
                    "Voltage"                        => (Reading.Voltage_V.All, "V"),
                    "Frequency"                      => (Reading.Frequency_Hz,  null),
                    _                                => (null,                  null)
                };

                if (value.Value is not Decimal number)
                    continue;

                var json = new JObject(
                               new JProperty("measurand",  measurand),
                               new JProperty("value",      number)
                           );

                if (value.Unit is not null)
                    json.Add("unit", value.Unit);

                sampled.Add(json);

            }

            return sampled;

        }

        #endregion

        #region (private) SampledValues21(Payload, Timestamp) / SampledValues16(Payload, Timestamp)

        /// <summary>
        /// The sample of a queued TransactionEvent Updated, as OCPP 2.1 says it.
        /// </summary>
        private OCPPv2_1.MeterValue[] SampledValues21(JObject         Payload,
                                                      DateTimeOffset  Timestamp)

            => [
                   new OCPPv2_1.MeterValue(
                       Timestamp,
                       [.. (Payload["sampled"] as JArray ?? []).
                               OfType<JObject>().
                               Where (sample => sample["value"]?.Type is JTokenType.Integer or JTokenType.Float &&
                                                OCPPv2_1.Measurand.TryParse(sample.Value<String>("measurand") ?? "", out _)).
                               Select(sample => new OCPPv2_1.SampledValue(
                                                    sample["value"]!.AsDecimal(),
                                                    Context:           OCPPv2_1.ReadingContext.TryParse(sample.Value<String>("context") ?? "") ?? OCPPv2_1.ReadingContext.SamplePeriodic,
                                                    Measurand:         OCPPv2_1.Measurand.Parse(sample.Value<String>("measurand")!),
                                                    // A reading the meter signed on its own: the one a
                                                    // session began at, signed when it began.
                                                    SignedMeterValue:  sample.Value<String>("ocmf") is String document
                                                                           ? new OCPPv2_1.SignedMeterValue(Base64Of(document), "OCMF", PublicKey: KeyToSend(sample.Value<String>("publicKey")))
                                                                           : null,
                                                    UnitOfMeasure:     sample.Value<String>("unit") switch {
                                                                           "Wh"  => OCPPv2_1.UnitsOfMeasure.Wh(),
                                                                           "W"   => OCPPv2_1.UnitsOfMeasure.Watts(),
                                                                           "A"   => OCPPv2_1.UnitsOfMeasure.Amperes(),
                                                                           "V"   => OCPPv2_1.UnitsOfMeasure.Voltage(),
                                                                           _     => null
                                                                       }
                                                ))]
                   )
               ];

        /// <summary>
        /// The sample of a queued MeterValues, as OCPP 1.6 says it.
        /// </summary>
        private OCPPv1_6.MeterValue[] SampledValues16(JObject         Payload,
                                                      DateTimeOffset  Timestamp)

            => [
                   new OCPPv1_6.MeterValue(
                       Timestamp,
                       [.. (Payload["sampled"] as JArray ?? []).
                               OfType<JObject>().
                               Where (sample => sample["value"]?.Type is JTokenType.Integer or JTokenType.Float &&
                                                MeterValuesConfiguration.SupportedMeasurands.Contains(sample.Value<String>("measurand") ?? "")).
                               Select(sample => new OCPPv1_6.SampledValue(
                                                    // A reading the meter signed on its own, as the OCA
                                                    // paper "Signed Meter Values in OCPP" has it.
                                                    sample.Value<String>("ocmf") is String document
                                                        ? SignedValue16(document, sample.Value<String>("publicKey"))
                                                        : sample["value"]!.AsDecimal().ToString(CultureInfo.InvariantCulture),
                                                    Context:    sample.Value<String>("context") switch {
                                                                    "Other"              => OCPPv1_6.ReadingContexts.Other,
                                                                    "Transaction.Begin"  => OCPPv1_6.ReadingContexts.TransactionBegin,
                                                                    _                    => OCPPv1_6.ReadingContexts.SamplePeriodic
                                                                },
                                                    Format:     sample["ocmf"]?.Type == JTokenType.String ? OCPPv1_6.ValueFormats.SignedData : null,
                                                    Measurand:  OCPPv1_6.MeasurandExtensions.Parse(sample.Value<String>("measurand")!),
                                                    Unit:       sample.Value<String>("unit") switch {
                                                                    "Wh"  => OCPPv1_6.UnitsOfMeasure.Wh,
                                                                    "W"   => OCPPv1_6.UnitsOfMeasure.Watts,
                                                                    "A"   => OCPPv1_6.UnitsOfMeasure.Amperes,
                                                                    "V"   => OCPPv1_6.UnitsOfMeasure.Voltage,
                                                                    _     => null
                                                                }
                                                ))]
                   )
               ];

        #endregion


        #region (private) AttachMeterValues(ChargePoint, ChargingStation)

        /// <summary>
        /// The setting as each version names it: three configuration keys of
        /// OCPP 1.6, SampledDataCtrlr of OCPP 2.1. And the key of the meter
        /// after the OCA paper "Signed Meter Values in OCPP" (v1.0,
        /// 2025-02-10): PublicKeyWithSignedMeterValue and MeterPublicKey1, 2,
        /// ... of OCPP 1.6; OCPPCommCtrlr's PublicKeyWithSignedMeterValue -
        /// the same setting - and FiscalMetering's PublicKey at each EVSE of
        /// OCPP 2.1.
        /// </summary>
        private void AttachMeterValues(OCPPv1_6.TestChargePointNode         ChargePoint,
                                       OCPPv2_1.CS.TestChargingStationNode  ChargingStation)
        {

            ChargePoint.    AddConfigurationKeySource(new MeterValueKeys(this));
            ChargingStation.AddComponent(new OCPPv2_1.SampledDataCtrlr(new SampledDataSource(this)));

            foreach (var commCtrlr in ChargingStation.GetComponentConfigs<OCPPv2_1.ComponentConfig>(nameof(OCPPv2_1.OCPPCommCtrlr)))
                commCtrlr.AddVariableConfigs([ PublicKeyWithSignedMeterValue21() ]);

            foreach (var evse in EVSEs)
                if (ChargingStation.TryGetEVSE(OCPPv2_1.EVSE_Id.Parse(evse.Id), out var evse21))
                    evse21.AddComponent(FiscalMetering21(evse.Id));

        }

        #endregion

        #region (private) PublicKeyWithSignedMeterValue21() / FiscalMetering21(EVSEId)

        /// <summary>
        /// OCPPCommCtrlr's PublicKeyWithSignedMeterValue of OCPP 2.1, as the
        /// OCA paper names it there: the setting of this station that OCPP 1.6
        /// names so too - in place of the one the component was made with,
        /// which is the component's own.
        /// </summary>
        private OCPPv2_1.VariableConfig PublicKeyWithSignedMeterValue21()

            => new (
                   Name:             OCPPv1_6.ConfigurationKey.Keys.PublicKeyWithSignedMeterValue,
                   ValueGetter:      () => MeterPublicKeyWith,
                   ValueSetter:      (value, oldValue) => TryUpdateMeterValues(new JObject(new JProperty("publicKey", value ?? "")), out var error, out _)
                                                       ? OCPPv2_1.ValueSetterResponse.Accepted(MeterPublicKeyWith)
                                                       : OCPPv2_1.ValueSetterResponse.Rejected(MeterPublicKeyWith, "InvalidValue", error),
                   Attributes:       new OCPPv2_1.VariableAttribute(
                                         Mutability:  OCPPv2_1.MutabilityTypes.ReadWrite
                                     ),
                   Characteristics:  new OCPPv2_1.VariableCharacteristics(
                                         DataType:    OCPPv2_1.DataTypes.OptionList,
                                         ValuesList:  MeterValuesConfiguration.PublicKeyChoices
                                     ),
                   Description:      I18NString.Create("Whether the public key of the meter goes with a signed meter value: Never, OncePerTransaction or EveryMeterValue.")
               );

        /// <summary>
        /// FiscalMetering at an EVSE of OCPP 2.1, as the OCA paper has it: its
        /// PublicKey, read only - the key of the meter of the EVSE as the
        /// paper encodes it, the one its last signed session was signed with,
        /// and empty while it signed none.
        /// </summary>
        /// <param name="EVSEId">The EVSE.</param>
        private OCPPv2_1.ComponentConfig FiscalMetering21(Byte EVSEId)

            => new (
                   Name:             "FiscalMetering",
                   EVSE:             new OCPPv2_1.EVSE(OCPPv2_1.EVSE_Id.Parse(EVSEId)),
                   VariableConfigs:  [
                                         new OCPPv2_1.VariableConfig(
                                             Name:             "PublicKey",
                                             ValueGetter:      () => MeterPublicKeyOf(EVSEId) is String hex
                                                                         ? OCPPv1_6.OCAPublicKey.Encode(hex)
                                                                         : "",
                                             Attributes:       new OCPPv2_1.VariableAttribute(
                                                                   Mutability:  OCPPv2_1.MutabilityTypes.ReadOnly
                                                               ),
                                             Characteristics:  new OCPPv2_1.VariableCharacteristics(
                                                                   DataType:    OCPPv2_1.DataTypes.String
                                                               ),
                                             Description:      I18NString.Create("The public key of the meter of this EVSE, as the OCA paper \"Signed Meter Values in OCPP\" encodes it.")
                                         )
                                     ],
                   Description:      I18NString.Create("The meter of this EVSE that signs what a charge cost in energy.")
               );

        #endregion

        #region (private class) MeterValueKeys

        /// <summary>
        /// MeterValueSampleInterval and MeterValuesSampledData of OCPP 1.6, and
        /// how many measurands the latter takes; and of the OCA paper "Signed
        /// Meter Values in OCPP" (v1.0, 2025-02-10) PublicKeyWithSignedMeterValue
        /// and MeterPublicKey1, 2, ...: the public key of the meter of each
        /// EVSE, as the paper encodes it - the one its last signed session was
        /// signed with, and empty while it signed none.
        /// </summary>
        private sealed class MeterValueKeys(ChargingStation Station) : OCPPv1_6.CP.IConfigurationKeySource
        {

            private const String Interval    = OCPPv1_6.ConfigurationKey.Keys.MeterValueSampleInterval;
            private const String Measurands  = OCPPv1_6.ConfigurationKey.Keys.MeterValuesSampledData;
            private const String MaxLength   = OCPPv1_6.ConfigurationKey.Keys.MeterValuesSampledDataMaxLength;
            private const String KeyWith     = OCPPv1_6.ConfigurationKey.Keys.PublicKeyWithSignedMeterValue;
            private const String MeterKey    = OCPPv1_6.ConfigurationKey.Keys.MeterPublicKeyPrefix;

            public IEnumerable<String> Keys
                => [ Interval, Measurands, MaxLength, KeyWith, .. Station.EVSEs.Select(evse => MeterKey + evse.Id.ToString(CultureInfo.InvariantCulture)) ];

            public OCPPv1_6.ConfigurationKey? Get(String Key)

                => Key.ToLowerInvariant() switch {
                       var key when key == Interval.  ToLowerInvariant()  => new (Interval,   OCPPv1_6.AccessRights.ReadWrite, Station.MeterValuesInterval_s.ToString(CultureInfo.InvariantCulture)),
                       var key when key == Measurands.ToLowerInvariant()  => new (Measurands, OCPPv1_6.AccessRights.ReadWrite, String.Join(",", Station.MeterValuesMeasurands)),
                       var key when key == MaxLength. ToLowerInvariant()  => new (MaxLength,  OCPPv1_6.AccessRights.ReadOnly,  MeterValuesConfiguration.SupportedMeasurands.Count.ToString(CultureInfo.InvariantCulture)),
                       var key when key == KeyWith.   ToLowerInvariant()  => new (KeyWith,    OCPPv1_6.AccessRights.ReadWrite, Station.MeterPublicKeyWith),
                       var key when key.StartsWith(MeterKey.ToLowerInvariant(), StringComparison.Ordinal) &&
                                    Byte.TryParse(key[MeterKey.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var evseId) &&
                                    Station.EVSEs.Any(evse => evse.Id == evseId)
                                                                           => new (MeterKey + evseId.ToString(CultureInfo.InvariantCulture),
                                                                                   OCPPv1_6.AccessRights.ReadOnly,
                                                                                   Station.MeterPublicKeyOf(evseId) is String hex
                                                                                       ? OCPPv1_6.OCAPublicKey.Encode(hex)
                                                                                       : ""),
                       _                                                   => null
                   };

            public Task<OCPPv1_6.ConfigurationStatus?> ChangeAsync(String             Key,
                                                                   String             Value,
                                                                   String?            Sender,
                                                                   CancellationToken  CancellationToken = default)
            {

                OCPPv1_6.ConfigurationStatus? status;

                if (String.Equals(Key, Interval, StringComparison.OrdinalIgnoreCase))
                    status = Station.TryUpdateMeterValues(new JObject(new JProperty("interval", Value)), out _, out _)
                                 ? OCPPv1_6.ConfigurationStatus.Accepted
                                 : OCPPv1_6.ConfigurationStatus.Rejected;

                else if (String.Equals(Key, Measurands, StringComparison.OrdinalIgnoreCase))
                    status = Station.TryUpdateMeterValues(new JObject(new JProperty("measurands", Value)), out _, out _)
                                 ? OCPPv1_6.ConfigurationStatus.Accepted
                                 : OCPPv1_6.ConfigurationStatus.Rejected;

                else if (String.Equals(Key, KeyWith, StringComparison.OrdinalIgnoreCase))
                    status = Station.TryUpdateMeterValues(new JObject(new JProperty("publicKey", Value)), out _, out _)
                                 ? OCPPv1_6.ConfigurationStatus.Accepted
                                 : OCPPv1_6.ConfigurationStatus.Rejected;

                else if (String.Equals(Key, MaxLength, StringComparison.OrdinalIgnoreCase) ||
                         Key.StartsWith(MeterKey, StringComparison.OrdinalIgnoreCase) && Get(Key) is not null)
                    status = OCPPv1_6.ConfigurationStatus.Rejected;

                else
                    status = null;

                return Task.FromResult(status);

            }

        }

        #endregion

        #region (private class) SampledDataSource

        /// <summary>
        /// What SampledDataCtrlr of OCPP 2.1 reads and writes of this station:
        /// TxUpdatedInterval and TxUpdatedMeasurands; what the start and the
        /// end carry is the energy the meter counted, and nothing is sampled
        /// for the end.
        /// </summary>
        private sealed class SampledDataSource(ChargingStation Station) : OCPPv2_1.ISampledDataSource,
                                                                          OCPPv2_1.ISetVariablesSource
        {

            public IEnumerable<String>   Variables          => [ "TxStartedMeasurands", "TxUpdatedMeasurands", "TxEndedMeasurands", "TxUpdatedInterval", "TxEndedInterval" ];
            public IEnumerable<String>   WritableVariables  => [ "TxUpdatedMeasurands", "TxUpdatedInterval" ];
            public IEnumerable<String>?  Measurands         => MeterValuesConfiguration.SupportedMeasurands;

            public String? Value(String Variable)

                => Variable.ToLowerInvariant() switch {
                       "txstartedmeasurands"  => "Energy.Active.Import.Register",
                       "txendedmeasurands"    => "Energy.Active.Import.Register",
                       "txupdatedmeasurands"  => String.Join(",", Station.MeterValuesMeasurands),
                       "txupdatedinterval"    => Station.MeterValuesInterval_s.ToString(CultureInfo.InvariantCulture),
                       "txendedinterval"      => "0",
                       _                      => null
                   };

            public Task<IReadOnlyList<OCPPv2_1.SetVariableResult>> SetVariablesAsync(IReadOnlyList<OCPPv2_1.SetVariableEntry>  Entries,
                                                                                     OCPPv2_1.DataConsistencyModel             DataConsistencyModel,
                                                                                     CancellationToken                         CancellationToken)
            {

                var results = new OCPPv2_1.SetVariableResult[Entries.Count];

                OCPPv2_1.SetVariableResult Result(Int32 Index, OCPPv2_1.SetVariableStatus Status, OCPPv2_1.StatusInfo? Info = null)
                    => results[Index] = new (
                                            AttributeStatus:      Status,
                                            Component:            Entries[Index].Data.Component,
                                            Variable:             Entries[Index].Data.Variable,
                                            AttributeType:        Entries[Index].Variable.Attributes?.Type ?? OCPPv2_1.AttributeTypes.Actual,
                                            AttributeStatusInfo:  Info
                                        );

                // Every entry is checked before any is set: a request either
                // changes all it names of this setting, or none of it.
                var change   = new JObject();
                var refused  = false;

                for (var index = 0; index < Entries.Count; index++)
                {

                    var name  = Entries[index].Variable.Name;
                    var value = Entries[index].Data.AttributeValue ?? "";

                    if (!OCPPv2_1.SampledDataCtrlr.TryCheck(name, value, Measurands, out var refusal))
                    {
                        Result(index, OCPPv2_1.SetVariableStatus.Rejected, refusal);
                        refused = true;
                    }

                    else
                        change[String.Equals(name, "TxUpdatedInterval", StringComparison.OrdinalIgnoreCase) ? "interval" : "measurands"] = value;

                }

                if (!refused && !Station.TryUpdateMeterValues(change, out var error, out _))
                {
                    for (var index = 0; index < Entries.Count; index++)
                        Result(index, OCPPv2_1.SetVariableStatus.Rejected, new OCPPv2_1.StatusInfo("InvalidValue", error));
                    refused = true;
                }

                for (var index = 0; index < Entries.Count; index++)
                    if (results[index] is null)
                        Result(index, refused ? OCPPv2_1.SetVariableStatus.Rejected : OCPPv2_1.SetVariableStatus.Accepted,
                                      refused ? new OCPPv2_1.StatusInfo("InvalidValue", "Another variable of SampledDataCtrlr in this request was refused, so none was set.") : null);

                return Task.FromResult<IReadOnlyList<OCPPv2_1.SetVariableResult>>(results);

            }

        }

        #endregion

    }

}
