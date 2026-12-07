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

        private Task<JObject> Start(UInt64? EVSE = 1)
        {

            var payload = new JObject(
                              new JProperty("remoteStartId",     RemoteStartId),
                              new JProperty("idToken",           new JObject(new JProperty("idToken", PaidToken), new JProperty("type", "Central"))),
                              new JProperty("transactionLimit",  new JObject(new JProperty("maxCost", 50)))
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
