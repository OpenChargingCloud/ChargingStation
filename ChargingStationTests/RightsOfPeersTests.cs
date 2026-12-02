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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using CSMS     = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A station with a primary and a second back end, held to the rights of
    /// its peer (Node-Connections-Concept.md, sections 3.6.4 and 3.6.8): the
    /// second one connects by itself, after the primary, and is an observer -
    /// told what the station reports, and asking nothing.
    /// </summary>
    [TestFixture]
    public class RightsOfPeersTests
    {

        #region Data

        private static TimeSpan   Patience
            => TalkingToTheCSMSTests.Patience;

        private String            directory  = "";
        private ChargingStation?  station;
        private CSMS?             primary;
        private CSMS?             second;
        private String            secondId   = "";

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {
            directory  = TestStations.TemporaryDirectory("rights-of-peers");
            station    = TestStations.New(directory, TestStations.Offline);
            primary    = new CSMS();
            second     = new CSMS();
        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (primary is not null)
                await primary.DisposeAsync();

            if (second is not null)
                await second.DisposeAsync();

            station  = null;
            primary  = null;
            second   = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region (private) ConnectedToBoth(Version)

        /// <summary>
        /// The station connected to the primary and to the second back end, and
        /// registered with both.
        /// </summary>
        private async Task ConnectedToBoth(String Version)
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"The CSMS, OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{primary!.Port}/cs001"), "CSMS", true, null, null,
                                                              out var primaryId, out var error, OCPPVersion: Version),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create($"A second back end, OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{second!.Port}/cs001"), "CSMS", true, null, null,
                                                             out var secondConnection, out error, OCPPVersion: Version),
                        Is.True, error);

            secondId = secondConnection!;

            var started = station = await TestStations.Booted(station, directory);

            Assert.That(await Within(() => started.OutboundConnections[primaryId!].StartsWith("Connected", StringComparison.Ordinal) &&
                                           started.OutboundConnections[secondId]. StartsWith("Connected", StringComparison.Ordinal) &&
                                           primary.Requests("BootNotification").Length > 0 &&
                                           second. Requests("BootNotification").Length > 0),
                        Is.True,
                        "the station did not get connected to and registered with both back ends");

            Assert.That(started.Connections.PeerOf(secondId)?.Role, Is.EqualTo(PeerRole.Observer),
                        "the second back end is no observer");

        }

        #endregion

        #region (private) SecondPeer / SecondDestination

        private PeerEntry SecondPeer
            => station!.Connections.PeerOf(secondId)!;

        private NetworkingNode_Id SecondDestination
            => WWCPNode.NextHopOf(station!.Connections.Connections.Single(connection => connection.Id == secondId));

        #endregion

        #region (private static) Within(Condition)

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > Patience)
                    return false;

                await Task.Delay(20);

            }

            return true;

        }

        #endregion

        #region (private) Answer(CSMS, Request, Id)

        /// <summary>
        /// What the station answers the given back end to the given request.
        /// </summary>
        private static async Task<JArray?> Answer(CSMS CSMS, String Request, String Id)
        {

            await CSMS.Ask(Request);

            return await CSMS.Sent(message => message[0].Value<Int32>() is 3 or 4 && message[1].Value<String>() == Id);

        }

        private static Boolean IsSecurityError(JArray? Answer)
            => Answer?[0]?.Value<Int32>() == 4 && Answer[2]?.Value<String>() == "SecurityError";

        #endregion

        #region (private) QueueSecurityEvent(Version, Destination) / QueueOf(Version, Destination) / HoldQueueOf(Version, Destination)

        private Task QueueSecurityEvent(String Version, NetworkingNode_Id Destination)

            => Version == "1.6"
                   ? station!.OCPPv1_6Node.QueueSecurityEventAsync(OCPPv1_6.SecurityEvent.Parse("SettingSystemTime"),   "from a test", Destination: Destination)
                   : station!.OCPPv2_1Node.QueueSecurityEventAsync(OCPPv2_1.SecurityEventType.Parse("SettingSystemTime"), "from a test", Destination: Destination);

        private IReadOnlyList<QueuedMessage> QueueOf(String Version, NetworkingNode_Id Destination)

            => Version == "1.6"
                   ? station!.OCPPv1_6Node.OfflineQueueFor(Destination).Pending
                   : station!.OCPPv2_1Node.OfflineQueueFor(Destination).Pending;

        private void HoldQueueOf(String Version, NetworkingNode_Id Destination)
        {
            if (Version == "1.6")
                station!.OCPPv1_6Node.HoldOfflineQueueFor(Destination, true);
            else
                station!.OCPPv2_1Node.HoldOfflineQueueFor(Destination, true);
        }

        #endregion


        #region AnObserver_AsksNothing(Version)

        /// <summary>
        /// An observer may not even read: what it asks is refused with a
        /// SecurityError - and the primary is answered the same request.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AnObserver_AsksNothing(String Version)
        {

            await ConnectedToBoth(Version);

            var request = Version == "1.6"
                              ? """[2,"read-1","GetConfiguration",{}]"""
                              : """[2,"read-1","GetVariables",{"getVariableData":[{"component":{"name":"ClockCtrlr"},"variable":{"name":"TimeSource"}}]}]""";

            var toTheSecond   = await Answer(second!,  request, "read-1");
            var toThePrimary  = await Answer(primary!, request, "read-1");

            Assert.Multiple(() => {
                Assert.That(IsSecurityError(toTheSecond),     Is.True,                 $"the observer was answered: {toTheSecond}");
                Assert.That(toThePrimary?[0]?.Value<Int32>(), Is.EqualTo(3),           $"the primary was not answered: {toThePrimary}");
            });

        }

        #endregion

        #region AResetOfASecondary_IsRefused_WhateverItsRights(Version)

        /// <summary>
        /// A reset is the primary's alone: refused to a secondary even where its
        /// rights would allow everything else ("*").
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AResetOfASecondary_IsRefused_WhateverItsRights(String Version)
        {

            await ConnectedToBoth(Version);

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer.Id, null, null, null, null, new JObject(new JProperty("inbound", new JArray("*")), new JProperty("outbound", new JArray("*"))), out var error),
                        Is.True, error);

            var answer = await Answer(second!,
                                      Version == "1.6"
                                          ? """[2,"reset-1","Reset",{"type":"Soft"}]"""
                                          : """[2,"reset-1","Reset",{"type":"OnIdle"}]""",
                                      "reset-1");

            Assert.That(IsSecurityError(answer), Is.True, $"the reset of a secondary was answered: {answer}");

        }

        #endregion

        #region AQueue_HoldsOnlyWhatItsPeerMayBeSent(Version)

        /// <summary>
        /// A peer held to the preset of a service back end is told nothing but
        /// what it asked for: a security event is not queued for it, and does
        /// not reach it.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AQueue_HoldsOnlyWhatItsPeerMayBeSent(String Version)
        {

            await ConnectedToBoth(Version);

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer.Id, null, null, null, null, new JValue("peer.service"), out var error),
                        Is.True, error);

            var destination = SecondDestination;

            HoldQueueOf(Version, destination);

            await QueueSecurityEvent(Version, destination);

            Assert.That(QueueOf(Version, destination), Is.Empty, "a security event was queued for a service back end");

        }

        #endregion

        #region ARightsChange_TakesOutOfTheQueue_WhatMayNoLongerGo(Version)

        /// <summary>
        /// What waits for an observer - a security event, which it may be told -
        /// is taken out of its queue once its rights no longer allow it, and is
        /// never sent to it.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ARightsChange_TakesOutOfTheQueue_WhatMayNoLongerGo(String Version)
        {

            await ConnectedToBoth(Version);

            var destination = SecondDestination;

            HoldQueueOf(Version, destination);

            await QueueSecurityEvent(Version, destination);

            Assert.That(QueueOf(Version, destination), Has.Count.EqualTo(1), "the security event for the observer was not queued");

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer.Id, null, null, null, null, new JValue("peer.service"), out var error),
                        Is.True, error);

            Assert.That(await Within(() => QueueOf(Version, destination).Count == 0), Is.True,
                        "what the peer may no longer be sent stayed in its queue");

        }

        #endregion

    }

}
