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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using cloud.charging.open.ChargingStation.Transactions;

using CSMS = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A session is a transaction the back end is told of: a TransactionEvent
    /// Started and Ended in OCPP 2.1, a StartTransaction and a StopTransaction
    /// in OCPP 1.6 - owned by the primary, counted per back end, kept on disk
    /// (Node-Connections-Concept.md 3.6.10, round T1).
    /// </summary>
    /// <remarks>
    /// The station told its back end nothing of a session: it asked about the
    /// card, and that was all. The stand-in CSMS of TalkingToTheCSMSTests is at
    /// the other end, and gives an OCPP 1.6 transaction the id 4711.
    /// </remarks>
    [TestFixture]
    public class TransactionsTests
    {

        #region Data

        private const String  ACard  = "04A2B3C4D5E6F7";

        private String            directory  = "";
        private ChargingStation?  station;
        private CSMS?             csms;
        private String            connection = "";

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {

            directory  = TestStations.TemporaryDirectory("transactions");
            csms       = new CSMS();
            station    = AStation();

        }

        /// <summary>
        /// A station with one outlet and a reader - whose operator lets a card
        /// start where the back end cannot be asked, where that is given.
        /// </summary>
        private ChargingStation AStation(String? OfflineCards = null)
        {

            var configuration = TestStations.Offline;

            if (OfflineCards is not null)
                configuration.Add(new JProperty("operator", new JObject(new JProperty("offlineCards", OfflineCards))));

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

            return TestStations.New(directory, configuration);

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

        #region (private) Connected(Version) / Registered(Version) / Within(Condition) / Sent(Action, Count) / Owner

        /// <summary>
        /// The station connected to the CSMS over the given version of OCPP.
        /// </summary>
        private async Task Connected(String Version)
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{csms!.Port}/cs001"), "CSMS", true, null, null,
                                                              out var id, out var error, OCPPVersion: Version),
                        Is.True, error);

            connection = id!;

            var started = station = await TestStations.Booted(station, directory);

            Assert.That(await Within(() => started.OutboundConnections[id!].StartsWith("Connected", StringComparison.Ordinal)), Is.True,
                        $"the station did not get connected to begin with: {started.OutboundConnections[id!]}");

        }

        /// <summary>
        /// The station connected to the CSMS over the given version of OCPP, and
        /// accepted by it.
        /// </summary>
        private async Task Registered(String Version)
        {

            await Connected(Version);

            Assert.That(await Within(() => station!.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted"), Is.True,
                        "the station did not register");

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

        /// <summary>
        /// The payloads of the requests of the given action the CSMS was sent,
        /// once there are as many as given.
        /// </summary>
        private async Task<JObject[]> Sent(String Action, Int32 Count)
        {

            await Within(() => csms!.Requests(Action).Length >= Count);

            var sent = csms!.Requests(Action).Select(request => (JObject) request[3]).ToArray();

            Assert.That(sent, Has.Length.EqualTo(Count), $"the CSMS was not sent {Count} {Action}(s): {String.Join(", ", sent.Select(payload => payload.ToString(Newtonsoft.Json.Formatting.None)))}");

            return sent;

        }

        /// <summary>
        /// The peer of the connection to the CSMS.
        /// </summary>
        private String Owner
            => station!.Connections.PeerOf(connection)?.Id ?? connection;

        #endregion


        #region ACardSession_IsATransaction_StartedAndEnded_ForItsOwner(Version)

        /// <summary>
        /// A card starts a session, and the CSMS is told of a transaction; the
        /// same card ends it, and the CSMS is told of its end - in the version
        /// it speaks, under one id, with the seqNo counted for it, and with the
        /// transactionId it gave in OCPP 1.6.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ACardSession_IsATransaction_StartedAndEnded_ForItsOwner(String Version)
        {

            await Registered(Version);

            var (started, startError) = await station!.PresentToken("reader", null, ACard);
            Assert.That(started, Is.Not.Null, startError);

            var id = station.Transactions.All.Single().Id;

            // What the CSMS answered is kept once its answer is in - looked at
            // before the end, after which the transaction is let go of.
            Assert.That(await Within(() => station.Transactions.Of(id)?.PeerOf(Owner).TokenStatus is not null), Is.True,
                        "what the CSMS answered of the token was not kept");

            var transaction = station.Transactions.Of(id)!;

            var (stopped, stopError) = await station.PresentToken("reader", null, ACard);
            Assert.That(stopped, Is.Not.Null, stopError);

            // Its end taken by the CSMS, nothing more is told of it: it is let
            // go of, in memory and on disk.
            Assert.That(await Within(() => station.Transactions.Of(id) is null), Is.True,
                        "the transaction was kept after its end was told: " + String.Join(", ", station.Transactions.All.Select(kept => kept.ToJSON().ToString(Newtonsoft.Json.Formatting.None))));

            Assert.That(File.ReadAllText(Path.Combine(directory, TransactionStore.DefaultFileName)), Does.Not.Contain(id),
                        "the transaction is still on disk after its end was told");

            if (Version == "2.1")
            {

                var events = await Sent("TransactionEvent", 2);

                Assert.Multiple(() => {

                    Assert.That(events.Select(payload => payload.Value<String>("eventType")),                         Is.EqualTo(new[] { "Started", "Ended" }));
                    Assert.That(events.Select(payload => payload.Value<Int32>("seqNo")),                              Is.EqualTo(new[] { 0, 1 }));
                    Assert.That(events.Select(payload => payload["transactionInfo"]?.Value<String>("transactionId")), Is.EqualTo(new[] { transaction.Id, transaction.Id }));
                    Assert.That(events.Select(payload => payload.Value<String>("triggerReason")),                     Is.EqualTo(new[] { "Authorized", "StopAuthorized" }));

                    Assert.That(events[0]["idToken"]?.Value<String>("idToken"),                                        Is.EqualTo(ACard));
                    Assert.That(events[0]["idToken"]?.Value<String>("type"),                                           Is.EqualTo("ISO14443"));
                    Assert.That(events[0]["evse"]?.   Value<Int32>("id"),                                              Is.EqualTo(1));
                    Assert.That(events[0]["evse"]?.   Value<Int32>("connectorId"),                                     Is.EqualTo(1));
                    Assert.That(events[1]["transactionInfo"]?.Value<String>("stoppedReason"),                         Is.EqualTo("Local"));

                    Assert.That(transaction.PeerOf(Owner).NextSeqNo,                                                  Is.EqualTo(1), "the seqNo counted after the start");
                    Assert.That(transaction.PeerOf(Owner).TokenStatus,                                                Is.EqualTo("Accepted"));

                });

            }

            else
            {

                var start = (await Sent("StartTransaction", 1)).Single();
                var stop  = (await Sent("StopTransaction",  1)).Single();

                Assert.Multiple(() => {

                    Assert.That(start.Value<Int32> ("connectorId"),            Is.EqualTo(1));
                    Assert.That(start.Value<String>("idTag"),                  Is.EqualTo(ACard));
                    Assert.That(start.Value<Int32> ("meterStart"),             Is.Zero, "a station that reads no meter says 0 Wh");

                    Assert.That(stop. Value<Int32> ("transactionId"),          Is.EqualTo(4711), "the stop does not name the id the CSMS gave");
                    Assert.That(stop. Value<String>("reason"),                 Is.EqualTo("Local"));
                    Assert.That(stop. Value<String>("idTag"),                  Is.EqualTo(ACard));

                    Assert.That(transaction.PeerOf(Owner).TransactionId16,     Is.EqualTo(4711UL));
                    Assert.That(transaction.PeerOf(Owner).TokenStatus,         Is.EqualTo("Accepted"));

                });

            }

            Assert.Multiple(() => {
                Assert.That(transaction.Owner,       Is.EqualTo(Owner));
                Assert.That(File.Exists(Path.Combine(directory, TransactionStore.DefaultFileName)), Is.True, "the transactions are not on disk");
            });

        }

        #endregion

        #region AStart_WaitsUntilTheBackEndAcceptedTheStation(Version)

        /// <summary>
        /// A transaction that began while the back end had not accepted the
        /// station - a card its operator lets start then - is told once it did:
        /// it waited in the queue, as OCPP has it.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AStart_WaitsUntilTheBackEndAcceptedTheStation(String Version)
        {

            await station!.DisposeAsync();

            station = AStation(OfflineCards: "allow");

            csms!.BootStatus   = "Pending";
            csms.BootInterval  = 1;

            await Connected(Version);

            Assert.That(await Within(() => csms.Requests("BootNotification").Length > 0), Is.True, "the station did not ask to be registered");

            var (started, startError) = await station!.PresentToken("reader", null, ACard);
            Assert.That(started, Is.Not.Null, startError);

            var action = Version == "2.1" ? "TransactionEvent" : "StartTransaction";

            Assert.That(await Within(() => station.Transactions.All.Count == 1), Is.True, "the session is no transaction");

            await Task.Delay(TimeSpan.FromSeconds(1.5));

            Assert.That(csms.Requests(action), Is.Empty, "the station told a back end that had not accepted it of a transaction");

            csms.BootStatus = "Accepted";

            var told = await Sent(action, 1);

            var received = csms.Received.Where(message => message[0].Value<Int32>() == 2).Select(message => message[2].Value<String>()).ToList();

            Assert.Multiple(() => {
                Assert.That(received.IndexOf(action), Is.GreaterThan(received.LastIndexOf("BootNotification")), "the transaction was told before the station was accepted");
                Assert.That(Version == "2.1" ? told[0].Value<String>("eventType") : told[0].Value<String>("idTag"),
                            Is.EqualTo(Version == "2.1" ? "Started" : ACard));
            });

        }

        #endregion

        #region ATransactionRunningWhenTheStationStopped_EndsAsAPowerLoss_ToItsOwner_WithWhatWasCounted(Version)

        /// <summary>
        /// The station stops while a transaction runs, and starts again: the
        /// transaction is over, as a power loss, and its owner is told - with
        /// the seqNo that follows the one it had, and the transactionId it gave
        /// in OCPP 1.6, both kept on disk.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ATransactionRunningWhenTheStationStopped_EndsAsAPowerLoss_ToItsOwner_WithWhatWasCounted(String Version)
        {

            await Registered(Version);

            var (started, startError) = await station!.PresentToken("reader", null, ACard);
            Assert.That(started, Is.Not.Null, startError);

            var running = station.Transactions.All.Single();

            // The start told and answered, before the station stops.
            Assert.That(await Within(() => Version == "2.1"
                                               ? station.Transactions.Of(running.Id)?.PeerOf(Owner).TokenStatus is not null
                                               : station.Transactions.Of(running.Id)?.PeerOf(Owner).TransactionId16 is not null),
                        Is.True, "the start was not answered");

            var owner = Owner;

            await station.DisposeAsync();
            station = null;

            station = await TestStations.Booted(TestStations.New(directory), directory);

            Assert.That(running.Owner, Is.EqualTo(owner));

            if (Version == "2.1")
            {

                var events = await Sent("TransactionEvent", 2);

                Assert.Multiple(() => {
                    Assert.That(events[1].Value<String>("eventType"),                          Is.EqualTo("Ended"));
                    Assert.That(events[1].Value<Int32> ("seqNo"),                              Is.EqualTo(1), "the seqNo was not counted on");
                    Assert.That(events[1]["transactionInfo"]?.Value<String>("transactionId"),  Is.EqualTo(running.Id));
                    Assert.That(events[1]["transactionInfo"]?.Value<String>("stoppedReason"),  Is.EqualTo("PowerLoss"));
                    Assert.That(events[1].Value<String>("triggerReason"),                      Is.EqualTo("AbnormalCondition"));
                });

            }

            else
            {

                var stop = (await Sent("StopTransaction", 1)).Single();

                Assert.Multiple(() => {
                    Assert.That(csms!.Requests("StartTransaction"),      Has.Length.EqualTo(1), "the start was told again");
                    Assert.That(stop.Value<Int32> ("transactionId"),     Is.EqualTo(4711), "the id the CSMS gave was not kept");
                    Assert.That(stop.Value<String>("reason"),            Is.EqualTo("PowerLoss"));
                });

            }

            // Its end taken, it is let go of.
            Assert.That(await Within(() => station.Transactions.Of(running.Id) is null), Is.True, "the transaction of before was kept after its end was told");

        }

        #endregion

        #region AStationWithoutABackEnd_KeepsItsSessionsAsTransactions_TellsNobody_AndLetsGoOfThemAtTheirEnd()

        /// <summary>
        /// A station that connects to nobody has no owner for a transaction: it
        /// keeps its sessions as transactions all the same while they run,
        /// queues nothing, and lets go of each at its end - nothing will ever
        /// be told of it.
        /// </summary>
        [Test]
        public async Task AStationWithoutABackEnd_KeepsItsSessionsAsTransactions_TellsNobody_AndLetsGoOfThemAtTheirEnd()
        {

            station = await TestStations.Started(station!, directory);

            var (started, startError) = await station.PresentToken("reader", null, ACard);
            Assert.That(started, Is.Not.Null, startError);

            var transaction = station.Transactions.All.Single();

            Assert.Multiple(() => {
                Assert.That(transaction.IsRunning,  Is.True);
                Assert.That(transaction.Owner,      Is.Null);
                Assert.That(transaction.Peers,      Is.Empty);
            });

            var (stopped, stopError) = await station.PresentToken("reader", null, ACard);
            Assert.That(stopped, Is.Not.Null, stopError);

            Assert.That(await Within(() => station.Transactions.All.Count == 0), Is.True,
                        "an ended transaction nobody is told of was kept: " + String.Join(", ", station.Transactions.All.Select(kept => kept.ToJSON().ToString(Newtonsoft.Json.Formatting.None))));

            Assert.That(File.ReadAllText(Path.Combine(directory, TransactionStore.DefaultFileName)), Does.Not.Contain(transaction.Id),
                        "an ended transaction nobody is told of is still on disk");

        }

        #endregion

        #region ManySessionsInARow_KeepTheStoreSmall()

        /// <summary>
        /// A thousand sessions one after the other at a station without a back
        /// end leave nothing behind in its store - which is written whole at
        /// every change, so that what it keeps for no use slows every later
        /// change down: the race of an app and a card of LocalAppTests, 5000
        /// rounds, hung for it.
        /// </summary>
        [Test]
        public async Task ManySessionsInARow_KeepTheStoreSmall()
        {

            station = await TestStations.Started(station!, directory);

            for (var session = 0; session < 1000; session++)
            {

                var (started, startError) = await station.PresentToken("reader", null, ACard);
                Assert.That(started, Is.Not.Null, startError);

                var (stopped, stopError) = await station.PresentToken("reader", null, ACard);
                Assert.That(stopped, Is.Not.Null, stopError);

            }

            Assert.That(await Within(() => station.Transactions.All.Count == 0), Is.True,
                        $"{station.Transactions.All.Count} ended transactions nobody is told of were kept");

        }

        #endregion

    }

}
