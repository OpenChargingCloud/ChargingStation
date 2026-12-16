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

using System.Diagnostics;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;
using CSMS = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A web payment the CSMS takes, as this station hears of it over OCPP
    /// 2.1: the EVSE is held while somebody pays, given free when the payment
    /// fails, and charged on as an AdHoc session of this station's own when
    /// the CSMS starts it - told back as a RemoteStart with the CSMS's id, and
    /// ended as a RemoteStop. Over OCPP 1.6 the same, with the notifications
    /// as DataTransfers of the vendor "cloud.charging.open", the connector as
    /// the EVSE, and the transaction by the id the CSMS gave it.
    /// </summary>
    [TestFixture]
    public class WebPaymentsOverOCPPTests
    {

        #region Data

        private const String  ACard          = "04A2B3C4D5E6F7";
        private const UInt64  RemoteStartId  = 4242;
        private const String  PaidToken      = "WP0011223344556677";

        private String            directory  = "";
        private ChargingStation?  station;
        private CSMS?             csms;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {

            directory  = TestStations.TemporaryDirectory("webpayments");
            csms       = new CSMS();

            var configuration = TestStations.Offline;

            configuration.Add(new JProperty("evses", new JArray(
                new JObject(
                    new JProperty("id",                 1),
                    new JProperty("connectors",         new JArray("sType2")),
                    new JProperty("maxPower_kW",        22.0),
                    new JProperty("operative",          true),
                    new JProperty("physicalReference",  "A")
                )
            )));

            configuration.Add(new JProperty("rfid", new JArray(
                new JObject(
                    new JProperty("id",       "reader"),
                    new JProperty("kind",     "GraphDefined.FakeRFID"),
                    new JProperty("evse",     1),
                    new JProperty("enabled",  true)
                )
            )));

            station = TestStations.New(directory, configuration);

        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            station  = null;
            csms     = null;

            TestStations.Remove(directory);

        }

        #endregion

        #region (private) Registered() / Ask(Action, Payload) / Within(Condition) / Sent(Action, Count) / EVSE

        private async Task Registered(String Version = "2.1")
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{csms!.Port}/cs001"), "CSMS", true, null, null,
                                                              out _, out var error, OCPPVersion: Version),
                        Is.True, error);

            station = await TestStations.Booted(station, directory);

            Assert.That(await Within(() => station!.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted"), Is.True,
                        "the station did not register");

        }

        /// <summary>
        /// Send the station a request, as the CSMS does, and answer what it
        /// answered with.
        /// </summary>
        private async Task<JObject> Ask(String Action, JObject Payload)
        {

            var id = Guid.NewGuid().ToString();

            await csms!.Ask(new JArray(2, id, Action, Payload).ToString(Formatting.None));

            var answer = await csms.Sent(message => message[0].Value<Int32>() is 3 or 4 &&
                                                    message[1].Value<String>() == id);

            Assert.That(answer, Is.Not.Null, $"the station did not answer a {Action}");
            Assert.That(answer![0].Value<Int32>(), Is.EqualTo(3), $"the station refused a {Action}: {answer.ToString(Formatting.None)}");

            return (JObject) answer[2];

        }

        private Task<JObject> PaymentStarted()

            => Ask("NotifyWebPaymentStarted", new JObject(
                       new JProperty("evseId",   1),
                       new JProperty("timeout",  120)
                   ));

        private Task<JObject> Start(UInt64?   EVSE    = 1,
                                    JObject?  Limit   = null)
        {

            var payload = new JObject(
                              new JProperty("remoteStartId",     RemoteStartId),
                              new JProperty("idToken",           new JObject(new JProperty("idToken", PaidToken), new JProperty("type", "Central"))),
                              new JProperty("transactionLimit",  Limit ?? new JObject(new JProperty("maxCost", 50)))
                          );

            if (EVSE is UInt64 evse)
                payload["evseId"] = evse;

            return Ask("RequestStartTransaction", payload);

        }

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > TalkingToTheCSMSTests.Patience)
                    return false;

                await Task.Delay(20);

            }

            return true;

        }

        private async Task<JObject[]> Sent(String Action, Int32 Count)
        {

            await Within(() => csms!.Requests(Action).Length >= Count);

            var sent = csms!.Requests(Action).Select(request => (JObject) request[3]).ToArray();

            Assert.That(sent, Has.Length.EqualTo(Count), $"the CSMS was not sent {Count} {Action}(s): {String.Join(", ", sent.Select(payload => payload.ToString(Formatting.None)))}");

            return sent;

        }

        /// <summary>
        /// The EVSE as the display shows it.
        /// </summary>
        private JObject EVSE
            => (JObject) station!.KioskJSON()["evses"]![0]!;

        #endregion


        #region APaidSession_IsAnAdHocSessionOfTheStation_StartedAndStoppedByTheCSMS()

        /// <summary>
        /// Somebody pays: the EVSE is held for them, and a card is turned away
        /// meanwhile. The CSMS starts the charge - a session of the station's
        /// own, AdHoc, its transaction told as a RemoteStart with the CSMS's
        /// id - and stops it again, told as a RemoteStop.
        /// </summary>
        [Test]
        public async Task APaidSession_IsAnAdHocSessionOfTheStation_StartedAndStoppedByTheCSMS()
        {

            await Registered();

            await PaymentStarted();

            Assert.Multiple(() => {
                Assert.That(EVSE["payment"]?.Type,  Is.EqualTo(JTokenType.Object), "the display does not say that somebody pays");
                Assert.That(EVSE["qrCode"]?.Type,   Is.Not.EqualTo(JTokenType.Object), "a code to pay with is shown to the next one");
            });

            var (card, refusal) = await station!.PresentToken("reader", null, ACard);
            Assert.That(card,     Is.Null, "a card started where somebody pays");
            Assert.That(refusal,  Does.Contain("paying"));

            var started = await Start();

            Assert.That(started.Value<String>("status"), Is.EqualTo("Accepted"), started.ToString(Formatting.None));

            var transaction = station.Transactions.RunningAt(1);

            Assert.Multiple(() => {
                Assert.That(transaction,                                  Is.Not.Null);
                Assert.That(started.Value<String>("transactionId"),      Is.EqualTo(transaction!.Id));
                Assert.That(transaction.Method,                           Is.EqualTo("AdHoc"));
                Assert.That(transaction.RemoteStartId,                    Is.EqualTo(RemoteStartId));
                Assert.That(EVSE["session"]?.Value<String>("method"),     Is.EqualTo("AdHoc"));
                Assert.That(EVSE["payment"]?.Type,                        Is.Not.EqualTo(JTokenType.Object), "the payment is still shown while it charges");
            });

            // Already charging: a second start is turned away.
            Assert.That((await Start()).Value<String>("status"), Is.EqualTo("Rejected"));

            var stopped = await Ask("RequestStopTransaction", new JObject(new JProperty("transactionId", transaction.Id)));
            Assert.That(stopped.Value<String>("status"), Is.EqualTo("Accepted"));

            Assert.That(EVSE["session"]?.Type, Is.Not.EqualTo(JTokenType.Object), "the session runs on");

            var events = await Sent("TransactionEvent", 2);

            Assert.Multiple(() => {

                Assert.That(events.Select(payload => payload.Value<String>("eventType")),                          Is.EqualTo(new[] { "Started", "Ended" }));
                Assert.That(events.Select(payload => payload.Value<String>("triggerReason")),                      Is.EqualTo(new[] { "RemoteStart", "RemoteStop" }));
                Assert.That(events.Select(payload => payload["transactionInfo"]?.Value<UInt64>("remoteStartId")),  Is.EqualTo(new[] { RemoteStartId, RemoteStartId }));

                Assert.That(events[0]["idToken"]?.Value<String>("idToken"),                   Is.EqualTo(PaidToken));
                Assert.That(events[0]["idToken"]?.Value<String>("type"),                      Is.EqualTo("Central"));
                Assert.That(events[1]["transactionInfo"]?.Value<String>("stoppedReason"),    Is.EqualTo("Remote"));

            });

            // Over: nothing more to stop.
            Assert.That((await Ask("RequestStopTransaction", new JObject(new JProperty("transactionId", transaction.Id)))).Value<String>("status"),
                        Is.EqualTo("Rejected"));

        }

        #endregion

        #region AFailedPayment_GivesTheEVSEFree()

        /// <summary>
        /// The payment came to nothing: the CSMS says so in a DataTransfer, and
        /// the EVSE is anybody's again.
        /// </summary>
        [Test]
        public async Task AFailedPayment_GivesTheEVSEFree()
        {

            await Registered();
            await PaymentStarted();

            var failed = await Ask("DataTransfer", new JObject(
                                       new JProperty("vendorId",   "cloud.charging.open"),
                                       new JProperty("messageId",  "NotifyWebPaymentFailed"),
                                       new JProperty("data",       new JObject(new JProperty("evseId", 1)))
                                   ));

            Assert.That(failed.Value<String>("status"),  Is.EqualTo("Accepted"), failed.ToString(Formatting.None));
            Assert.That(EVSE["payment"]?.Type,            Is.Not.EqualTo(JTokenType.Object));

            var (card, refusal) = await station!.PresentToken("reader", null, ACard);
            Assert.That(card, Is.Not.Null, refusal);

        }

        #endregion

        #region AStartWithoutAPayment_IsARemoteSession_AndOnlyWhereItCanBe()

        /// <summary>
        /// A start the CSMS sends without a payment before it is a Remote
        /// session - and one for no EVSE, or for one the station does not
        /// have, is turned away.
        /// </summary>
        [Test]
        public async Task AStartWithoutAPayment_IsARemoteSession_AndOnlyWhereItCanBe()
        {

            await Registered();

            Assert.That((await Start(EVSE: null)).Value<String>("status"),  Is.EqualTo("Rejected"));
            Assert.That((await Start(EVSE: 9)).   Value<String>("status"),  Is.EqualTo("Rejected"));
            Assert.That(station!.Transactions.All,                           Is.Empty);

            Assert.That((await Start()).Value<String>("status"),             Is.EqualTo("Accepted"));
            Assert.That(EVSE["session"]?.Value<String>("method"),            Is.EqualTo("Remote"));

        }

        #endregion


        #region TheEnergyOfTheCSMSsLimit_EndsTheCharge_AsEnergyLimitReached()

        /// <summary>
        /// The CSMS starts a charge limited to 2 Wh: once it took them, the
        /// station ends it, told as EnergyLimitReached. A cost in the same
        /// limit is not counted here: this station has no tariff.
        /// </summary>
        [Test]
        public async Task TheEnergyOfTheCSMSsLimit_EndsTheCharge_AsEnergyLimitReached()
        {

            await Registered();
            await PaymentStarted();

            var started = await Start(Limit: new JObject(
                                                 new JProperty("maxEnergy",  2),
                                                 new JProperty("maxCost",    50)
                                             ));

            Assert.That(started.Value<String>("status"), Is.EqualTo("Accepted"), started.ToString(Formatting.None));

            var events = await Sent("TransactionEvent", 2);

            Assert.Multiple(() => {
                Assert.That(events[1].Value<String>("eventType"),                          Is.EqualTo("Ended"));
                Assert.That(events[1].Value<String>("triggerReason"),                      Is.EqualTo("EnergyLimitReached"));
                Assert.That(events[1]["transactionInfo"]?.Value<String>("stoppedReason"),  Is.EqualTo("EnergyLimitReached"));
                Assert.That(EVSE["session"]?.Type,                                         Is.Not.EqualTo(JTokenType.Object), "the session runs on");
            });

        }

        #endregion

        #region TheTimeOfTheCSMSsLimit_EndsTheCharge_AsTimeLimitReached()

        /// <summary>
        /// The CSMS starts a charge limited to 2 seconds: then the station ends
        /// it, told as TimeLimitReached.
        /// </summary>
        [Test]
        public async Task TheTimeOfTheCSMSsLimit_EndsTheCharge_AsTimeLimitReached()
        {

            await Registered();

            var started = await Start(Limit: new JObject(new JProperty("maxTime", 2)));

            Assert.That(started.Value<String>("status"), Is.EqualTo("Accepted"), started.ToString(Formatting.None));

            var events = await Sent("TransactionEvent", 2);

            Assert.Multiple(() => {
                Assert.That(events[1].Value<String>("triggerReason"),                      Is.EqualTo("TimeLimitReached"));
                Assert.That(events[1]["transactionInfo"]?.Value<String>("stoppedReason"),  Is.EqualTo("TimeLimitReached"));
            });

        }

        #endregion

        #region ALimitInTheAnswerToATransactionEvent_IsKeptToFromThenOn()

        /// <summary>
        /// The CSMS raises the limit in its answer to a TransactionEvent, as
        /// OCPP 2.1 lets it: a charge started for 2 seconds runs on past them,
        /// held to the hour it was raised to.
        /// </summary>
        [Test]
        public async Task ALimitInTheAnswerToATransactionEvent_IsKeptToFromThenOn()
        {

            await Registered();

            csms!.TransactionLimit = new JObject(new JProperty("maxTime", 3600));

            var started = await Start(Limit: new JObject(new JProperty("maxTime", 2)));

            Assert.That(started.Value<String>("status"), Is.EqualTo("Accepted"), started.ToString(Formatting.None));

            Assert.That(await Within(() => station!.Log.Recent(500).Any(entry => entry.Message.Contains("holds the charge to 60 minutes from now on"))), Is.True,
                        "the station did not take the limit of the answer");

            await Task.Delay(TimeSpan.FromSeconds(4));

            Assert.Multiple(() => {
                Assert.That(station!.Transactions.RunningAt(1),  Is.Not.Null, "ended at the limit it started with");
                Assert.That(csms.Requests("TransactionEvent").Select(request => request[3]?.Value<String>("eventType")), Has.No.Member("Ended"));
            });

        }

        #endregion

        #region ATriggeredTransactionEvent_BringsTheRaisedLimitAtOnce()

        /// <summary>
        /// The CSMS raises a limit when it wants to, not only when the station
        /// happens to send: it asks for a TransactionEvent with a
        /// TriggerMessage, and its answer to that one raises the limit - before
        /// the charge ends at the one it started with. Asked where nothing
        /// charges, the station says no.
        /// </summary>
        [Test]
        public async Task ATriggeredTransactionEvent_BringsTheRaisedLimitAtOnce()
        {

            await Registered();

            var nothing = await Ask("TriggerMessage", new JObject(
                                        new JProperty("requestedMessage",  "TransactionEvent"),
                                        new JProperty("evse",              new JObject(new JProperty("id", 1)))
                                    ));

            Assert.That(nothing.Value<String>("status"), Is.EqualTo("Rejected"), nothing.ToString(Formatting.None));

            var started = await Start(Limit: new JObject(new JProperty("maxTime", 4)));

            Assert.That(started.Value<String>("status"), Is.EqualTo("Accepted"), started.ToString(Formatting.None));

            Assert.That(await Within(() => station!.Transactions.RunningAt(1) is not null), Is.True, "the charge did not start");

            csms!.TransactionLimit = new JObject(new JProperty("maxTime", 3600));

            var triggered = await Ask("TriggerMessage", new JObject(
                                          new JProperty("requestedMessage",  "TransactionEvent"),
                                          new JProperty("evse",              new JObject(new JProperty("id", 1)))
                                      ));

            Assert.That(triggered.Value<String>("status"), Is.EqualTo("Accepted"), triggered.ToString(Formatting.None));

            Assert.That(await Within(() => csms.Requests("TransactionEvent").Any(request => request[3]?.Value<String>("triggerReason") == "Trigger")), Is.True,
                        "no TransactionEvent was sent for the TriggerMessage");

            Assert.That(await Within(() => station!.Log.Recent(500).Any(entry => entry.Message.Contains("holds the charge to 60 minutes from now on"))), Is.True,
                        "the station did not take the limit of the answer");

            await Task.Delay(TimeSpan.FromSeconds(5));

            Assert.Multiple(() => {
                Assert.That(station!.Transactions.RunningAt(1),  Is.Not.Null, "ended at the limit it started with");
                Assert.That(csms.Requests("TransactionEvent").Select(request => request[3]?.Value<String>("eventType")), Has.No.Member("Ended"));
            });

        }

        #endregion


        #region (private) WebPayment16(MessageId, Data)

        /// <summary>
        /// A DataTransfer of the CSMS's vendor over OCPP 1.6.
        /// </summary>
        private Task<JObject> WebPayment16(String MessageId, JObject Data)

            => Ask("DataTransfer", new JObject(
                       new JProperty("vendorId",   "cloud.charging.open"),
                       new JProperty("messageId",  MessageId),
                       new JProperty("data",       Data)
                   ));

        #endregion

        #region APaidSession_OverOCPP16_IsStartedAndStoppedAsOverOCPP21()

        /// <summary>
        /// Over OCPP 1.6: the connector is held while somebody pays, the
        /// RemoteStartTransaction with the session's token starts an AdHoc
        /// session told as a StartTransaction with that token, and the
        /// RemoteStopTransaction of the id the CSMS gave it ends it.
        /// </summary>
        [Test]
        public async Task APaidSession_OverOCPP16_IsStartedAndStoppedAsOverOCPP21()
        {

            await Registered("1.6");

            var told = await WebPayment16("NotifyWebPaymentStarted", new JObject(
                                              new JProperty("connectorId",  1),
                                              new JProperty("timeout",      120)
                                          ));

            Assert.That(told.Value<String>("status"),  Is.EqualTo("Accepted"), told.ToString(Formatting.None));
            Assert.That(EVSE["payment"]?.Type,          Is.EqualTo(JTokenType.Object), "the display does not say that somebody pays");

            var (card, refusal) = await station!.PresentToken("reader", null, ACard);
            Assert.That(card,     Is.Null, "a card started where somebody pays");
            Assert.That(refusal,  Does.Contain("paying"));

            var started = await Ask("RemoteStartTransaction", new JObject(
                                        new JProperty("connectorId",  1),
                                        new JProperty("idTag",        PaidToken)
                                    ));

            Assert.That(started.Value<String>("status"), Is.EqualTo("Accepted"), started.ToString(Formatting.None));

            var transaction = station.Transactions.RunningAt(1);

            Assert.Multiple(() => {
                Assert.That(transaction,                                  Is.Not.Null);
                Assert.That(transaction!.Method,                          Is.EqualTo("AdHoc"));
                Assert.That(EVSE["session"]?.Value<String>("method"),     Is.EqualTo("AdHoc"));
            });

            var start = (await Sent("StartTransaction", 1))[0];

            Assert.Multiple(() => {
                Assert.That(start.Value<Int32>("connectorId"),  Is.EqualTo(1));
                Assert.That(start.Value<String>("idTag"),       Is.EqualTo(PaidToken));
            });

            // The CSMS gave it the id 4711, and stops it by that.
            Assert.That(await Within(() => station.Transactions.RunningAt(1)?.Peers.Values.Any(peer => peer.TransactionId16 == 4711) == true), Is.True,
                        "the station never kept the id the CSMS gave the transaction");

            Assert.That((await Ask("RemoteStopTransaction", new JObject(new JProperty("transactionId", 4712)))).Value<String>("status"),
                        Is.EqualTo("Rejected"));

            var stopped = await Ask("RemoteStopTransaction", new JObject(new JProperty("transactionId", 4711)));
            Assert.That(stopped.Value<String>("status"), Is.EqualTo("Accepted"));

            Assert.That(EVSE["session"]?.Type, Is.Not.EqualTo(JTokenType.Object), "the session runs on");

            var stop = (await Sent("StopTransaction", 1))[0];

            Assert.Multiple(() => {
                Assert.That(stop.Value<Int32>("transactionId"),  Is.EqualTo(4711));
                Assert.That(stop.Value<String>("reason"),        Is.EqualTo("Remote"));
            });

        }

        #endregion

        #region AStop_OverOCPP16_RightBehindTheAnswerToTheStart_StopsIt()

        /// <summary>
        /// Over OCPP 1.6: a CSMS may stop a transaction as soon as it answered
        /// its StartTransaction - and the RemoteStopTransaction may be taken
        /// up before the station has taken in that answer and knows the id it
        /// gave. The station waits for that answer, and stops it.
        /// </summary>
        [Test]
        public async Task AStop_OverOCPP16_RightBehindTheAnswerToTheStart_StopsIt()
        {

            await Registered("1.6");

            var stopId = Guid.NewGuid().ToString();

            csms!.AfterTheStartIsAnswered = new JArray(2, stopId, "RemoteStopTransaction",
                                                 new JObject(new JProperty("transactionId", 4711))
                                             ).ToString(Formatting.None);

            await WebPayment16("NotifyWebPaymentStarted", new JObject(
                                   new JProperty("connectorId",  1),
                                   new JProperty("timeout",      120)
                               ));

            var started = await Ask("RemoteStartTransaction", new JObject(
                                        new JProperty("connectorId",  1),
                                        new JProperty("idTag",        PaidToken)
                                    ));

            Assert.That(started.Value<String>("status"), Is.EqualTo("Accepted"), started.ToString(Formatting.None));

            var stopped = await csms.Sent(message => message[0].Value<Int32>() is 3 or 4 &&
                                                     message[1].Value<String>() == stopId);

            Assert.That(stopped,                               Is.Not.Null, "the station did not answer the RemoteStopTransaction");
            Assert.That(stopped![2]?["status"]?.Value<String>(), Is.EqualTo("Accepted"), stopped.ToString(Formatting.None));

            Assert.That(await Within(() => station!.Transactions.RunningAt(1) is null), Is.True, "the transaction runs on");

            var stop = (await Sent("StopTransaction", 1))[0];

            Assert.Multiple(() => {
                Assert.That(stop.Value<Int32>("transactionId"),  Is.EqualTo(4711));
                Assert.That(stop.Value<String>("reason"),        Is.EqualTo("Remote"));
            });

        }

        #endregion

        #region (private) DefaultTariff(Id, Energy, ...) / SetDefaultTariff(EVSEId, Tariff)

        /// <summary>
        /// An ad hoc tariff as the CSMS gives it: net, with its VAT beside it.
        /// </summary>
        private static OCPPv2_1.Tariff DefaultTariff(String                      Id,
                                                     OCPPv2_1.TariffEnergy?      Energy        = null,
                                                     OCPPv2_1.TariffTime?        ChargingTime  = null,
                                                     OCPPv2_1.TariffTime?        IdleTime      = null,
                                                     OCPPv2_1.TariffFixed?       FixedFee      = null,
                                                     DateTimeOffset?             ValidTo       = null,
                                                     OCPPv2_1.Price?             MinCost       = null,
                                                     OCPPv2_1.Price?             MaxCost       = null)

            => new (
                   Id:            OCPPv2_1.Tariff_Id.Parse(Id),
                   Currency:      Currency.EUR,
                   Description:   new OCPPv2_1.MessageContents([
                                      new OCPPv2_1.MessageContent("Ad hoc",  OCPPv2_1.Language_Id.Parse("en")),
                                      new OCPPv2_1.MessageContent("Ad hoc",  OCPPv2_1.Language_Id.Parse("de"))
                                  ]),
                   ValidTo:       ValidTo,
                   MinCost:       MinCost,
                   MaxCost:       MaxCost,
                   FixedFee:      FixedFee,
                   Energy:        Energy,
                   ChargingTime:  ChargingTime,
                   IdleTime:      IdleTime
               );

        private async Task<String?> SetDefaultTariff(Int32 EVSEId, OCPPv2_1.Tariff Tariff)

            => (await Ask("SetDefaultTariff", new JObject(
                              new JProperty("evseId",  EVSEId),
                              new JProperty("tariff",  Tariff.ToJSON())
                          ))).Value<String>("status");

        /// <summary>
        /// ClearTariffs, as the CSMS sends it: what it answered of each tariff.
        /// </summary>
        private async Task<(String? Tariff, String? Status)[]> ClearTariffs(Int32? EVSEId, params String[] TariffIds)
        {

            var payload = new JObject();

            if (TariffIds.Length > 0)
                payload["tariffIds"] = new JArray(TariffIds);

            if (EVSEId is Int32 evse)
                payload["evseId"] = evse;

            return (await Ask("ClearTariffs", payload))["clearTariffsResult"]!.
                       Select(result => (result.Value<String>("tariffId"), result.Value<String>("status"))).
                       ToArray();

        }

        /// <summary>
        /// GetTariffs, as the CSMS sends it, in a line: its status, and each
        /// tariff kept with the EVSEs it is in force at - "Accepted: A [1], B []".
        /// </summary>
        private async Task<String> GetTariffs(Int32 EVSEId)
        {

            var answer = await Ask("GetTariffs", new JObject(new JProperty("evseId", EVSEId)));

            return $"{answer.Value<String>("status")}: " +
                   String.Join(", ", (answer["tariffAssignments"] as JArray ?? []).
                                         Select(assignment => $"{assignment.Value<String>("tariffId")} [{String.Join(", ", (assignment["evseIds"] as JArray ?? []).Values<Int32>())}]"));

        }

        #endregion

        #region ADefaultTariff_IsShownOnTheDisplay_WithItsTaxes()

        /// <summary>
        /// The tariff a CSMS gives an EVSE with SetDefaultTariff is on the
        /// display at that EVSE: the prices with their VAT, time per minute,
        /// and whether another may come to apply during the charge.
        /// </summary>
        [Test]
        public async Task ADefaultTariff_IsShownOnTheDisplay_WithItsTaxes()
        {

            await Registered();

            Assert.That(EVSE["tariff"]?.Type, Is.Not.EqualTo(JTokenType.Object), "a price before any was given");

            var vat    = new[] { OCPPv2_1.TaxRate.VAT(19) };

            var status = await SetDefaultTariff(1, DefaultTariff(
                                                       "ADHOC@1765000000",
                                                       Energy:        new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(0.411765M) ], vat),
                                                       ChargingTime:  new OCPPv2_1.TariffTime  ([ new OCPPv2_1.TariffTimePrice  (0.042017M) ], vat),
                                                       // Free for an hour after the charge, then a fee.
                                                       IdleTime:      new OCPPv2_1.TariffTime  ([ new OCPPv2_1.TariffTimePrice  (0M,    Conditions: new OCPPv2_1.TariffConditions(MaxIdleTime: TimeSpan.FromHours(1))),
                                                                                                  new OCPPv2_1.TariffTimePrice  (0.1M,  Conditions: new OCPPv2_1.TariffConditions(MinIdleTime: TimeSpan.FromHours(1))) ], vat)
                                                   ));

            Assert.That(status, Is.EqualTo("Accepted"));

            var tariff = EVSE["tariff"] as JObject;

            Assert.That(tariff, Is.Not.Null, EVSE.ToString(Formatting.None));

            Assert.Multiple(() => {
                Assert.That(tariff!.Value<String>("id"),                       Is.EqualTo("ADHOC@1765000000"));
                Assert.That(tariff.Value<String>("currency"),                  Is.EqualTo("EUR"));
                Assert.That(tariff.Value<String>("description"),               Is.EqualTo("Ad hoc"));
                Assert.That(tariff["energy"]!.Value<Decimal>("gross"),         Is.EqualTo(0.49m));
                Assert.That(tariff["energy"]!["vat"]!.Values<Decimal>(),       Is.EqualTo(new[] { 19m }));
                Assert.That(tariff["energy"]!.Value<Boolean>("conditional"),   Is.False);
                Assert.That(tariff["chargingTime"]!.Value<Decimal>("gross"),   Is.EqualTo(0.05m));
                Assert.That(tariff["idleTime"]!.Value<Decimal>("gross"),       Is.EqualTo(0m));
                Assert.That(tariff["idleTime"]!.Value<Boolean>("conditional"), Is.True, "the fee after an hour is not said");
                Assert.That(tariff["fixedFee"]?.Type,                          Is.Not.EqualTo(JTokenType.Object));
            });

        }

        #endregion

        #region WhatTheStationDoesNotHave_OrAnotherUnderTheSameId_IsRefused()

        /// <summary>
        /// A tariff for an EVSE the station does not have is refused, and so
        /// is another tariff under an id it keeps; the same one again is taken.
        /// The tariff of EVSE 0 is that of every EVSE, and takes the place of
        /// those given to single ones.
        /// </summary>
        [Test]
        public async Task WhatTheStationDoesNotHave_OrAnotherUnderTheSameId_IsRefused()
        {

            await Registered();

            OCPPv2_1.Tariff ofEnergy(String Id, Decimal Price)
                => DefaultTariff(Id, Energy: new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(Price) ]));

            var unknown  = await SetDefaultTariff(7, ofEnergy("A@1", 0.40m));
            var given    = await SetDefaultTariff(1, ofEnergy("A@1", 0.40m));
            var again    = await SetDefaultTariff(1, ofEnergy("A@1", 0.40m));
            var other    = await SetDefaultTariff(1, ofEnergy("A@1", 0.45m));

            Assert.Multiple(() => {
                Assert.That(unknown,  Is.EqualTo("Rejected"));
                Assert.That(given,    Is.EqualTo("Accepted"));
                Assert.That(again,    Is.EqualTo("Accepted"));
                Assert.That(other,    Is.EqualTo("DuplicateTariffId"));
            });

            Assert.That(EVSE["tariff"]!["energy"]!.Value<Decimal>("gross"), Is.EqualTo(0.40m));

            Assert.That(await SetDefaultTariff(0, ofEnergy("B@2", 0.39m)), Is.EqualTo("Accepted"));

            Assert.Multiple(() => {
                Assert.That(EVSE["tariff"]!.Value<String>("id"),                 Is.EqualTo("B@2"));
                Assert.That(EVSE["tariff"]!["energy"]!.Value<Decimal>("gross"),  Is.EqualTo(0.39m));
                Assert.That(EVSE["tariff"]!["energy"]!["vat"]!.Values<Decimal>(), Is.Empty, "a VAT where the CSMS gave none");
            });

        }

        #endregion

        #region APriceOfAnotherDay_AndATariffThatEnded_AreNotShown()

        /// <summary>
        /// Of the prices of a dimension, the first whose conditions hold now;
        /// a tariff that ended shows no price at all.
        /// </summary>
        [Test]
        public async Task APriceOfAnotherDay_AndATariffThatEnded_AreNotShown()
        {

            await Registered();

            var later = new OCPPv2_1.TariffConditions(ValidFrom: new DateOnly(2099, 1, 1));

            Assert.That(await SetDefaultTariff(1, DefaultTariff("C@3", Energy: new OCPPv2_1.TariffEnergy([
                                                                                   new OCPPv2_1.TariffEnergyPrice(0.50m, Conditions: later),
                                                                                   new OCPPv2_1.TariffEnergyPrice(0.30m)
                                                                               ]))),
                        Is.EqualTo("Accepted"));

            Assert.That(EVSE["tariff"]!["energy"]!.Value<Decimal>("gross"), Is.EqualTo(0.30m));

            Assert.That(await SetDefaultTariff(1, DefaultTariff("D@4",
                                                                Energy:   new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(0.30m) ]),
                                                                ValidTo:  DateTimeOffset.UtcNow.AddDays(-1))),
                        Is.EqualTo("Accepted"));

            Assert.That(EVSE["tariff"]?.Type, Is.Not.EqualTo(JTokenType.Object), "the price of a tariff that ended");

        }

        #endregion

        #region ATariffTakenAway_IsNoLongerShown_AndTheStationSaysWhatItKeeps()

        /// <summary>
        /// GetTariffs says which tariffs the station keeps, and where each is
        /// in force; ClearTariffs takes those of one EVSE, those it names or
        /// all away, and the display then shows the price still in force -
        /// or none.
        /// </summary>
        [Test]
        public async Task ATariffTakenAway_IsNoLongerShown_AndTheStationSaysWhatItKeeps()
        {

            await Registered();

            OCPPv2_1.Tariff ofEnergy(String Id, Decimal Price)
                => DefaultTariff(Id, Energy: new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(Price) ]));

            Assert.That(await GetTariffs(0), Is.EqualTo("NoTariff: "));

            // Of every EVSE, and one of EVSE 1 in its place there.
            Assert.That(await SetDefaultTariff(0, ofEnergy("ALL@1", 0.39m)), Is.EqualTo("Accepted"));
            Assert.That(await SetDefaultTariff(1, ofEnergy("ONE@1", 0.45m)), Is.EqualTo("Accepted"));

            var all     = await GetTariffs(0);
            var ofOne   = await GetTariffs(1);
            var unknown = await Ask("GetTariffs", new JObject(new JProperty("evseId", 7)));

            Assert.Multiple(() => {
                Assert.That(all,   Is.EqualTo("Accepted: ALL@1 [], ONE@1 [1]"));
                Assert.That(ofOne, Is.EqualTo("Accepted: ONE@1 [1]"));
                Assert.That(unknown.Value<String>("status"), Is.EqualTo("Rejected"), "the tariffs of an EVSE the station does not have");
            });

            // Those of EVSE 1: the tariff of every EVSE is shown again.
            var ofEVSE1   = await ClearTariffs(1);
            var ofEVSE7   = await ClearTariffs(7);

            Assert.Multiple(() => {
                Assert.That(ofEVSE1,                             Is.EqualTo(new (String?, String?)[] { ("ONE@1", "Accepted") }));
                Assert.That(ofEVSE7.Select(result => result.Status), Is.EqualTo(new[] { "Rejected" }), "the tariffs of an EVSE the station does not have");
                Assert.That(EVSE["tariff"]!.Value<String>("id"), Is.EqualTo("ALL@1"));
            });

            // By name: one kept, one not.
            var named = await ClearTariffs(null, "ALL@1", "NONE@0");

            Assert.Multiple(() => {
                Assert.That(named,                 Is.EqualTo(new (String?, String?)[] { ("ALL@1", "Accepted"), ("NONE@0", "NoTariff") }));
                Assert.That(EVSE["tariff"]?.Type,  Is.Not.EqualTo(JTokenType.Object), "the price of a tariff taken away");
            });

            // All of them, and then none are left.
            Assert.That(await SetDefaultTariff(1, ofEnergy("ONE@2", 0.45m)), Is.EqualTo("Accepted"));

            var everything = await ClearTariffs(null);
            var nothing    = await ClearTariffs(null);

            Assert.Multiple(() => {
                Assert.That(everything,            Is.EqualTo(new (String?, String?)[] { ("ONE@2", "Accepted") }));
                Assert.That(nothing,               Is.EqualTo(new (String?, String?)[] { (null, "NoTariff") }));
                Assert.That(EVSE["tariff"]?.Type,  Is.Not.EqualTo(JTokenType.Object));
            });

            // An id taken away is free again for another tariff.
            Assert.That(await SetDefaultTariff(1, ofEnergy("ONE@1", 0.50m)), Is.EqualTo("Accepted"));
            Assert.That(EVSE["tariff"]!["energy"]!.Value<Decimal>("gross"), Is.EqualTo(0.50m));

        }

        #endregion

        #region TheLeastAndTheMostACharge_Costs_AreShownGross()

        /// <summary>
        /// MinCost and MaxCost of a tariff are on the display, gross: as the
        /// CSMS gave them with their taxes, or else without them, with them.
        /// </summary>
        [Test]
        public async Task TheLeastAndTheMostACharge_Costs_AreShownGross()
        {

            await Registered();

            Assert.That(await SetDefaultTariff(1, DefaultTariff("E@5",
                                                                Energy:   new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(0.40m) ]),
                                                                MinCost:  new OCPPv2_1.Price(1.680672m, null, [ OCPPv2_1.TaxRate.VAT(19) ]),
                                                                MaxCost:  new OCPPv2_1.Price(null, 50m))),
                        Is.EqualTo("Accepted"));

            var tariff = (JObject) EVSE["tariff"]!;

            Assert.Multiple(() => {
                Assert.That(tariff.Value<Decimal>("minCost"),  Is.EqualTo(2.00m));
                Assert.That(tariff.Value<Decimal>("maxCost"),  Is.EqualTo(50m));
            });

            Assert.That(await SetDefaultTariff(1, DefaultTariff("F@6",
                                                                Energy:   new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(0.40m) ])))
                        , Is.EqualTo("Accepted"));

            Assert.Multiple(() => {
                Assert.That(EVSE["tariff"]!["minCost"]?.Type,  Is.EqualTo(JTokenType.Null), "a least where the tariff has none");
                Assert.That(EVSE["tariff"]!["maxCost"]?.Type,  Is.EqualTo(JTokenType.Null), "a most where the tariff has none");
            });

        }

        #endregion

        #region AFailedPayment_OverOCPP16_GivesTheConnectorFree()

        /// <summary>
        /// Over OCPP 1.6: NotifyWebPaymentFailed gives the connector free; a
        /// message of the vendor the station does not know is said so.
        /// </summary>
        [Test]
        public async Task AFailedPayment_OverOCPP16_GivesTheConnectorFree()
        {

            await Registered("1.6");

            await WebPayment16("NotifyWebPaymentStarted", new JObject(new JProperty("connectorId", 1), new JProperty("timeout", 120)));

            var failed = await WebPayment16("NotifyWebPaymentFailed", new JObject(
                                                new JProperty("connectorId",   1),
                                                new JProperty("errorMessage",  new JObject(new JProperty("en", "declined")))
                                            ));

            Assert.That(failed.Value<String>("status"),  Is.EqualTo("Accepted"), failed.ToString(Formatting.None));
            Assert.That(EVSE["payment"]?.Type,            Is.Not.EqualTo(JTokenType.Object));

            var (card, refusal) = await station!.PresentToken("reader", null, ACard);
            Assert.That(card, Is.Not.Null, refusal);

            Assert.That((await WebPayment16("NotifyWebPaymentSomethingElse", new JObject(new JProperty("connectorId", 1)))).Value<String>("status"),
                        Is.EqualTo("UnknownMessageId"));

            Assert.That((await WebPayment16("NotifyWebPaymentStarted", new JObject(new JProperty("connectorId", 9)))).Value<String>("status"),
                        Is.EqualTo("Rejected"));

        }

        #endregion

    }

}
