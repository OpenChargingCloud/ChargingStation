/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using cloud.charging.open.protocols.WWCP.Node.Connections;

using cloud.charging.open.ChargingStation.Transactions;

using CSMS = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The copies of a transaction to the back ends that are not its owner
    /// (Node-Connections-Concept.md 3.6.10, round T2): every peer whose rights
    /// let it be sent the start of a transaction - an observer, a successor -
    /// is told the transactions that begin while it may, in the version it
    /// speaks, with its own seqNo and its own transactionId; what it says of
    /// the token is compared with the owner's, and never acts.
    /// </summary>
    /// <remarks>
    /// Two stand-in back ends of TalkingToTheCSMSTests: the owner, the primary,
    /// and a second one, an observer unless a test makes it something else.
    /// </remarks>
    [TestFixture]
    public class TransactionCopiesTests
    {

        #region Data

        private const String  ACard  = "04A2B3C4D5E6F7";

        private String            directory  = "";
        private ChargingStation?  station;
        private CSMS?             owner;
        private CSMS?             second;
        private String            ownerId    = "";
        private String            secondId   = "";

        private readonly System.Collections.Concurrent.ConcurrentQueue<String>  said  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {

            directory  = TestStations.TemporaryDirectory("transaction-copies");
            said.Clear();
            owner      = new CSMS();
            second     = new CSMS { NextTransactionId = 815 };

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

            if (owner is not null)
                await owner.DisposeAsync();

            if (second is not null)
                await second.DisposeAsync();

            station  = null;
            owner    = null;
            second   = null;

            TestStations.Remove(directory);

        }

        #endregion

        #region (private) ConnectedToBoth(OwnerVersion, SecondVersion, RoleOfTheSecond) / OwnerPeer / SecondPeer

        /// <summary>
        /// The station connected to its owner and to the second back end, each
        /// over the given version of OCPP, and registered with both.
        /// </summary>
        /// <param name="RoleOfTheSecond">The role of the second back end - an observer where null.</param>
        private async Task ConnectedToBoth(String   OwnerVersion,
                                           String   SecondVersion,
                                           String?  RoleOfTheSecond = null)
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"The CSMS, OCPP {OwnerVersion}"), URL.Parse($"ws://127.0.0.1:{owner!.Port}/cs001"), "CSMS", true, null, null,
                                                              out var ownerConnection, out var error, OCPPVersion: OwnerVersion),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create($"A second back end, OCPP {SecondVersion}"), URL.Parse($"ws://127.0.0.1:{second!.Port}/cs001"), "CSMS", true, null, null,
                                                             out var secondConnection, out error, OCPPVersion: SecondVersion),
                        Is.True, error);

            ownerId   = ownerConnection!;
            secondId  = secondConnection!;

            if (RoleOfTheSecond is not null)
                Assert.That(station.Connections.TryUpdatePeer(SecondPeer, null, null, RoleOfTheSecond, null, null, out error),
                            Is.True, error);

            var started = station = await TestStations.Booted(station, directory);

            started.Log.OnLogged += entry => {
                if (entry.Message.Contains("ransaction", StringComparison.Ordinal))
                    said.Enqueue(entry.Message);
            };

            Assert.That(await Within(() => started.RegistrationJSON()[OwnerVersion]?["state"]?.Value<String>() == "Accepted" &&
                                           started.OutboundConnections[secondId].StartsWith("Connected", StringComparison.Ordinal) &&
                                           second.Requests("BootNotification").Length > 0),
                        Is.True,
                        "the station did not get connected to and registered with both back ends");

            Assert.That(started.Connections.PeerOf(secondId)?.Role, Is.EqualTo(RoleOfTheSecond is null ? PeerRole.Observer : Enum.Parse<PeerRole>(RoleOfTheSecond)),
                        "the second back end has not the role it was given");

        }

        private String OwnerPeer
            => station!.Connections.PeerOf(ownerId)?.Id ?? ownerId;

        private String SecondPeer
            => station!.Connections.PeerOf(secondId)?.Id ?? secondId;

        #endregion

        #region (private) Within(Condition) / Sent(CSMS, Action, Count) / ASession() / Kept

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
        /// The payloads of the requests of the given action the given back end
        /// was sent, once there are as many as given.
        /// </summary>
        private static async Task<JObject[]> Sent(CSMS    CSMS,
                                                  String  Action,
                                                  Int32   Count)
        {

            await Within(() => CSMS.Requests(Action).Length >= Count);

            var sent = CSMS.Requests(Action).Select(request => (JObject) request[3]).ToArray();

            Assert.That(sent, Has.Length.EqualTo(Count), $"{Count} {Action}(s) were not sent: {String.Join(", ", sent.Select(payload => payload.ToString(Newtonsoft.Json.Formatting.None)))}");

            return sent;

        }

        /// <summary>
        /// A card starts a session, which is a transaction: its id.
        /// </summary>
        private async Task<String> ASessionBegan()
        {

            var before = station!.Transactions.All.Select(transaction => transaction.Id).ToHashSet();

            var (started, error) = await station.PresentToken("reader", null, ACard);
            Assert.That(started, Is.Not.Null, error);

            Assert.That(await Within(() => station.Transactions.All.Any(transaction => !before.Contains(transaction.Id))), Is.True, "the session is no transaction");

            return station.Transactions.All.Single(transaction => !before.Contains(transaction.Id)).Id;

        }

        /// <summary>
        /// The same card ends the session.
        /// </summary>
        private async Task TheSessionEnded()
        {
            var (stopped, error) = await station!.PresentToken("reader", null, ACard);
            Assert.That(stopped, Is.Not.Null, error);
        }

        private String Kept
            => String.Join(", ", station!.Transactions.All.Select(kept => kept.ToJSON().ToString(Newtonsoft.Json.Formatting.None))) +
               $"{Environment.NewLine}The station said: {String.Join(" | ", said)}";

        /// <summary>
        /// The token status differences the station says, of the given peer alone where one is given.
        /// </summary>
        private JArray DifferencesOf(String? Peer)
            => station!.TokenStatusDifferencesJSON(Peer)["differences"] as JArray ?? [];

        #endregion


        #region ATransaction_IsCopiedToAnObserver_InTheVersionItSpeaks(OwnerVersion, SecondVersion)

        /// <summary>
        /// An observer is told a transaction as its owner is - its start and
        /// its end -, in the version it speaks: a TransactionEvent with a seqNo
        /// of its own in OCPP 2.1, a StartTransaction and a StopTransaction
        /// with the transactionId it gave in OCPP 1.6. Once both took the end,
        /// the transaction is let go of.
        /// </summary>
        [TestCase("2.1", "2.1")]
        [TestCase("1.6", "1.6")]
        [TestCase("2.1", "1.6")]
        [TestCase("1.6", "2.1")]
        public async Task ATransaction_IsCopiedToAnObserver_InTheVersionItSpeaks(String OwnerVersion, String SecondVersion)
        {

            await ConnectedToBoth(OwnerVersion, SecondVersion);

            var id = await ASessionBegan();

            Assert.That(await Within(() => station!.Transactions.Of(id)?.PeerOf(SecondPeer).TokenStatus is not null), Is.True,
                        $"the observer did not answer the start of the copy: {Kept}");

            var transaction = station!.Transactions.Of(id)!;

            Assert.Multiple(() => {
                Assert.That(transaction.Owner,           Is.EqualTo(OwnerPeer));
                Assert.That(transaction.Copies,          Is.EqualTo(new[] { SecondPeer }));
            });

            await TheSessionEnded();

            Assert.That(await Within(() => station.Transactions.Of(id) is null), Is.True,
                        $"the transaction was kept after both took its end: {Kept}");

            foreach (var (csms, version, transactionId16) in new[] { (owner!, OwnerVersion, 4711), (second!, SecondVersion, 815) })
            {

                if (version == "2.1")
                {

                    var events = await Sent(csms, "TransactionEvent", 2);

                    Assert.Multiple(() => {
                        Assert.That(events.Select(payload => payload.Value<String>("eventType")),                         Is.EqualTo(new[] { "Started", "Ended" }));
                        Assert.That(events.Select(payload => payload.Value<Int32>("seqNo")),                              Is.EqualTo(new[] { 0, 1 }), "the seqNo is not counted for each back end");
                        Assert.That(events.Select(payload => payload["transactionInfo"]?.Value<String>("transactionId")), Is.EqualTo(new[] { id, id }));
                        Assert.That(events[0]["idToken"]?.Value<String>("idToken"),                                        Is.EqualTo(ACard));
                    });

                }

                else
                {

                    var start = (await Sent(csms, "StartTransaction", 1)).Single();
                    var stop  = (await Sent(csms, "StopTransaction",  1)).Single();

                    Assert.Multiple(() => {
                        Assert.That(start.Value<String>("idTag"),         Is.EqualTo(ACard));
                        Assert.That(stop. Value<Int32> ("transactionId"), Is.EqualTo(transactionId16), "the stop does not name the id this back end gave");
                    });

                }

            }

            Assert.That(second!.Requests("Authorize"), Is.Empty, "the card was asked of the observer");

        }

        #endregion

        #region APeerThatMayNotBeToldCopies_IsToldNone(Version)

        /// <summary>
        /// A back end whose rights do not let it be sent the start of a
        /// transaction - an energy manager - is told nothing of it, and the
        /// transaction is let go of once its owner took the end.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task APeerThatMayNotBeToldCopies_IsToldNone(String Version)
        {

            await ConnectedToBoth(Version, Version, RoleOfTheSecond: "EnergyManager");

            var id = await ASessionBegan();

            Assert.That(station!.Transactions.Of(id)!.Copies, Is.Empty, "an energy manager is told copies");

            await TheSessionEnded();

            Assert.That(await Within(() => station.Transactions.Of(id) is null), Is.True, $"the transaction was kept after its owner took the end: {Kept}");

            await Sent(owner!, Version == "2.1" ? "TransactionEvent" : "StopTransaction", Version == "2.1" ? 2 : 1);

            Assert.Multiple(() => {
                Assert.That(second!.Requests("TransactionEvent"), Is.Empty);
                Assert.That(second. Requests("StartTransaction"), Is.Empty);
                Assert.That(second. Requests("StopTransaction"),  Is.Empty);
            });

        }

        #endregion

        #region APeerAllowedCopiesDuringATransaction_IsToldNoneOfIt_ButTheNext(Version)

        /// <summary>
        /// A back end allowed copies while a transaction runs is told nothing of
        /// that one - its first message of a transaction is always its start -,
        /// but the next transaction from its start.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task APeerAllowedCopiesDuringATransaction_IsToldNoneOfIt_ButTheNext(String Version)
        {

            await ConnectedToBoth(Version, Version, RoleOfTheSecond: "EnergyManager");

            var first = await ASessionBegan();

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer, null, null, "Observer", null, null, out var error), Is.True, error);

            await TheSessionEnded();

            Assert.That(await Within(() => station.Transactions.Of(first) is null), Is.True, $"the first transaction was kept: {Kept}");

            var next = await ASessionBegan();

            Assert.That(station.Transactions.Of(next)!.Copies, Is.EqualTo(new[] { SecondPeer }), "the next transaction is not copied");

            await TheSessionEnded();

            Assert.That(await Within(() => station.Transactions.Of(next) is null), Is.True, $"the next transaction was kept: {Kept}");

            if (Version == "2.1")
            {
                var events = await Sent(second!, "TransactionEvent", 2);
                Assert.That(events.Select(payload => payload["transactionInfo"]?.Value<String>("transactionId")), Is.EqualTo(new[] { next, next }), "the observer was told of the first transaction");
                Assert.That(events.Select(payload => payload.Value<String>("eventType")),                         Is.EqualTo(new[] { "Started", "Ended" }));
            }

            else
            {
                await Sent(second!, "StartTransaction", 1);
                await Sent(second!, "StopTransaction",  1);
            }

        }

        #endregion

        #region ACopyWhoseStartIsRefused_HasTheRestDropped(OwnerVersion, SecondVersion, ErrorCode)

        /// <summary>
        /// A back end told copies that refuses the start of a transaction is
        /// told nothing more of it, and its queue is not held up: the
        /// transaction is let go of once its owner took the end, and the next
        /// one is offered again.
        /// </summary>
        /// <remarks>
        /// OCPP 1.6 and OCPP 2.1 spell two of the error codes differently: a
        /// back end may refuse with either.
        /// </remarks>
        [TestCase("2.1", "1.6", "NotImplemented")]
        [TestCase("2.1", "1.6", "FormationViolation")]
        [TestCase("2.1", "1.6", "OccurenceConstraintViolation")]
        [TestCase("2.1", "2.1", "NotImplemented")]
        [TestCase("2.1", "2.1", "FormatViolation")]
        [TestCase("2.1", "2.1", "OccurrenceConstraintViolation")]
        public async Task ACopyWhoseStartIsRefused_HasTheRestDropped(String OwnerVersion, String SecondVersion, String ErrorCode)
        {

            var startOfACopy = SecondVersion == "2.1" ? "TransactionEvent" : "StartTransaction";

            second!.RefuseAlways(startOfACopy, ErrorCode);

            await ConnectedToBoth(OwnerVersion, SecondVersion);

            var id = await ASessionBegan();

            Assert.That(await Within(() => station!.Transactions.Of(id)?.PeerOf(SecondPeer).Dropped is not null), Is.True,
                        $"the rest of the transaction was not dropped for the back end that refused its start: {Kept}");

            Assert.That(station!.Transactions.Of(id)!.Copies, Is.Empty, "a back end whose start was dropped is still told copies");

            await TheSessionEnded();

            Assert.That(await Within(() => station.Transactions.Of(id) is null), Is.True, $"the transaction was kept after its owner took the end: {Kept}");

            await Sent(owner!, OwnerVersion == "2.1" ? "TransactionEvent" : "StopTransaction", OwnerVersion == "2.1" ? 2 : 1);

            Assert.Multiple(() => {
                Assert.That(second.Requests(startOfACopy),     Has.Length.EqualTo(1), "the refused start was asked again");
                Assert.That(second.Requests("StopTransaction"), Is.Empty,             "the end was told to a back end whose start was dropped");
            });

            // Its queue is not held up: the next transaction is offered again.
            await ASessionBegan();

            Assert.That(await Within(() => second.Requests(startOfACopy).Length == 2), Is.True, "the next transaction was not offered to the back end");

        }

        #endregion

        #region ATransaction_IsKeptUntilTheCopyTookItsEnd()

        /// <summary>
        /// A transaction whose end its owner took is kept as long as a back end
        /// told copies of it has not: here an observer that has not accepted
        /// the station yet, and once it has, it is told the start and the end,
        /// and the transaction is let go of.
        /// </summary>
        [Test]
        public async Task ATransaction_IsKeptUntilTheCopyTookItsEnd()
        {

            second!.BootStatus   = "Pending";
            second.BootInterval  = 1;

            await ConnectedToBoth("2.1", "2.1");

            var id = await ASessionBegan();

            await TheSessionEnded();

            await Sent(owner!, "TransactionEvent", 2);

            Assert.That(await Within(() => station!.Transactions.Of(id)?.PeerOf(OwnerPeer).EndTold == true), Is.True, $"the owner's end was not marked: {Kept}");

            await Task.Delay(TimeSpan.FromSeconds(1));

            Assert.Multiple(() => {
                Assert.That(station!.Transactions.Of(id),         Is.Not.Null, "the transaction was let go of before the observer was told");
                Assert.That(second.Requests("TransactionEvent"),  Is.Empty,    "the observer was told before it accepted the station");
            });

            second.BootStatus = "Accepted";

            var events = await Sent(second, "TransactionEvent", 2);

            Assert.That(events.Select(payload => payload.Value<String>("eventType")), Is.EqualTo(new[] { "Started", "Ended" }));

            Assert.That(await Within(() => station!.Transactions.Of(id) is null), Is.True, $"the transaction was kept after both took its end: {Kept}");

        }

        #endregion

        #region ATokenStatusThatDiffers_IsKept_AndActsNot(OwnerVersion, SecondVersion)

        /// <summary>
        /// An observer that says something else of the token than the owner is
        /// kept, in the file of the day, and said by the station: the charge
        /// goes on as the owner said, and nothing else comes of it.
        /// </summary>
        [TestCase("2.1", "2.1")]
        [TestCase("2.1", "1.6")]
        public async Task ATokenStatusThatDiffers_IsKept_AndActsNot(String OwnerVersion, String SecondVersion)
        {

            second!.CardStatus = "Invalid";

            await ConnectedToBoth(OwnerVersion, SecondVersion);

            var id = await ASessionBegan();

            Assert.That(await Within(() => station!.Transactions.Of(id)?.PeerOf(SecondPeer).Compared == true), Is.True,
                        $"the token status of the observer was not compared: {Kept}");

            var differences = station!.TokenStatusDifferencesJSON()["differences"] as JArray;

            Assert.That(differences, Has.Count.EqualTo(1), station.TokenStatusDifferencesJSON().ToString());

            var difference = (JObject) differences![0];

            Assert.Multiple(() => {

                Assert.That(difference.Value<String>("transaction"), Is.EqualTo(id));
                Assert.That(difference.Value<String>("owner"),       Is.EqualTo(OwnerPeer));
                Assert.That(difference.Value<String>("ownerStatus"), Is.EqualTo("Accepted"));
                Assert.That(difference.Value<String>("peer"),        Is.EqualTo(SecondPeer));
                Assert.That(difference.Value<String>("peerStatus"),  Is.EqualTo("Invalid"));
                Assert.That(difference.Value<String>("token"),       Is.EqualTo(ACard));

                Assert.That(Directory.GetFiles(Path.Combine(directory, TokenStatusDifferences.DefaultDirectoryName), "*.jsonl"), Has.Length.EqualTo(1),
                            "the difference is not in the file of its day");

                // The charge goes on: what the observer said changes nothing.
                Assert.That(station.Transactions.Of(id)!.IsRunning,  Is.True, "the transaction ended on what the observer said");

                // Asked for one peer, the difference is said for it - and for
                // another, not.
                Assert.That(DifferencesOf(SecondPeer), Has.Count.EqualTo(1));
                Assert.That(DifferencesOf("nobody"),   Is.Empty);

                // And under the peer on the page of the peers, the owner none.
                var notes = station.PeerNotesOf(SecondPeer);

                Assert.That(notes.Select(note => note.Kind),  Is.EqualTo(new[] { "tokenStatusDifferences" }));
                Assert.That(notes[0].Text,                    Does.StartWith("Once in the last 30 days"));
                Assert.That(notes[0].Details,                 Has.Count.EqualTo(1));
                Assert.That(notes[0].Details[0],              Does.Contain("Invalid, where '" + OwnerPeer + "' said Accepted"));
                Assert.That(station.PeerNotesOf(OwnerPeer),   Is.Empty);

            });

            await Task.Delay(TimeSpan.FromSeconds(1));

            Assert.That(station.Transactions.Of(id)!.IsRunning, Is.True, "the transaction ended on what the observer said");

        }

        #endregion

        #region TheSameTokenStatus_IsNoDifference()

        /// <summary>
        /// Where the observer says what the owner says, nothing is kept.
        /// </summary>
        [Test]
        public async Task TheSameTokenStatus_IsNoDifference()
        {

            await ConnectedToBoth("2.1", "2.1");

            var id = await ASessionBegan();

            Assert.That(await Within(() => station!.Transactions.Of(id)?.PeerOf(SecondPeer).Compared == true), Is.True,
                        $"the token status of the observer was not compared: {Kept}");

            Assert.Multiple(() => {
                Assert.That(DifferencesOf(null), Is.Empty);
                Assert.That(station!.PeerNotesOf(SecondPeer), Is.Empty);
                Assert.That(Directory.Exists(Path.Combine(directory, TokenStatusDifferences.DefaultDirectoryName)), Is.False, "a file was made for no difference");
            });

        }

        #endregion

    }

}
